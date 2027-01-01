namespace NetEvolve.FrameShift.Execution;

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Equivalence;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// Executes the mutants of one run: by switching the schemata assembly where it contains them, each in a test
/// host process of its own, and by a build of their own otherwise. Provably equivalent mutants are not
/// executed either way, and neither are switched mutants the run without an active mutant never reached or whose
/// value never differed from the original's in it.
/// </summary>
/// <remarks>
/// A switched mutant runs the tests reaching it first, or only those, when <see cref="TestSelection" /> knows
/// them.
/// The workspaces holding the schemata assembly are reused, at most one per concurrent caller. Disposing
/// removes them, so it must not happen while a mutant is still executing.
/// </remarks>
internal sealed class SwitchedExecution : IDisposable
{
    private readonly Compilation _compilation;
    private readonly ExecutionCliOptions _options;
    private readonly TimeSpan _mutantTimeout;
    private readonly PhaseTimings _timings;
    private readonly Dictionary<Mutation, string> _equivalent;
    private readonly Dictionary<Mutation, int> _ids = new Dictionary<Mutation, int>(ReferenceEqualityComparer.Instance);

    // Equivalent mutants the schemata assembly proved to compile, so that they need no build of their own.
    private readonly HashSet<Mutation> _compiled = new HashSet<Mutation>(ReferenceEqualityComparer.Instance);

    // Switched mutants the run without an active mutant never reached, so that no test can kill them.
    private readonly HashSet<Mutation> _unreached = new HashSet<Mutation>(ReferenceEqualityComparer.Instance);

    // Switched mutants whose value never differed from the original's in that run.
    private readonly HashSet<Mutation> _unchanged = new HashSet<Mutation>(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentBag<MutantSwapWorkspace> _idle = [];

    // Mutants not executed because another one of their group is.
    private int _duplicates;
    private byte[]? _assemblyBytes;
    private TestSelection? _selection;
    private int _total;

    private SwitchedExecution(
        Compilation compilation,
        ExecutionCliOptions options,
        TimeSpan mutantTimeout,
        PhaseTimings timings,
        Dictionary<Mutation, string> equivalent
    )
    {
        _compilation = compilation;
        _options = options;
        _mutantTimeout = mutantTimeout;
        _timings = timings;
        _equivalent = equivalent;
        MutantArguments = options.TestArguments;
    }

    /// <summary>
    /// Gets or sets the arguments of every mutant run. Unlike the run without an active mutant, such a run may
    /// stop at the first failing test.
    /// </summary>
    public ImmutableArray<string> MutantArguments { get; set; }

    /// <summary>
    /// Gets the number of mutants executed by switching.
    /// </summary>
    public int Switched => _ids.Count;

    /// <summary>
    /// Gets the number of mutants executed by a build of their own.
    /// </summary>
    public int Rebuilt => _total - _ids.Count - _equivalent.Count - _unreached.Count - _unchanged.Count - _duplicates;

    /// <summary>
    /// Gets the indices of the mutations that are the same program, see <see cref="DuplicateMutants" />. Only
    /// the first of each group has to be executed; its result holds for the others.
    /// </summary>
    public ImmutableArray<ImmutableArray<int>> Groups { get; private set; }

    /// <summary>
    /// Builds the schemata assembly and runs the test host against it without an active mutant. When that
    /// fails, a warning is written and every mutant is built on its own.
    /// </summary>
    /// <param name="compilation">The unmutated compilation, whose baseline has already passed.</param>
    /// <param name="mutations">Every mutation of the run together with its tree.</param>
    /// <param name="options">
    /// The parsed command-line options. The run without an active mutant gets their whole timeout, like the
    /// baseline.
    /// </param>
    /// <param name="mutantTimeout">The time one mutant may run.</param>
    /// <param name="output">Where the warning is written.</param>
    /// <param name="timings">Collects the time spent in each phase.</param>
    /// <param name="cancellationToken">A token observed while building and running.</param>
    /// <returns>The prepared execution. The caller owns it and must dispose it.</returns>
    public static async Task<SwitchedExecution> PrepareAsync(
        CSharpCompilation compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> mutations,
        ExecutionCliOptions options,
        TimeSpan mutantTimeout,
        TextWriter output,
        PhaseTimings timings,
        CancellationToken cancellationToken = default
    )
    {
        var equivalent = FindEquivalent(compilation, mutations, cancellationToken);
        var execution = new SwitchedExecution(compilation, options, mutantTimeout, timings, equivalent)
        {
            _total = mutations.Length,
        };

        try
        {
            await execution.SwitchAsync(compilation, mutations, output, cancellationToken).ConfigureAwait(false);

            return execution;
        }
        catch
        {
            execution.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Builds and checks the schemata assembly and, when it passes, takes over its mutants and their tests.
    /// </summary>
    private async Task SwitchAsync(
        CSharpCompilation compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> mutations,
        TextWriter output,
        CancellationToken cancellationToken
    )
    {
        using var recording = ExecutionRecording.Create();
        var emitStart = Stopwatch.GetTimestamp();
        var schemata = MutantSchemataBuilder.Build(compilation, mutations, recording.DirectoryPath, cancellationToken);
        _timings.AddEmit(Stopwatch.GetElapsedTime(emitStart));

        var failure = schemata.AssemblyBytes is null ? "the switched assembly does not compile" : null;
        HashSet<int>? reached = null;
        var suite = TimeSpan.Zero;

        if (failure is null && schemata.Included.Any(mutant => !_equivalent.ContainsKey(mutant.Mutation)))
        {
            var checkStart = Stopwatch.GetTimestamp();
            failure = await CheckAsync(schemata.AssemblyBytes!, _options, cancellationToken).ConfigureAwait(false);
            suite = Stopwatch.GetElapsedTime(checkStart);
            reached = recording.Read();
        }

        if (failure is not null)
        {
            await output.WriteLineAsync($"Warning: {failure}; every mutant is built on its own.").ConfigureAwait(false);
        }

        if (failure is null)
        {
            Include(schemata, reached);
        }

        Deduplicate(mutations, DuplicateMutants.Group(compilation, mutations, cancellationToken));

        if (failure is null)
        {
            await SelectTestsAsync(recording, reached, suite, output, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Executes one mutant. Safe to call from several workers at once.
    /// </summary>
    /// <param name="mutation">The mutation, one of those passed to <see cref="PrepareAsync" />.</param>
    /// <param name="tree">The unmutated syntax tree it belongs to.</param>
    /// <param name="cancellationToken">A token observed while building and running.</param>
    /// <returns>The execution-based result of the mutant.</returns>
    public async Task<MutantExecutionResult> ExecuteAsync(
        Mutation mutation,
        SyntaxTree tree,
        CancellationToken cancellationToken = default
    )
    {
        if (Skip(mutation) is { } skipped)
        {
            return skipped;
        }

        var reason = _equivalent.GetValueOrDefault(mutation);

        if (!_ids.TryGetValue(mutation, out var id))
        {
            return await MutationExecutionEngine
                .ExecuteViaTestHostAsync(
                    _compilation,
                    mutation,
                    tree,
                    _options.TestOutputDirectory,
                    _options.ProductionAssemblyFileName,
                    _options.TestAssemblyFileName,
                    _mutantTimeout,
                    _timings,
                    MutantArguments,
                    reason,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return await ExecuteSwitchedAsync(mutation, id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a switched mutant: against the tests that reach it when those are known, and against the whole suite
    /// when they give no result.
    /// </summary>
    private async Task<MutantExecutionResult> ExecuteSwitchedAsync(
        Mutation mutation,
        int id,
        CancellationToken cancellationToken
    )
    {
        var workspace = Rent(id);
        var hostStart = Stopwatch.GetTimestamp();

        try
        {
            var testAssemblyPath = Path.Combine(workspace.Directory, _options.TestAssemblyFileName);

            if (_selection?.Find(id) is { } selected)
            {
                var result = await SelectedTestRun
                    .ExecuteAsync(
                        mutation,
                        id,
                        selected,
                        testAssemblyPath,
                        _options.TestArguments,
                        MutationExecutionCli.DeriveMutantTimeout(_mutantTimeout, selected.Duration),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (result is not null)
                {
                    return result;
                }
            }

            var runResult = await ProcessTestHostRunner
                .RunAsync(
                    testAssemblyPath,
                    _mutantTimeout,
                    MutantArguments,
                    activeMutant: id,
                    cancellationToken: cancellationToken
                )
                .ConfigureAwait(false);

            return MutationExecutionEngine.Classify(mutation, runResult);
        }
        finally
        {
            _timings.AddTestHost(Stopwatch.GetElapsedTime(hostStart));
            _idle.Add(workspace);
        }
    }

    // The result of a mutant that needs no test host run, or null.
    private MutantExecutionResult? Skip(Mutation mutation)
    {
        if (_compiled.Contains(mutation))
        {
            return new MutantExecutionResult(mutation, MutantVerdict.Survived)
            {
                EquivalenceReason = _equivalent[mutation],
            };
        }

        if (_unreached.Contains(mutation))
        {
            return new MutantExecutionResult(mutation, MutantVerdict.Survived) { Unreached = true };
        }

        return _unchanged.Contains(mutation)
            ? new MutantExecutionResult(mutation, MutantVerdict.Survived) { Unchanged = true }
            : null;
    }

    /// <summary>
    /// Removes the workspaces.
    /// </summary>
    public void Dispose()
    {
        var start = Stopwatch.GetTimestamp();

        while (_idle.TryTake(out var workspace))
        {
            workspace.Dispose();
        }

        _timings.AddWorkspace(Stopwatch.GetElapsedTime(start));
    }

    private static Dictionary<Mutation, string> FindEquivalent(
        CSharpCompilation compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> mutations,
        CancellationToken cancellationToken
    )
    {
        var equivalent = new Dictionary<Mutation, string>(ReferenceEqualityComparer.Instance);
        var unreachableCode = new UnreachableCodeDiagnosticsCache();

        foreach (var (mutation, tree) in mutations)
        {
            // Only a proof spares the test host run: a mutant excluded by policy may well be killed.
            var verdict = EquivalenceClassifier.Classify(
                mutation,
                compilation.GetSemanticModel(tree),
                cancellationToken,
                unreachableCode
            );

            if (verdict.IsProvablyEquivalent)
            {
                equivalent.Add(mutation, verdict.Reason!);
            }
        }

        return equivalent;
    }

    private void Include(MutantSchemataResult schemata, HashSet<int>? reached)
    {
        _assemblyBytes = schemata.AssemblyBytes;

        foreach (var mutant in schemata.Included)
        {
            if (_equivalent.ContainsKey(mutant.Mutation))
            {
                _ = _compiled.Add(mutant.Mutation);
            }
            else if (reached?.Contains(mutant.Id) == false && !reached.Contains(-mutant.Id))
            {
                _ = _unreached.Add(mutant.Mutation);
            }
            else if (mutant.ObservesValue && reached?.Contains(-mutant.Id) == false)
            {
                _ = _unchanged.Add(mutant.Mutation);
            }
            else
            {
                _ids.Add(mutant.Mutation, mutant.Id);
            }
        }
    }

    /// <summary>
    /// Records which tests reach each switched mutant and says how many of them run only those.
    /// </summary>
    private async Task SelectTestsAsync(
        ExecutionRecording recording,
        HashSet<int>? reached,
        TimeSpan suite,
        TextWriter output,
        CancellationToken cancellationToken
    )
    {
        if (_ids.Count == 0)
        {
            return;
        }

        var (selection, message) = await TestSelection
            .RecordAsync(_options, _assemblyBytes!, recording, reached, [.. _ids.Values], suite, cancellationToken)
            .ConfigureAwait(false);
        _selection = selection;
        await output.WriteLineAsync(message).ConfigureAwait(false);
    }

    // Puts the cheapest mutant of each group first and forgets how the others would have been executed.
    private void Deduplicate(
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> mutations,
        ImmutableArray<ImmutableArray<int>> groups
    )
    {
        Groups =
        [
            .. groups.Select(group => group.OrderBy(index => Cost(mutations[index].Mutation)).ToImmutableArray()),
        ];

        foreach (var mutation in Groups.SelectMany(group => group.Skip(1)).Select(index => mutations[index].Mutation))
        {
            _ = _ids.Remove(mutation);
            _ = _compiled.Remove(mutation);
            _ = _unreached.Remove(mutation);
            _ = _unchanged.Remove(mutation);
            _duplicates += _equivalent.ContainsKey(mutation) ? 0 : 1;
        }
    }

    // Already decided before equivalent, before switched, before a build of its own.
    private int Cost(Mutation mutation) =>
        _compiled.Contains(mutation) || _unreached.Contains(mutation) || _unchanged.Contains(mutation) ? 0
        : _equivalent.ContainsKey(mutation) ? 1
        : _ids.ContainsKey(mutation) ? 2
        : 3;

    // A workspace whose production assembly activates the mutant even without the environment variable.
    private MutantSwapWorkspace Rent(int id)
    {
        var start = Stopwatch.GetTimestamp();
        var assemblyBytes = MutantSchemataBuilder.Activate(_assemblyBytes!, id);

        if (
            _idle.TryTake(out var workspace)
            && !workspace.TryReplace(_options.ProductionAssemblyFileName, assemblyBytes)
        )
        {
            // Something still holds the assembly, for example a child process left behind: take a fresh copy.
            workspace.Dispose();
            workspace = null;
        }

        workspace ??= MutantSwapWorkspace.Prepare(
            _options.TestOutputDirectory,
            _options.ProductionAssemblyFileName,
            assemblyBytes
        );
        _timings.AddWorkspace(Stopwatch.GetElapsedTime(start));

        return workspace;
    }

    /// <summary>
    /// Returns why the test host does not pass with the schemata assembly and no active mutant, or
    /// <see langword="null" /> when it does. Its workspace is thrown away, so that nothing the run leaves
    /// behind reaches a mutant.
    /// </summary>
    private static async Task<string?> CheckAsync(
        byte[] assemblyBytes,
        ExecutionCliOptions options,
        CancellationToken cancellationToken
    )
    {
        var runResult = await MutationExecutionEngine
            .RunTestHostAsync(
                assemblyBytes,
                options.TestOutputDirectory,
                options.ProductionAssemblyFileName,
                options.TestAssemblyFileName,
                options.Timeout,
                testArguments: options.TestArguments,
                activeMutant: 0,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        if (runResult.ExitCode == 0)
        {
            return null;
        }

        var reason = runResult.TimedOut
            ? "timed out"
            : string.Create(CultureInfo.InvariantCulture, $"failed with exit code {runResult.ExitCode}");

        return $"the test host {reason} with the switched assembly and no active mutant";
    }
}
