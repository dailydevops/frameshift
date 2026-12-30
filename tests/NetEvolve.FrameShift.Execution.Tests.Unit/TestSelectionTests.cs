namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using NetEvolve.FrameShift.Execution;
using NetEvolve.FrameShift.Mutations;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// Which tests <see cref="SwitchedExecution" /> runs against a mutant on a real Microsoft.Testing.Platform host.
/// </summary>
public class TestSelectionTests
{
    private const string Production = """
        namespace Fixture;

        public static class Subject
        {
            private static readonly int Offset = Seed(2);

            private static int Seed(int value) => value * 10;

            public static int Direct(int a) => a + 1;

            public static int Weak(int a) => a - 1;

            public static int Offsetted(int a) => a + Offset;

            public static int ForFixture(int a) => a * 2;

            public static int Later(int a) => a + 5;

            public static int Threaded(int a) => a + 7;

            public static int Row(int a) => a + 9;
        }
        """;

    // Slow is declared first and takes longer, so that only the order by duration runs it last.
    private const string Suite = """
        namespace Fixture;

        using System;
        using System.Threading.Tasks;

        public sealed class Suite
        {
            public Suite() => Check(Subject.ForFixture(3) > 0);

            public void Slow() { System.Threading.Thread.Sleep(500); Check(Subject.Weak(5) > 0); }

            public void Quick() => Check(Subject.Weak(9) > 7);

            public void One() => Check(Subject.Direct(2) == 3);

            public void Rows(int value = 1) => Check(Subject.Row(value) == 10);

            public void Static() => Check(Subject.Offsetted(1) == 21);

            public async Task Awaits() { await Task.Delay(1); Check(Subject.Later(1) == 6); }

            public void Threads()
            {
                var result = 0;
                var thread = new System.Threading.Thread(() => result = Subject.Threaded(1));
                thread.Start();
                thread.Join();
                Check(result == 8);
            }

            private static void Check(bool condition) { if (!condition) throw new Exception("failed"); }
        }
        """;

    private const int Tests = 7;

    [Test]
    public async Task ExecuteAsync_SwitchedMutants_RunOnlyTheTestsReachingThemAndKeepTheirVerdicts()
    {
        using var fixture = await PlatformHostFixture.CreateAsync(Production, Suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);
        _ = fixture.TakeStartedTests();

        var runs = await CompareAsync(fixture, execution).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(output.ToString()).Contains($"{Tests} test(s) recorded one at a time;");
            _ = await Assert.That(runs.Where(run => run.Expected != run.Actual)).IsEmpty();
            // One of seven tests reaches the mutated member: exactly that one runs.
            await AssertRunsAsync(runs, "a + 1", ["One"]).ConfigureAwait(false);
            // A test with parameters, whose method the host names together with them.
            await AssertRunsAsync(runs, "a + 9", ["Rows"]).ConfigureAwait(false);
            await AssertRunsAsync(runs, "a + 5", ["Awaits"]).ConfigureAwait(false);
            await AssertRunsAsync(runs, "a + Offset", ["Static"]).ConfigureAwait(false);
            // Fastest first; a mutant the first test kills runs no second one.
            _ = await Assert.That(Runs(runs, "a - 1", MutantVerdict.Survived)).IsEquivalentTo(["Quick,Slow"]);
            _ = await Assert.That(Runs(runs, "a - 1", MutantVerdict.Killed)).IsEquivalentTo(["Quick"]);
        }
    }

    [Test]
    [Arguments("value * 10")] // Reached through a static initializer.
    [Arguments("a * 2")] // Reached through the fixture.
    [Arguments("a + 7")] // Reached on a thread of its own, which cannot be told from either.
    public async Task ExecuteAsync_MutantReachedOutsideATest_RunsTheFullSuite(string original)
    {
        using var fixture = await PlatformHostFixture.CreateAsync(Production, Suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);
        var mutants = fixture
            .Mutations.Where(m => string.Equals(m.Mutation.Original.ToString(), original, StringComparison.Ordinal))
            .ToList();

        _ = await Assert.That(mutants).IsNotEmpty();

        foreach (var (mutation, tree) in mutants)
        {
            _ = fixture.TakeStartedTests();
            _ = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);

            _ = await Assert.That(fixture.TakeStartedTests().Distinct(StringComparer.Ordinal).Count()).IsEqualTo(Tests);
        }
    }

    [Test]
    public async Task ExecuteAsync_HangingSelectedTest_TimesOutAfterTheTimeoutDerivedFromIt()
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        const string suite =
            "namespace Fixture; public sealed class Suite "
            + "{ public void Hangs() { if (Subject.F(1) != 2) System.Threading.Thread.Sleep(-1); } }";
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(
                fixture.Compilation,
                fixture.Mutations,
                options,
                TimeSpan.FromMinutes(10),
                output,
                new PhaseTimings()
            )
            .ConfigureAwait(false);
        var (mutation, tree) = fixture.Mutations[0];
        var start = System.Diagnostics.Stopwatch.GetTimestamp();

        var result = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(result.Verdict).IsEqualTo(MutantVerdict.Timeout);
            _ = await Assert
                .That(System.Diagnostics.Stopwatch.GetElapsedTime(start))
                .IsLessThan(TimeSpan.FromMinutes(5));
        }
    }

    [Test]
    public async Task ExecuteAsync_HostLostInASelectedRun_RunsTheFullSuiteInstead()
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        // Gone in server mode only, so that only the exit code of a plain run can say "survived".
        const string suite = """
            namespace Fixture;

            using System;

            public sealed class Suite
            {
                public void Leaves()
                {
                    var server = Array.IndexOf(Environment.GetCommandLineArgs(), "--server") >= 0;
                    if (Subject.F(1) != 2 && server) Environment.Exit(0);
                }

                public void Other() { }
            }
            """;
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);
        _ = fixture.TakeStartedTests();
        var (mutation, tree) = fixture.Mutations[0];

        var result = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(result.Verdict).IsEqualTo(MutantVerdict.Survived);
            _ = await Assert.That(fixture.TakeStartedTests()).IsEquivalentTo(["Leaves", "Leaves", "Other"]);
        }
    }

    [Test]
    [Arguments("the test 'Second' does not pass on its own in server mode")]
    [Arguments("the test argument '--no-progress' might change which tests run", "--test-arg", "--no-progress")]
    public async Task PrepareAsync_WhenTestsCannotBeSelected_SaysWhyAndRunsTheFullSuite(
        string reason,
        params string[] extraArgs
    )
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        // Second only passes after First, in the same process.
        const string suite = """
            namespace Fixture;

            using System;

            public sealed class Suite
            {
                private static bool _first;

                public void First() { _first = true; if (Subject.F(1) != 2) throw new Exception(); }

                public void Second() { if (!_first) throw new Exception(); }
            }
            """;
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions(extraArgs);
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);
        _ = fixture.TakeStartedTests();
        var (mutation, tree) = fixture.Mutations[0];

        var result = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert
                .That(output.ToString())
                .Contains($"Tests are not selected per mutant: {reason}. Every switched mutant runs the full suite.");
            _ = await Assert.That(result.Verdict).IsEqualTo(MutantVerdict.Killed);
            _ = await Assert.That(fixture.TakeStartedTests()).IsEquivalentTo(["First", "Second"]);
        }
    }

    // Module initializers stand in for hosts that do not speak the protocol.
    [Test]
    [Arguments("the test host exited without connecting", "System.Environment.Exit(0);")]
    [Arguments("a test host in server mode timed out", "System.Threading.Thread.Sleep(-1);")]
    [Arguments(
        "a test host in server mode did not exit with code 0",
        "AppDomain.CurrentDomain.ProcessExit += (_, _) => Environment.ExitCode = 1;"
    )]
    public async Task PrepareAsync_WhenTheHostCannotServeTests_SaysWhy(string reason, string onServer)
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        var suite = $$"""
            namespace Fixture;

            using System;

            public sealed class Suite
            {
                public void Passes() { if (Subject.F(1) != 2) throw new Exception(); }

                [System.Runtime.CompilerServices.ModuleInitializer]
                internal static void Start()
                {
                    if (Array.IndexOf(Environment.GetCommandLineArgs(), "--server") >= 0) { {{onServer}} }
                }
            }
            """;
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions("--timeout-seconds", "20");
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);

        _ = await Assert.That(output.ToString()).Contains($"Tests are not selected per mutant: {reason}.");
    }

    [Test]
    public async Task PrepareAsync_CancelledWhileRecording_ThrowsInsteadOfSelectingNoTest()
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        // Never connects in server mode, so that the recording is still running when the run is cancelled.
        const string suite = """
            namespace Fixture;

            using System;

            public sealed class Suite
            {
                public void Passes() { if (Subject.F(1) != 2) throw new Exception(); }

                [System.Runtime.CompilerServices.ModuleInitializer]
                internal static void Start()
                {
                    if (Array.IndexOf(Environment.GetCommandLineArgs(), "--server") >= 0)
                    {
                        System.Threading.Thread.Sleep(-1);
                    }
                }
            }
            """;
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _ = await Assert
            .That(async () =>
            {
                using var execution = await SwitchedExecution
                    .PrepareAsync(
                        fixture.Compilation,
                        fixture.Mutations,
                        options,
                        options.Timeout,
                        output,
                        new PhaseTimings(),
                        cancellation.Token
                    )
                    .ConfigureAwait(false);
            })
            .Throws<OperationCanceledException>();
        _ = await Assert.That(output.ToString()).IsEmpty();
    }

    private static async Task AssertRunsAsync(List<Run> runs, string original, string[] tests)
    {
        var started = runs.Where(run => Is(run, original))
            .Select(run => run.Started)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        _ = await Assert.That(started).IsEquivalentTo([string.Join(',', tests)]);
    }

    private static List<string> Runs(List<Run> runs, string original, MutantVerdict verdict) =>
        [
            .. runs.Where(run => Is(run, original) && run.Actual == verdict)
                .Select(run => run.Started)
                .Distinct(StringComparer.Ordinal),
        ];

    private static bool Is(Run run, string original) => string.Equals(run.Original, original, StringComparison.Ordinal);

    /// <summary>
    /// Executes every mutant through <paramref name="execution" /> and by a build of its own with the full suite.
    /// </summary>
    private static async Task<List<Run>> CompareAsync(PlatformHostFixture fixture, SwitchedExecution execution)
    {
        var options = fixture.ParseOptions();
        var runs = new List<Run>();

        foreach (var (mutation, tree) in fixture.Mutations)
        {
            _ = fixture.TakeStartedTests();
            var actual = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);
            var started = string.Join(',', fixture.TakeStartedTests());
            var expected = await MutationExecutionEngine
                .ExecuteViaTestHostAsync(
                    fixture.Compilation,
                    mutation,
                    tree,
                    options.TestOutputDirectory,
                    options.ProductionAssemblyFileName,
                    options.TestAssemblyFileName,
                    options.Timeout
                )
                .ConfigureAwait(false);
            runs.Add(new Run(mutation.Original.ToString(), started, expected.Verdict, actual.Verdict));
        }

        return runs;
    }

    private sealed record Run(string Original, string Started, MutantVerdict Expected, MutantVerdict Actual);
}
