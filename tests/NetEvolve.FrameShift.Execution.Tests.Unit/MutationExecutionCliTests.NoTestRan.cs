namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System.Globalization;
using NetEvolve.FrameShift.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// A test host that exits with <c>0</c> without having run a test.
/// </summary>
public partial class MutationExecutionCliTests
{
    private const string NoTestRanMessage = "Test run failed: the test host ran no test";

    private const string PlatformProduction = """
        namespace Fixture;

        public static class Calculator
        {
            public static int Add(int left, int right) => left + right;
        }
        """;

    private const string PassingSuite = """
        namespace Fixture;

        public class Suite
        {
            public void Adds()
            {
                if (Calculator.Add(2, 3) != 5) throw new System.Exception("wrong sum");
            }
        }
        """;

    // The framework of the fixture reports a test marked as obsolete as skipped.
    private const string SkippedSuite = """
        namespace Fixture;

        public class Suite
        {
            [System.Obsolete]
            public void Adds() { }
        }
        """;

    private const string EmptySuite = """
        namespace Fixture;

        public class Suite { }
        """;

    [Test]
    [Arguments(SkippedSuite, "")]
    [Arguments(EmptySuite, "--ignore-exit-code 8")]
    [Arguments(SkippedSuite, "--ignore-exit-code=8")]
    public async Task RunAsync_TestingPlatformHostRunsNoTest_StopsWithoutScore(string suite, string arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var (score, output) = await RunPlatformAsync(suite, arguments).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(score).IsNull();
            _ = await Assert.That(output).Contains(NoTestRanMessage);
            _ = await Assert.That(output).DoesNotContain("Found ");
        }
    }

    [Test]
    [Arguments("")]
    [Arguments("--minimum-expected-tests 1")]
    public async Task RunAsync_TestingPlatformHostRunsATest_ReportsAScore(string arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var (score, output) = await RunPlatformAsync(PassingSuite, arguments).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(score!.Killed).IsGreaterThan(0);
            _ = await Assert.That(output).Contains("Mutation score:");
        }
    }

    [Test]
    public async Task RunAsync_UserMinimumNotReached_ReportsTheFailedBaseline()
    {
        var (score, output) = await RunPlatformAsync(PassingSuite, "--minimum-expected-tests 2").ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(score).IsNull();
            _ = await Assert.That(output).Contains("Baseline failed: the test host failed with exit code 9");
            _ = await Assert.That(output).DoesNotContain("expects at most 1");
        }
    }

    [Test]
    [Arguments(0, 0, 0)]
    [Arguments(2, 2, 0)]
    [Arguments(2, 1, 1)]
    public async Task RunAsync_XunitNativeRunnerRunsNoTest_StopsWithoutScore(int total, int skipped, int notRun)
    {
        var (score, output, _) = await RunXunitAsync(total, skipped, notRun).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(score).IsNull();
            _ = await Assert.That(output).Contains(NoTestRanMessage);
            _ = await Assert.That(output).DoesNotContain("Found ");
        }
    }

    [Test]
    public async Task RunAsync_XunitNativeRunnerRunsATest_ReportsAScore()
    {
        var (score, output, _) = await RunXunitAsync(total: 3, skipped: 1, notRun: 1).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(score).IsNotNull();
            _ = await Assert.That(output).Contains("Mutation score:");
        }
    }

    [Test]
    public async Task RunAsync_UserPassesXmlToTheXunitNativeRunner_ChecksItAndStillWritesTheirReport()
    {
        var report = Path.Combine(Path.GetTempPath(), $"frameshift-user-{Guid.NewGuid():N}.xml");

        try
        {
            var (score, output, written) = await RunXunitAsync(total: 1, skipped: 1, notRun: 0, report)
                .ConfigureAwait(false);

            using (Assert.Multiple())
            {
                _ = await Assert.That(score).IsNull();
                _ = await Assert.That(output).Contains(NoTestRanMessage);
                _ = await Assert.That(written).IsTrue();
            }
        }
        finally
        {
            File.Delete(report);
        }
    }

    private static async Task<(MutationScore? Score, string Output)> RunPlatformAsync(string suite, string arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        using var fixture = await PlatformHostFixture.CreateAsync(PlatformProduction, suite).ConfigureAwait(false);
        using var output = new StringWriter();
        var options = fixture.ParseOptions([
            .. arguments
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(argument => new[] { "--test-arg", argument }),
        ]);
        var score = await MutationExecutionCli.RunAsync(options, output).ConfigureAwait(false);

        return (score, output.ToString());
    }

    // The host behaves like the native runner of xUnit v3: it knows -xml, once, and no other option of this test.
    private static async Task<(MutationScore? Score, string Output, bool ReportWritten)> RunXunitAsync(
        int total,
        int skipped,
        int notRun,
        string? userReport = null
    )
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-xunit-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            var report = string.Create(
                CultureInfo.InvariantCulture,
                $"""<assemblies><assembly total="{total}" skipped="{skipped}" not-run="{notRun}" /></assemblies>"""
            );
            var host = $$""""
                var xml = System.Array.IndexOf(args, "-xml");
                if (System.Array.IndexOf(args, "--minimum-expected-tests") >= 0) return 3;
                if (xml != System.Array.LastIndexOf(args, "-xml")) return 3;
                if (xml >= 0) System.IO.File.WriteAllText(args[xml + 1], """{{report}}""");
                return new Fixture.Calculator().Add(2, 3) == 5 ? 0 : 1;
                """";
            await PrepareTestOutputAsync(directory.FullName, host).ConfigureAwait(false);
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, TUnitMarker),
                Path.Combine(directory.FullName, "xunit.v3.core.dll")
            );
            _ = ExecutionCliOptions.TryParse(
                [
                    "--test-output",
                    directory.FullName,
                    "--production-dll",
                    ProductionAssemblyFileName,
                    "--test-dll",
                    TestHostAssemblyFileName,
                    "--source",
                    sourcePath,
                    .. userReport is null ? [] : new[] { "--test-arg", "-xml", "--test-arg", userReport },
                ],
                out var options,
                out _
            );
            using var output = new StringWriter();
            var score = await MutationExecutionCli.RunAsync(options!, output).ConfigureAwait(false);

            return (score, output.ToString(), userReport is not null && File.Exists(userReport));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
