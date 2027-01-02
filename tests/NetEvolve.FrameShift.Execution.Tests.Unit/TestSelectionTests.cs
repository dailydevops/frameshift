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

            public static async System.Threading.Tasks.Task<int> Continued(int a)
            {
                await System.Threading.Tasks.Task.Delay(1).ConfigureAwait(false);
                return a + 11;
            }

            public static int Pooled(int a) => a + 13;

            public static int Ignored(int a) => a + 15;

            public static int Loaded(int a) => a + 17;
        }
        """;

    // Slow is declared first and takes longer, so that only the order by duration runs it last.
    private const string Suite = """
        namespace Fixture;

        using System;
        using System.Threading.Tasks;

        public sealed class Suite
        {
            private static int _loaded;

            // Runs in every host before any test is listed.
            [System.Runtime.CompilerServices.ModuleInitializer]
            internal static void Load() => _loaded = Subject.Loaded(1);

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

            public async Task Continues() => Check(await Subject.Continued(1) == 12);

            public async Task Pools() => Check(await Task.Run(() => Subject.Pooled(1)) == 14);

            // Waits for the work, but never looks at its result.
            public void Ignores()
            {
                using var done = new System.Threading.ManualResetEventSlim();
                System.Threading.ThreadPool.QueueUserWorkItem(_ => { Subject.Ignored(1); done.Set(); });
                done.Wait();
            }

            public void Discovered() => Check(_loaded == 18);

            private static void Check(bool condition) { if (!condition) throw new Exception("failed"); }
        }
        """;

    private const int Tests = 11;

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
            _ = await Assert
                .That(output.ToString())
                .Contains(
                    $"{Tests} test(s) recorded one at a time; 26 switched mutant(s) run only the "
                        + "tests that reach them, 34 run those first and the full suite unless one fails, 12 run the full suite."
                );
            _ = await Assert.That(runs.Where(run => run.Expected != run.Actual)).IsEmpty();
            // One of eleven tests reaches the mutated member: exactly that one runs.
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
    [Arguments("a * 2")] // Reached through the fixture.
    [Arguments("a + 17")] // Reached while the tests are listed.
    public async Task ExecuteAsync_MutantReachedOutsideATestByMostTests_RunsTheFullSuite(string original)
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
    [Arguments("value * 10", "Static")] // In a type initializer.
    [Arguments("a + 11", "Continues")] // After an await of the production code.
    [Arguments("false", "Continues")] // Before it: at runtime not told apart from after one that did not yield.
    [Arguments("a + 13", "Pools")] // On the thread pool.
    [Arguments("a + 7", "Threads")] // On a thread of its own.
    [Arguments("a + 15", "Ignores")] // In background work whose result no test looks at.
    public async Task ExecuteAsync_MutantReachedOutsideATestByFewTests_RunsThemFirstAndSurvivesOnlyTheFullSuite(
        string original,
        string test
    )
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
            var result = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);
            var started = fixture.TakeStartedTests();

            _ = await Assert.That(started[0]).IsEqualTo(test);

            // The reaching test alone for a kill; it and then the whole suite otherwise.
            _ = await Assert.That(started.Length).IsEqualTo(result.Verdict == MutantVerdict.Killed ? 1 : 1 + Tests);
        }
    }

    // Work that may run inline or elsewhere, here forced inline: what a busy machine does now and then must not
    // change what is selected.
    [Test]
    [Arguments("await System.Threading.Tasks.Task.CompletedTask; return a + 1;")] // The await does not yield.
    [Arguments(
        "var task = new System.Threading.Tasks.Task<int>(() => a + 1); task.RunSynchronously(); return await task;"
    )] // A task run on the waiting thread.
    [Arguments(
        "return await System.Threading.Tasks.Task.CompletedTask.ContinueWith(_ => a + 1, "
            + "System.Threading.CancellationToken.None, "
            + "System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously, "
            + "System.Threading.Tasks.TaskScheduler.Default);"
    )] // A continuation of a completed task.
    public async Task PrepareAsync_MutantReachedByWorkRunInline_KeepsTheFullSuite(string body)
    {
        var production =
            "namespace Fixture; public static class Subject "
            + $"{{ public static async System.Threading.Tasks.Task<int> F(int a) {{ {body} }} }}";
        const string suite =
            "namespace Fixture; public sealed class Suite "
            + "{ public void Calls() { if (Subject.F(1).Result != 2) throw new System.Exception(); } "
            + "public void Other() { } }";
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);

        // "a + 1" has the only mutants reached by the work; none of them may rely on the reaching test alone.
        _ = await Assert.That(output.ToString()).Contains("0 switched mutant(s) run only the tests that reach them, ");
        _ = await Assert.That(output.ToString()).DoesNotContain(" 0 run those first");
    }

    // A hit the test method is not trusted for: it must send the mutant to the full suite however often and on
    // whichever thread the mutant was hit inside the test before.
    [Test]
    [Arguments( // A callback of an already cancelled token.
        "using var source = new System.Threading.CancellationTokenSource(); source.Cancel(); "
            + "source.Token.Register(() => Add(a));"
    )]
    [Arguments( // A callback run by the cancellation.
        "using var source = new System.Threading.CancellationTokenSource(); "
            + "source.Token.Register(state => Add((int)state), a); source.Cancel();"
    )]
    [Arguments("new Inline().Post(_ => Add(a), null);")] // A synchronization context that runs inline.
    [Arguments( // A later hit on the same thread.
        "Add(a); new System.Threading.Tasks.Task(() => Add(a)).RunSynchronously();"
    )]
    [Arguments("for (var i = 0; i < 1001; i++) { Add(a); }")] // More hits than are checked.
    public async Task ExecuteAsync_MutantHitWhereTheTestIsNotTrusted_RunsTheFullSuite(string body)
    {
        var production =
            "namespace Fixture; public static class Subject "
            + $"{{ public static void F(int a) {{ {body} }} private static int Add(int a) => a + 1; "
            + "private sealed class Inline : System.Threading.SynchronizationContext { "
            + "public override void Post(System.Threading.SendOrPostCallback d, object state) => d(state); } }";
        const string suite =
            "namespace Fixture; public sealed class Suite "
            + "{ public void Calls() => Subject.F(1); public void Other() { } }";
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);
        var mutants = fixture
            .Mutations.Where(m => string.Equals(m.Mutation.Original.ToString(), "a + 1", StringComparison.Ordinal))
            .ToList();

        _ = await Assert.That(mutants).IsNotEmpty();

        foreach (var (mutation, tree) in mutants)
        {
            _ = fixture.TakeStartedTests();
            var result = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);

            _ = await Assert.That(result.Verdict).IsEqualTo(MutantVerdict.Survived);
            // The reaching test first, then the whole suite.
            _ = await Assert.That(fixture.TakeStartedTests().Length).IsEqualTo(3);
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

    // Second only passes after First, in the same process. Only it looks at the value of Weak.
    private const string DependentProduction = """
        namespace Fixture;

        public static class Subject
        {
            public static int F(int a) => a + 1;

            public static int Weak(int a) => a - 1;

            public static int Dependent(int a) => a + 3;
        }
        """;

    private const string DependentSuite = """
        namespace Fixture;

        using System;

        public sealed class Suite
        {
            private static bool _first;

            public void First() { _first = true; Check(Subject.F(1) == 2 && Subject.Weak(9) > 0); }

            public void Second() => Check(_first && Subject.Weak(9) == 8 && Subject.Dependent(1) == 4);

            public void Other() { }

            private static void Check(bool condition) { if (!condition) throw new Exception("failed"); }
        }
        """;

    [Test]
    public async Task ExecuteAsync_TestFailingOnItsOwn_IsNeverSelectedAndNoMutantSurvivesWithoutTheFullSuite()
    {
        using var fixture = await PlatformHostFixture
            .CreateAsync(DependentProduction, DependentSuite)
            .ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);
        _ = fixture.TakeStartedTests();

        var runs = await CompareAsync(fixture, execution).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert
                .That(output.ToString())
                .Contains("3 test(s) recorded one at a time; 0 switched mutant(s) run only");
            _ = await Assert
                .That(output.ToString())
                .Contains("1 test(s) do not pass on their own in server mode, for example 'Second'");
            _ = await Assert.That(runs.Where(run => run.Expected != run.Actual)).IsEmpty();

            // Killed by a reaching test: it alone runs.
            _ = await Assert.That(Runs(runs, "a + 1", MutantVerdict.Killed)).Contains("First");
            // Killed by the failing test only: the reaching test, then the full suite.
            _ = await Assert.That(Runs(runs, "a - 1", MutantVerdict.Killed)).Contains("First,First,Second,Other");
            // Reached by the failing test only: the full suite.
            _ = await Assert.That(Runs(runs, "a + 3", MutantVerdict.Killed)).Contains("First,Second,Other");
            // A survivor is always decided by the full suite.
            _ = await Assert
                .That(
                    runs.Where(run =>
                        run.Actual == MutantVerdict.Survived
                        && !run.Started.EndsWith("First,Second,Other", StringComparison.Ordinal)
                    )
                )
                .IsEmpty();
        }
    }

    [Test]
    public async Task PrepareAsync_WhenTestsCannotBeSelected_SaysWhyAndRunsTheFullSuite()
    {
        using var fixture = await PlatformHostFixture
            .CreateAsync(DependentProduction, DependentSuite)
            .ConfigureAwait(false);
        var options = fixture.ParseOptions("--test-arg", "--no-progress");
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
                .Contains(
                    "Tests are not selected per mutant: the test argument '--no-progress' might change which tests "
                        + "run. Every switched mutant runs the full suite."
                );
            _ = await Assert.That(result.Verdict).IsEqualTo(MutantVerdict.Killed);
            _ = await Assert.That(fixture.TakeStartedTests()).IsEquivalentTo(["First", "Second", "Other"]);
        }
    }

    // The second row of Rows is named after its host. Outside a recording run it also asserts on Direct, which One
    // only weakly does: what the row reaches cannot be taken from its recording either.
    private const string ChangingRowProduction = """
        namespace Fixture;

        public static class Subject
        {
            public static int Direct(int a) => a + 1;

            public static int Stable(int a) => a + 3;

            public static int Changing(int a) => a + 5;
        }
        """;

    private const string ChangingRowSuite = """
        namespace Fixture;

        using System;

        public sealed class Suite
        {
            public static object[] RowsOf(string method) =>
                method == "Rows" ? new object[] { "stable", "host" + Environment.ProcessId } : null;

            public void One() => Check(Subject.Direct(2) > 0);

            public void Unrelated() { }

            public void Rows(string row)
            {
                // Slower than One, which therefore runs first.
                System.Threading.Thread.Sleep(500);
                Check(row == "stable" ? Subject.Stable(1) == 4 : Subject.Changing(1) == 6);

                if (row != "stable" && Environment.GetEnvironmentVariable("FRAMESHIFT_TEST_METHOD") is null)
                    Check(Subject.Direct(2) == 3);
            }

            private static void Check(bool condition) { if (!condition) throw new Exception("failed"); }
        }
        """;

    [Test]
    public async Task ExecuteAsync_RowNamedDifferentlyInEveryHost_SelectsTheOtherTestsAndRunsEveryRowOfItsMethod()
    {
        using var fixture = await PlatformHostFixture
            .CreateAsync(ChangingRowProduction, ChangingRowSuite)
            .ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);
        _ = fixture.TakeStartedTests();

        var runs = await CompareAsync(fixture, execution).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(output.ToString()).Contains("3 test(s) recorded one at a time;");
            _ = await Assert
                .That(output.ToString())
                .Contains("A test of 1 method(s) was not found again in a new test host; all their rows run together.");
            _ = await Assert.That(runs.Where(run => run.Expected != run.Actual)).IsEmpty();

            // Never the unrelated test, and both rows unless a test run before them kills the mutant.
            _ = await Assert
                .That(runs.Where(run => run.Started.Contains("Unrelated", StringComparison.Ordinal)))
                .IsEmpty();

            foreach (var run in runs.Where(run => run.Actual == MutantVerdict.Survived || Is(run, "a + 3")))
            {
                _ = await Assert.That(run.Started).Contains("Rows:stable");
            }

            // One reaches only Direct.
            _ = await Assert
                .That(runs.Where(run => run.Started.Contains("One", StringComparison.Ordinal)))
                .IsNotEmpty();
            _ = await Assert
                .That(runs.Where(run => Is(run, "a + 3") && run.Started.Contains("One", StringComparison.Ordinal)))
                .IsEmpty();
            _ = await Assert
                .That(runs.Where(run => Is(run, "a + 5") && run.Actual == MutantVerdict.Killed))
                .IsNotEmpty();
        }
    }

    [Test]
    public async Task ExecuteAsync_RowsNamedDifferentlyOnlyWithAMutant_RunsTheFullSuite()
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        // With a mutant, the name of the row that reaches it is given to the other one.
        const string suite = """
            namespace Fixture;

            using System;

            public sealed class Suite
            {
                public static object[] RowsOf(string method)
                {
                    var mutated = Environment.GetEnvironmentVariable("FRAMESHIFT_ACTIVE_MUTANT") is { } id && id != "0";
                    return method != "Rows" ? null
                        : mutated ? new object[] { new Row("first", false), new Row("third", true) }
                        : new object[] { new Row("first", true), new Row("second", false) };
                }

                public void Rows(Row row) { if (row.Reaches && Subject.F(1) != 2) throw new Exception("failed"); }

                public void Other() { }
            }

            public sealed record Row(string Name, bool Reaches)
            {
                public override string ToString() => Name;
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
            _ = await Assert.That(output.ToString()).Contains("5 switched mutant(s) run only the tests");
            _ = await Assert.That(result.Verdict).IsEqualTo(MutantVerdict.Killed);
            _ = await Assert.That(fixture.TakeStartedTests()).IsEquivalentTo(["Rows:first", "Rows:third", "Other"]);
        }
    }

    [Test]
    public async Task PrepareAsync_WhenATestIsNotFoundAgain_SaysSo()
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        // The host recording a test has no row of it.
        const string suite = """
            namespace Fixture;

            using System;

            public sealed class Suite
            {
                public static object[] RowsOf(string method) =>
                    Environment.GetEnvironmentVariable("FRAMESHIFT_TEST_METHOD") is null
                        ? new object[] { 1 }
                        : new object[0];

                public void Rows(int value) { if (Subject.F(value) != 2) throw new Exception(); }
            }
            """;
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);

        _ = await Assert
            .That(output.ToString())
            .Contains("the test 'Fixture.Suite.Rows(System.Int32)' was not found again in a new test host");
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

    [Test]
    [Arguments(10, 1, 4, 3, true)] // 10 s of recording against 12 s of suite runs saved.
    [Arguments(10, 2, 4, 3, false)] // 20 s against 12 s.
    [Arguments(10, 1, 10, 1, true)] // Equal: recording does not exceed the saving.
    [Arguments(10, 1, 9, 1, false)]
    public async Task IsRecordingWorthwhile_ComparesTheRecordingWithTheSaving(
        int tests,
        int recordingHostSeconds,
        int mutants,
        int suiteSeconds,
        bool expected
    ) =>
        _ = await Assert
            .That(
                TestSelection.IsRecordingWorthwhile(
                    tests,
                    TimeSpan.FromSeconds(recordingHostSeconds),
                    mutants,
                    TimeSpan.FromSeconds(suiteSeconds)
                )
            )
            .IsEqualTo(expected);

    [Test]
    public async Task PrepareAsync_WhenRecordingCostsMoreThanItSaves_RunsTheFullSuiteWithTheSameVerdicts()
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        var others = string.Concat(Enumerable.Range(0, 30).Select(i => $"public void Other{i}() {{ }} "));
        var suite =
            "namespace Fixture; public sealed class Suite "
            + "{ public void Weak() { if (Subject.F(2) <= 0) throw new System.Exception(); } "
            + others
            + "}";
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var switchedOff = await ExecuteAllAsync(fixture, "--test-arg", "--no-progress").ConfigureAwait(false);
        var options = fixture.ParseOptions();
        options.SkipUnprofitableRecording = true;
        using var output = new StringWriter();
        var hosts = fixture.CountHosts();
        _ = fixture.TakeStartedTests();

        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert
                .That(output.ToString())
                .Contains("Tests are not selected per mutant: recording 31 test(s) is estimated to take");
            _ = await Assert.That(output.ToString()).Contains("Every switched mutant runs the full suite.");
            // The run without a mutant, the listing and two sample tests per worker: nothing else is recorded.
            var sample = Math.Min(31, 2 * options.Workers);
            _ = await Assert.That(fixture.CountHosts() - hosts).IsEqualTo(2 + sample);
            _ = await Assert.That(fixture.TakeStartedTests().Length).IsEqualTo(31 + sample);
        }

        var verdicts = new List<MutantVerdict>();

        foreach (var (mutation, tree) in fixture.Mutations)
        {
            _ = fixture.TakeStartedTests();
            verdicts.Add((await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false)).Verdict);
            _ = await Assert.That(fixture.TakeStartedTests().Length).IsEqualTo(31);
        }

        _ = await Assert.That(verdicts).IsEquivalentTo(switchedOff);
        _ = await Assert.That(verdicts).Contains(MutantVerdict.Survived);
        _ = await Assert.That(verdicts).Contains(MutantVerdict.Killed);
    }

    [Test]
    public async Task PrepareAsync_WhenRecordingSavesMoreThanItCosts_RecordsTheTests()
    {
        const string production =
            "namespace Fixture; public static class Subject { public static int F(int a) => a + 1; }";
        const string suite =
            "namespace Fixture; public sealed class Suite "
            + "{ public void Fast() { if (Subject.F(1) != 2) throw new System.Exception(); } "
            + "public void Slow() => System.Threading.Thread.Sleep(10_000); }";
        using var fixture = await PlatformHostFixture.CreateAsync(production, suite).ConfigureAwait(false);
        var options = fixture.ParseOptions();
        options.SkipUnprofitableRecording = true;
        using var output = new StringWriter();

        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);

        _ = await Assert.That(output.ToString()).Contains("2 test(s) recorded one at a time;");
    }

    private static async Task<List<MutantVerdict>> ExecuteAllAsync(
        PlatformHostFixture fixture,
        params string[] extraArgs
    )
    {
        var options = fixture.ParseOptions(extraArgs);
        using var output = new StringWriter();
        using var execution = await SwitchedExecution
            .PrepareAsync(fixture.Compilation, fixture.Mutations, options, options.Timeout, output, new PhaseTimings())
            .ConfigureAwait(false);
        var verdicts = new List<MutantVerdict>();

        foreach (var (mutation, tree) in fixture.Mutations)
        {
            verdicts.Add((await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false)).Verdict);
        }

        return verdicts;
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
