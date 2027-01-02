namespace NetEvolve.FrameShift.Execution;

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;

/// <summary>
/// Which tests reach each switched mutant. Every test is run on its own, in a test host process of its own, so
/// that type initializers and lazy caches are recorded for every test that triggers them.
/// </summary>
/// <remarks>
/// Assumes tests that do not depend on each other. A mutant reached outside a test, for example in a type
/// initializer, a fixture or background work, can only be killed by its selection: whether a test waits for such
/// work cannot be told, so a selection that passes is followed by the whole suite. Without a selection, a mutant
/// runs the whole suite straight away. No test is recorded when that costs more than it can save, see
/// <see cref="IsRecordingWorthwhile" />.
/// <para>
/// A test that does not pass on its own is never selected. What it reaches or kills cannot be told, so as long as
/// there is one, no selection is complete: a mutant survives only the whole suite.
/// </para>
/// </remarks>
internal sealed class TestSelection
{
    private const string PlatformAssemblyFileName = "Microsoft.Testing.Platform.dll";

    private readonly Dictionary<int, SelectedTests> _tests;

    private TestSelection(Dictionary<int, SelectedTests> tests) => _tests = tests;

    /// <summary>
    /// Returns the tests reaching a mutant, or <see langword="null" /> when it has to run the whole suite
    /// straight away.
    /// </summary>
    public SelectedTests? Find(int id) => _tests.GetValueOrDefault(id);

    /// <summary>
    /// Whether recording every test takes no longer than it may save. Without a selection a mutant runs the whole
    /// suite, so selecting tests saves it at most that. The number of workers divides both sides alike.
    /// </summary>
    /// <param name="tests">The number of tests.</param>
    /// <param name="recordingHost">The time of one recording host, measured on a sample of the tests.</param>
    /// <param name="mutants">The number of switched mutants.</param>
    /// <param name="suite">The time of the run of the whole suite without an active mutant.</param>
    // ponytail: ignores that workers slow each other down and that kills stop a suite early; refine if a
    // project near the limit is measured to decide wrongly.
    internal static bool IsRecordingWorthwhile(int tests, TimeSpan recordingHost, int mutants, TimeSpan suite) =>
        tests * recordingHost <= mutants * suite;

    /// <summary>
    /// Records the reaching tests of <paramref name="ids" />.
    /// </summary>
    /// <param name="options">The parsed command-line options.</param>
    /// <param name="assemblyBytes">The schemata assembly.</param>
    /// <param name="recording">The recording whose directory is compiled into that assembly.</param>
    /// <param name="reached">The mutants the run of the whole suite reached, when known.</param>
    /// <param name="ids">The mutants to select tests for.</param>
    /// <param name="suite">The time of the run of the whole suite without an active mutant.</param>
    /// <param name="cancellationToken">A token observed while the test hosts run.</param>
    /// <returns>The selection, when there is one, and what to tell the user either way.</returns>
    public static async Task<(TestSelection? Selection, string Message)> RecordAsync(
        ExecutionCliOptions options,
        byte[] assemblyBytes,
        ExecutionRecording recording,
        HashSet<int>? reached,
        int[] ids,
        TimeSpan suite,
        CancellationToken cancellationToken
    )
    {
        if (FindObstacle(options) is { } obstacle)
        {
            return Unavailable(obstacle);
        }

        // From here on, only a process that lost its environment writes into the compiled-in directory.
        recording.Clear();
        var workspaces = new ConcurrentBag<MutantSwapWorkspace>();

        try
        {
            var context = new RecordingContext(options, assemblyBytes, workspaces);
            var tests = await context.ListAsync(cancellationToken).ConfigureAwait(false);

            if (options.SkipUnprofitableRecording)
            {
                var recordingHost = await SampleAsync(context, tests, options.Workers, cancellationToken)
                    .ConfigureAwait(false);

                if (!IsRecordingWorthwhile(tests.Count, recordingHost, ids.Length, suite))
                {
                    return Unavailable(DescribeCost(tests.Count, recordingHost, ids.Length, suite, options.Workers));
                }
            }

            var (runs, changing) = await RunAllAsync(context, tests, options.Workers, cancellationToken)
                .ConfigureAwait(false);
            var lost = recording.Read(ExecutionRecording.FilePattern);

            if (reached is null || lost is null)
            {
                return Unavailable("the record of the reached mutants is incomplete");
            }

            // Reached outside a test or by a process that cannot be attributed to one: a pass proves nothing.
            var full = new HashSet<int>(lost);
            full.UnionWith(runs.SelectMany(run => run.Outside));
            var selection = Select(ids, full, runs);
            return (selection, Describe(selection, runs, ids.Length, changing));
        }
        catch (IOException exception)
        {
            return Unavailable(exception.Message.TrimEnd('.'));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable("a test host in server mode timed out");
        }
        finally
        {
            foreach (var workspace in workspaces)
            {
                workspace.Dispose();
            }
        }
    }

    private static string Describe(TestSelection selection, IReadOnlyList<TestRecord> runs, int mutants, int changing)
    {
        var complete = selection._tests.Values.Count(selected => selected.Complete);
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"{runs.Count} test(s) recorded one at a time; {complete} switched mutant(s) run only the "
                + $"tests that reach them, {selection._tests.Count - complete} run those first and the full "
                + $"suite unless one fails, {mutants - selection._tests.Count} run the full suite."
        );

        if (changing > 0)
        {
            message += string.Create(
                CultureInfo.InvariantCulture,
                $" A test of {changing} method(s) was not found again in a new test host; all their rows run together."
            );
        }

        var failing = runs.Where(run => !run.Passed).ToList();

        if (failing.Count > 0)
        {
            message += string.Create(
                CultureInfo.InvariantCulture,
                $" {failing.Count} test(s) do not pass on their own in server mode, for example '{failing[0].Test.Name}'; they are never selected, and no mutant survives without the full suite."
            );
        }

        return message;
    }

    private static string DescribeCost(int tests, TimeSpan recordingHost, int mutants, TimeSpan suite, int workers) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"recording {tests} test(s) is estimated to take {tests * recordingHost.TotalSeconds / workers:F0} s, "
                + $"more than the {mutants * suite.TotalSeconds / workers:F0} s it could save across {mutants} "
                + $"switched mutant(s) (recording host {recordingHost.TotalSeconds:F2} s, "
                + $"full suite {suite.TotalSeconds:F2} s, {workers} worker(s))"
        );

    // Records two tests per worker, spread over the suite, as many at once as the recording does, and returns the
    // mean time of their hosts. The records are discarded.
    private static async Task<TimeSpan> SampleAsync(
        RecordingContext context,
        IReadOnlyList<TestUnit> tests,
        int workers,
        CancellationToken cancellationToken
    )
    {
        var count = Math.Min(tests.Count, 2 * workers);
        var sample = Enumerable.Range(0, count).Select(index => tests[index * tests.Count / count]).ToList();
        var runs = await RunEachAsync(context, sample, workers, cancellationToken).ConfigureAwait(false);

        // A test not found again has no time: recording finds that out, as without an estimate.
        var times = runs.OfType<TestRecord>().Select(run => run.Host.Ticks).ToList();

        return times.Count == 0 ? TimeSpan.Zero : TimeSpan.FromTicks((long)times.Average());
    }

    private static (TestSelection?, string) Unavailable(string reason) =>
        (null, $"Tests are not selected per mutant: {reason}. Every switched mutant runs the full suite.");

    private static string? FindObstacle(ExecutionCliOptions options)
    {
        if (!options.SelectTests)
        {
            return "selection is switched off";
        }

        if (!File.Exists(Path.Combine(options.TestOutputDirectory, PlatformAssemblyFileName)))
        {
            return "the test project does not use Microsoft.Testing.Platform";
        }

        // Server mode may ignore filters, so only arguments that merely stop a run early are accepted.
        var arguments = options.TestArguments.IsDefault ? [] : options.TestArguments;

        for (var index = 0; index < arguments.Length; index++)
        {
            var hasValue = arguments[index] is "--stop-on-fail" or "--maximum-failed-tests";

            if (!hasValue && arguments[index] is not ("--fail-fast" or "-stopOnFail"))
            {
                return $"the test argument '{arguments[index]}' might change which tests run";
            }

            index += hasValue ? 1 : 0;
        }

        return null;
    }

    // Records every test, and every row of a method together when one of its rows is not found again.
    private static async Task<(IReadOnlyList<TestRecord> Runs, int Changing)> RunAllAsync(
        RecordingContext context,
        IReadOnlyList<TestUnit> tests,
        int workers,
        CancellationToken cancellationToken
    )
    {
        var runs = await RunEachAsync(context, tests, workers, cancellationToken).ConfigureAwait(false);
        var methods = tests
            .Where((_, index) => runs[index] is null)
            // Without their names, the rows of a method cannot be told from other tests.
            .Select(test =>
                test.Type.Length > 0 && test.Method.Length > 0
                    ? test with
                    {
                        DisplayName = null,
                        ListedNames = [],
                    }
                    : throw NotFound(test)
            )
            .DistinctBy(test => (test.Type, test.Method))
            .ToList();
        var changed = methods.Select(test => (test.Type, test.Method)).ToHashSet();
        var rows = await RunEachAsync(context, methods, workers, cancellationToken).ConfigureAwait(false);

        return (
            [
                .. runs.OfType<TestRecord>().Where(run => !changed.Contains((run.Test.Type, run.Test.Method))),
                .. rows.Select((run, index) => run ?? throw NotFound(methods[index])),
            ],
            methods.Count
        );
    }

    private static IOException NotFound(TestUnit test) =>
        new IOException($"the test '{test.Name}' was not found again in a new test host");

    // A test that the host recording it does not find has no record.
    private static async Task<TestRecord?[]> RunEachAsync(
        RecordingContext context,
        IReadOnlyList<TestUnit> tests,
        int workers,
        CancellationToken cancellationToken
    )
    {
        var runs = new TestRecord?[tests.Count];
        await Parallel
            .ForEachAsync(
                Enumerable.Range(0, tests.Count),
                new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken },
                async (index, token) => runs[index] = await context.RunAsync(tests[index], token).ConfigureAwait(false)
            )
            .ConfigureAwait(false);

        return runs;
    }

    private static TestSelection Select(int[] ids, HashSet<int> full, IReadOnlyList<TestRecord> runs)
    {
        var selected = new Dictionary<int, SelectedTests>();
        var allPass = runs.All(run => run.Passed);

        foreach (var id in ids)
        {
            var reaching = runs.Where(run => run.Reached.Contains(id)).ToList();

            var complete = allPass && !full.Contains(id);

            // ponytail: running most of the suite twice costs more than a kill saves; tune the half if measured.
            if (reaching.Count > 0 && (complete || reaching.Count * 2 <= runs.Count))
            {
                // Data that differs per host may reach other code per host, so such a method always runs.
                reaching =
                [
                    .. reaching
                        .Union(runs.Where(run => run.Passed && run.Test.DisplayName is null))
                        .OrderBy(run => run.Duration),
                ];
                selected.Add(
                    id,
                    new SelectedTests(
                        [.. reaching.Select(run => run.Test)],
                        TimeSpan.FromTicks(reaching.Sum(run => run.Elapsed.Ticks)),
                        complete
                    )
                );
            }
        }

        return new TestSelection(selected);
    }

    private sealed record TestRecord(
        TestUnit Test,
        bool Passed,
        TimeSpan Duration,
        HashSet<int> Reached,
        HashSet<int> Outside,
        TimeSpan Elapsed,
        TimeSpan Host
    );

    private sealed class RecordingContext(
        ExecutionCliOptions options,
        byte[] assemblyBytes,
        ConcurrentBag<MutantSwapWorkspace> workspaces
    )
    {
        /// <summary>
        /// Returns every test of the suite. Throws <see cref="IOException" /> when a host in server mode names
        /// none.
        /// </summary>
        public async Task<IReadOnlyList<TestUnit>> ListAsync(CancellationToken cancellationToken)
        {
            // Nothing is recorded into a directory of its own: what discovery reaches stays unattributed.
            var (tests, _) = await RunHostAsync(
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [MutantSchemataBuilder.EnvironmentVariableName] = "0",
                    },
                    async (session, token) =>
                        (await session.DiscoverTestsAsync(token).ConfigureAwait(false))
                            .GroupBy(test => (test.Key.Type, test.Key.Method))
                            .SelectMany(method =>
                            {
                                var names = TestUnit.Names(method.SelectMany(test => test));

                                return method.Select(test => new TestUnit(
                                    method.Key.Type,
                                    method.Key.Method,
                                    names,
                                    test.Key.DisplayName
                                ));
                            })
                            .ToList(),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return tests.Count > 0 ? tests : throw new IOException("the test host lists no test in server mode");
        }

        /// <summary>
        /// Runs one test without an active mutant in a new host and returns what it reached, or
        /// <see langword="null" /> when the host does not find it. A test that does not pass reaches nothing that
        /// could be relied on. Throws <see cref="IOException" /> when a passing test is not recorded completely.
        /// </summary>
        public async Task<TestRecord?> RunAsync(TestUnit test, CancellationToken cancellationToken)
        {
            using var recording = ExecutionRecording.Create();
            var environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MutantSchemataBuilder.EnvironmentVariableName] = "0",
                [MutantSchemataBuilder.RecordDirectoryVariableName] = recording.DirectoryPath,
                [MutantSchemataBuilder.TestTypeVariableName] = test.Type,
                // A host may name the parameters along with the method; a stack frame does not.
                [MutantSchemataBuilder.TestMethodVariableName] = test.Method.Split('(', '`', '<')[0],
            };
            var start = Stopwatch.GetTimestamp();
            var (outcome, host) = await RunHostAsync(
                    environment,
                    async (session, token) =>
                    {
                        var found = test.FindIn(await session.DiscoverTestsAsync(token).ConfigureAwait(false)).ToList();

                        if (found.Count == 0)
                        {
                            return ((TimeSpan Duration, bool Passed)?)null;
                        }

                        var results = await session.RunTestsAsync(found, token).ConfigureAwait(false);

                        return results is { } passed && !passed.Any(result => result.Failed)
                            ? (TimeSpan.FromTicks(passed.Sum(result => result.Duration.Ticks)), true)
                            : (TimeSpan.Zero, false);
                    },
                    cancellationToken,
                    // A host with a failed test exits with an error code.
                    mayFail: result => result is { Passed: false }
                )
                .ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(start);

            if (outcome is { Passed: false })
            {
                return new TestRecord(test, false, TimeSpan.Zero, [], [], elapsed, host);
            }

            var reached = recording.Read(ExecutionRecording.FilePattern);
            var outside = recording.Read(ExecutionRecording.OutsideFilePattern);

            return reached is null || outside is null
                    ? throw new IOException("the record of the reached mutants is incomplete")
                : outcome is { } ran ? new TestRecord(test, true, ran.Duration, reached, outside, elapsed, host)
                : null;
        }

        /// <summary>
        /// Starts a host in a workspace of the recording, lets <paramref name="use" /> talk to it and requires
        /// it to exit with code <c>0</c> unless <paramref name="mayFail" /> says otherwise. The time returned is that
        /// of the host, without the workspace.
        /// </summary>
        private async Task<(T Result, TimeSpan Elapsed)> RunHostAsync<T>(
            Dictionary<string, string> environment,
            Func<TestServerSession, CancellationToken, Task<T>> use,
            CancellationToken cancellationToken,
            Func<T, bool>? mayFail = null
        )
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.Timeout);

            if (!workspaces.TryTake(out var workspace))
            {
                workspace = MutantSwapWorkspace.Prepare(
                    options.TestOutputDirectory,
                    options.ProductionAssemblyFileName,
                    assemblyBytes
                );
            }

            var start = Stopwatch.GetTimestamp();

            try
            {
                using var session = await TestServerSession
                    .StartAsync(
                        Path.Combine(workspace.Directory, options.TestAssemblyFileName),
                        options.TestArguments,
                        environment,
                        timeout.Token
                    )
                    .ConfigureAwait(false);
                var result = await use(session, timeout.Token).ConfigureAwait(false);

                return await session.ExitAsync(timeout.Token).ConfigureAwait(false) || mayFail?.Invoke(result) == true
                    ? (result, Stopwatch.GetElapsedTime(start))
                    : throw new IOException("a test host in server mode did not exit with code 0");
            }
            finally
            {
                workspaces.Add(workspace);
            }
        }
    }
}
