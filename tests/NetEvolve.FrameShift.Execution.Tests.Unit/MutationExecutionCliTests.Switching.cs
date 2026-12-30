namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using NetEvolve.FrameShift.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// How <see cref="MutationExecutionCli" /> executes mutants by switching the schemata assembly.
/// </summary>
public partial class MutationExecutionCliTests
{
    // One mutant each in a static initializer and a constant; only the former can be switched.
    private const string SwitchingProductionSource = """
        namespace Fixture;

        public sealed class Calculator
        {
            private static readonly int Offset = 1 - 1;
            private const int Factor = 1 * 1;

            public int Add(int left, int right) => (left + right) * Factor + Offset;
        }
        """;

    // What the fixture reports with a build per mutant, which switching must not change.
    private const string SwitchingScore = "Killed: 18, Survived: 5, Build failed: 0, Timed out: 0";

    [Test]
    public async Task RunAsync_MixedMutants_PrintsBothPathsAndKillsTheStaticInitializerMutant()
    {
        var output = await RunSwitchingFixtureAsync(TestHostSource).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).Contains("16 mutant(s) run by switching, 5 by a build of their own.");
            _ = await Assert.That(output).Contains("Calculator.cs:5 '- => +' -> Killed");
            _ = await Assert.That(output).Contains(SwitchingScore);
            _ = await Assert.That(output).DoesNotContain("Warning:");
        }
    }

    [Test]
    public async Task RunAsync_SwitchedAssemblyAloneFailsTheSuite_WarnsAndBuildsEveryMutant()
    {
        // Green for the baseline, red for any assembly that carries the switch.
        const string host = """
            var calculator = new Fixture.Calculator();
            var switched = calculator.GetType().Assembly.GetType("NetEvolve.FrameShift.Schemata.Switch") != null;

            return !switched && calculator.Add(2, 3) == 5 ? 0 : 1;
            """;
        var output = await RunSwitchingFixtureAsync(host).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).Contains("Warning: the test host failed with exit code 1");
            _ = await Assert.That(output).Contains("0 mutant(s) run by switching, 21 by a build of their own.");
            _ = await Assert.That(output).Contains(SwitchingScore);
        }
    }

    [Test]
    public async Task RunAsync_TestArguments_ReachTheSwitchedRunsAndTheRunWithoutAnActiveMutant()
    {
        const string host = """
            if (args.Length != 1 || args[0] != "--expected") return 1;
            return new Fixture.Calculator().Add(2, 3) == 5 ? 0 : 1;
            """;
        var output = await RunSwitchingFixtureAsync(host, extraArgs: ["--test-arg", "--expected"])
            .ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).Contains("16 mutant(s) run by switching, 5 by a build of their own.");
            _ = await Assert.That(output).Contains(SwitchingScore);
            _ = await Assert.That(output).DoesNotContain("Warning:");
        }
    }

    [Test]
    public async Task RunAsync_Timeouts_AreDerivedForSwitchedMutantsAndConfiguredForTheRunWithoutOne()
    {
        // Without an active mutant the switched run outlasts the derived timeout; every switched mutant hangs.
        const string host = """
            var active = System.Environment.GetEnvironmentVariable("FRAMESHIFT_ACTIVE_MUTANT");
            if (active == "0") System.Threading.Thread.Sleep(30000);
            else if (active != null) System.Threading.Thread.Sleep(-1);
            return 0;
            """;
        const string source =
            "namespace Fixture; public sealed class Calculator "
            + "{ public int Add(int left, int right) => left + right; }";

        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var output = await RunSwitchingFixtureAsync(host, source, ["--timeout-seconds", "600"]).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).DoesNotContain("Warning:");
            _ = await Assert.That(output).Contains("4 mutant(s) run by switching, 0 by a build of their own.");
            _ = await Assert.That(output).Contains("Timed out: 4");
            _ = await Assert
                .That(System.Diagnostics.Stopwatch.GetElapsedTime(start))
                .IsLessThan(TimeSpan.FromSeconds(300));
        }
    }

    [Test]
    public async Task RunAsync_EquivalentMutants_AreCountedAsNeitherSwitchedNorRebuilt()
    {
        var output = await RunSwitchingFixtureAsync(TestHostSource).ConfigureAwait(false);
        var skipped = output.Split("(not executed: ").Length - 1;

        using (Assert.Multiple())
        {
            // One equivalent mutant in the switched initializer, one in the excluded constant.
            _ = await Assert.That(skipped).IsEqualTo(2);
            _ = await Assert.That(output).Contains("16 mutant(s) run by switching, 5 by a build of their own.");
        }
    }

    [Test]
    public async Task RunAsync_SwitchedMutants_ShareOneWorkspacePerWorker()
    {
        var log = Directory.CreateTempSubdirectory("frameshift-cli-workspaces-");

        try
        {
            var host = $$"""
                System.IO.File.AppendAllText(@"{{Path.Combine(
                    log.FullName,
                    "log"
                )}}", System.AppContext.BaseDirectory + "\n");
                return new Fixture.Calculator().Add(2, 3) == 5 ? 0 : 1;
                """;
            const string switchable =
                "namespace Fixture; public sealed class Calculator "
                + "{ public int Add(int left, int right) => left + right; }";
            _ = await RunSwitchingFixtureAsync(host, switchable).ConfigureAwait(false);

            var runs = await File.ReadAllLinesAsync(Path.Combine(log.FullName, "log")).ConfigureAwait(false);

            // Baseline, the run without an active mutant, and one workspace for all mutants of one worker.
            _ = await Assert.That(runs.Length).IsGreaterThan(3);
            _ = await Assert.That(runs.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(3);
        }
        finally
        {
            log.Delete(recursive: true);
        }
    }

    private static async Task<string> RunSwitchingFixtureAsync(
        string testHostSource,
        string source = SwitchingProductionSource,
        string[]? extraArgs = null
    )
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-switching-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, source).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName, testHostSource, source).ConfigureAwait(false);

            var (_, output) = await RunWithReportOptionsAsync(
                    directory.FullName,
                    sourcePath,
                    ["--workers", "1", .. extraArgs ?? []]
                )
                .ConfigureAwait(false);

            return output;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
