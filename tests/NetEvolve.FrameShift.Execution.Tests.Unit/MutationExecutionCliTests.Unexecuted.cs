namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// Which mutants <see cref="MutationExecutionCli" /> reports without a test host run because the run without
/// an active mutant never reached them.
/// </summary>
public partial class MutationExecutionCliTests
{
    private const string NotExecutedNote = "-> Survived (not executed by any test)";

    private const string UnexecutedProductionSource = """
        namespace Fixture;

        public sealed class Calculator
        {
            public int Add(int left, int right) => left + right;

            public int Unused(int left, int right) => left - right;
        }
        """;

    [Test]
    public async Task RunAsync_MutantNoTestReaches_SurvivesWithoutATestHostRun()
    {
        var log = Directory.CreateTempSubdirectory("frameshift-cli-unexecuted-");

        try
        {
            var runLog = Path.Combine(log.FullName, "runs.log");
            var host = $$"""
                System.IO.File.AppendAllText(@"{{runLog}}", "x");
                return new Fixture.Calculator().Add(2, 3) == 5 ? 0 : 1;
                """;

            var output = await RunSwitchingFixtureAsync(host, UnexecutedProductionSource).ConfigureAwait(false);

            var lines = output.Split('\n');
            var unused = lines.Where(line => line.Contains("] Calculator.cs:7 ", StringComparison.Ordinal)).ToArray();
            var called = lines.Count(line => line.Contains("] Calculator.cs:5 ", StringComparison.Ordinal));
            var runs = (await File.ReadAllTextAsync(runLog).ConfigureAwait(false)).Length;

            using (Assert.Multiple())
            {
                _ = await Assert.That(unused).IsNotEmpty();
                _ = await Assert
                    .That(unused.All(line => line.Contains(NotExecutedNote, StringComparison.Ordinal)))
                    .IsTrue();
                // The baseline, the run without an active mutant, and one run per mutant of the called method.
                _ = await Assert.That(runs).IsEqualTo(2 + called);
            }
        }
        finally
        {
            log.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RunAsync_MutantOnlyReachedInAChildProcessThatIsKilled_IsExecuted(bool inheritsVariables)
    {
        // The child never exits regularly, and optionally gets an environment of its own, without the switch.
        // Windows cannot start .NET without SystemRoot.
        var host = $$"""
            if (args.Length == 1)
            {
                var calculator = new Fixture.Calculator();
                System.Console.WriteLine($"{calculator.Add(2, 3)} {calculator.Unused(7, 3)}");
                System.Console.Out.Flush();
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }

            var start = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly().Location);
            start.ArgumentList.Add("child");
            if (!{{(inheritsVariables ? "true" : "false")}})
            {
                start.Environment.Clear();
                start.Environment["SystemRoot"] = System.Environment.GetEnvironmentVariable("SystemRoot") ?? "";
            }

            using var child = System.Diagnostics.Process.Start(start);
            var result = child.StandardOutput.ReadToEnd().Trim();
            child.WaitForExit();
            return result == "5 4" ? 0 : 1;
            """;

        var output = await RunSwitchingFixtureAsync(host, UnexecutedProductionSource).ConfigureAwait(false);

        // Two called methods, so that one reused copy of the test output carries one mutant after the other.
        var called = output
            .Split('\n')
            .Where(line =>
                line.Contains("] Calculator.cs:5 ", StringComparison.Ordinal)
                || line.Contains("] Calculator.cs:7 ", StringComparison.Ordinal)
            )
            .ToArray();

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).DoesNotContain("Warning:");
            _ = await Assert.That(called).IsNotEmpty();
            _ = await Assert
                .That(called.Any(line => line.Contains("not executed", StringComparison.Ordinal)))
                .IsFalse();
            // As with a build per mutant, whatever environment the child has.
            _ = await Assert.That(called.All(line => line.Contains("-> Killed", StringComparison.Ordinal))).IsTrue();
        }
    }

    [Test]
    public async Task RunAsync_ProductionAssemblyCannotBeReplaced_RunsTheNextMutantInAFreshCopy()
    {
        // A directory in place of the assembly keeps the copy from taking the next mutant. A loaded assembly can
        // be moved away on every platform.
        const string host = """
            var assembly = typeof(Fixture.Calculator).Assembly.Location;
            var calculator = new Fixture.Calculator();
            var passed = calculator.Add(2, 3) == 5 && calculator.Unused(7, 3) == 4;
            System.IO.File.Move(assembly, assembly + ".moved");
            System.IO.Directory.CreateDirectory(assembly);
            return passed ? 0 : 1;
            """;

        var output = await RunSwitchingFixtureAsync(host, UnexecutedProductionSource).ConfigureAwait(false);

        var mutants = output.Split('\n').Where(line => line.Contains("] Calculator.cs:", StringComparison.Ordinal));

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).DoesNotContain("Warning:");
            _ = await Assert.That(mutants).IsNotEmpty();
            _ = await Assert.That(mutants.All(line => line.Contains("-> Killed", StringComparison.Ordinal))).IsTrue();
        }
    }

    [Test]
    public async Task RunAsync_NothingRecorded_ExecutesEveryMutant()
    {
        var output = await RunSwitchingFixtureAsync("return 0;", UnexecutedProductionSource).ConfigureAwait(false);

        _ = await Assert.That(output).DoesNotContain("not executed by any test");
    }
}
