namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Execution.Reports;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// The runnable core of the execution CLI: recompile the given production source files, generate every
/// candidate mutation of those to mutate, and run each one through <see cref="SwitchedExecution" /> against the given,
/// already-built test project.
/// </summary>
/// <remarks>
/// The production compilation is deliberately built fresh from source here, referencing every other
/// assembly already sitting in the test output directory, instead of loading the project file through
/// MSBuild. That keeps this CLI independent of the SDK resolution logic a full project evaluation would
/// need, at the cost of a real limitation: a production project with source generators, conditional
/// compilation symbols, or references that are not simply "every DLL already in the test output
/// directory" is not reproduced faithfully. Closing that gap by evaluating the real project file is left
/// as follow-up work.
/// </remarks>
internal static class MutationExecutionCli
{
    private const string DllSearchPattern = "*.dll";

    /// <summary>
    /// Runs a full mutation pass and writes progress and the final score to <paramref name="output" />.
    /// </summary>
    /// <param name="options">The parsed command-line options.</param>
    /// <param name="output">Where progress and the final score are written.</param>
    /// <param name="cancellationToken">A token observed between mutants.</param>
    /// <returns>
    /// The aggregated score of the run, or <see langword="null" /> when the test assembly cannot execute tests,
    /// or the unmutated baseline did not compile, failed, timed out or ran no test. No mutant is
    /// executed and no report is
    /// written then.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="options" /> or <paramref name="output" /> is <see langword="null" />.
    /// </exception>
    public static async Task<MutationScore?> RunAsync(
        ExecutionCliOptions options,
        TextWriter output,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);

        HostMemoryLimit.Apply(options);

        var runStart = Stopwatch.GetTimestamp();
        CSharpCompilation compilation;
        ImmutableArray<SyntaxTree> sourceTrees;

        try
        {
            (compilation, sourceTrees) = CreateCompilation(options);
        }
        catch (InvalidOperationException exception)
        {
            await output.WriteLineAsync("Baseline failed: " + exception.Message).ConfigureAwait(false);

            return null;
        }

        var baselineStart = Stopwatch.GetTimestamp();

        if (
            await VerifyTestHostAsync(compilation, options, output, cancellationToken).ConfigureAwait(false)
            is not
            (var baselineAssembly, var discarded)
        )
        {
            return null;
        }

        var baselineDuration = Stopwatch.GetElapsedTime(baselineStart) - discarded;

        if (HostMemoryLimit.EndOnOutOfMemory() is { } warning)
        {
            await output.WriteLineAsync(warning).ConfigureAwait(false);
        }

        var mutations = CreateMutations(
            compilation,
            sourceTrees.Where(tree => options.MutatedFilePaths.Contains(tree.FilePath, StringComparer.Ordinal))
        );

        var mutantTimeout = DeriveMutantTimeout(options.Timeout, baselineDuration);
        await ReportPlanAsync(output, mutations.Length, options.MutatedFilePaths.Length, mutantTimeout)
            .ConfigureAwait(false);

        using var failFast = await FailFast
            .DetectAsync(baselineAssembly, options, cancellationToken)
            .ConfigureAwait(false);
        await output.WriteLineAsync(failFast.Message).ConfigureAwait(false);

        var timings = new PhaseTimings();
        var mutantsStart = Stopwatch.GetTimestamp();
        var results = await ExecuteMutantsAsync(
                compilation,
                mutations,
                options,
                mutantTimeout,
                failFast.Arguments,
                output,
                timings,
                cancellationToken
            )
            .ConfigureAwait(false);

        var mutantsDuration = Stopwatch.GetElapsedTime(mutantsStart);
        var score = MutationScore.FromResults(results);
        await ReportScoreAsync(output, score).ConfigureAwait(false);
        await ReportTimingsAsync(
                output,
                baselineDuration,
                Stopwatch.GetElapsedTime(runStart),
                mutations.Length == 0 ? 0 : mutations.Length / mutantsDuration.TotalSeconds,
                timings
            )
            .ConfigureAwait(false);
        await WriteReportAsync(options, output, ExecutionReport.FromScore(score)).ConfigureAwait(false);

        return score;
    }

    private static Task ReportPlanAsync(TextWriter output, int mutations, int files, TimeSpan mutantTimeout) =>
        output.WriteLineAsync(
            string.Create(
                CultureInfo.InvariantCulture,
                $"""
                Found {mutations} candidate mutation(s) across {files} file(s).
                Timeout per mutant: {mutantTimeout.TotalSeconds:F2} s
                """
            )
        );

    private static async Task<ImmutableArray<MutantExecutionResult>> ExecuteMutantsAsync(
        CSharpCompilation compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> mutations,
        ExecutionCliOptions options,
        TimeSpan mutantTimeout,
        ImmutableArray<string> mutantArguments,
        TextWriter output,
        PhaseTimings timings,
        CancellationToken cancellationToken
    )
    {
        var results = new MutantExecutionResult[mutations.Length];
        using var outputLock = new SemaphoreSlim(1, 1);
        using var execution = await SwitchedExecution
            .PrepareAsync(compilation, mutations, options, mutantTimeout, output, timings, cancellationToken)
            .ConfigureAwait(false);
        execution.MutantArguments = mutantArguments;
        var copied = mutations.Length - execution.Groups.Length;
        await output
            .WriteLineAsync(
                $"{execution.Switched} mutant(s) run by switching, "
                    + $"{execution.Rebuilt} by a build of their own."
                    + (copied > 0 ? $" {copied} take the verdict of an identical mutant." : null)
            )
            .ConfigureAwait(false);

        await Parallel
            .ForEachAsync(
                execution.Groups,
                new ParallelOptions { MaxDegreeOfParallelism = options.Workers, CancellationToken = cancellationToken },
                async (group, token) =>
                {
                    var (first, firstTree) = mutations[group[0]];
                    var executed = await execution.ExecuteAsync(first, firstTree, token).ConfigureAwait(false);

                    foreach (var index in group)
                    {
                        var (mutation, tree) = mutations[index];
                        var result = index == group[0] ? executed : executed.CopyTo(mutation);

                        results[index] = result;

                        await outputLock.WaitAsync(token).ConfigureAwait(false);

                        try
                        {
                            await ReportResultAsync(output, index, mutations.Length, mutation, tree, result)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            _ = outputLock.Release();
                        }
                    }
                }
            )
            .ConfigureAwait(false);

        return [.. results];
    }

    /// <summary>
    /// Returns how long one mutant may run: 10 seconds plus five times the baseline, so that an endless loop
    /// does not block a worker on a fast suite. <paramref name="configuredTimeout" /> is the upper limit.
    /// </summary>
    internal static TimeSpan DeriveMutantTimeout(TimeSpan configuredTimeout, TimeSpan baselineDuration)
    {
        var derived = TimeSpan.FromSeconds(10) + (5 * baselineDuration);

        return derived < configuredTimeout ? derived : configuredTimeout;
    }

    /// <summary>
    /// Rejects a test assembly that cannot execute tests, which would pass every run, and verifies the
    /// baseline otherwise.
    /// </summary>
    /// <returns>
    /// The assembly the baseline passed with and the time <see cref="BaselineRun" /> discarded, or
    /// <see langword="null" />.
    /// </returns>
    private static async Task<(byte[] Assembly, TimeSpan Discarded)?> VerifyTestHostAsync(
        Compilation compilation,
        ExecutionCliOptions options,
        TextWriter output,
        CancellationToken cancellationToken
    )
    {
        var testAssemblyPath = Path.Combine(options.TestOutputDirectory, options.TestAssemblyFileName);

        if (!ProcessTestHostRunner.HasGeneratedEmptyEntryPoint(testAssemblyPath))
        {
            return await VerifyBaselineAsync(compilation, options, output, cancellationToken).ConfigureAwait(false);
        }

        await output
            .WriteLineAsync(
                $"Test run failed: '{options.TestAssemblyFileName}' cannot execute tests under 'dotnet exec'. "
                    + "Its entry point is the empty one Microsoft.NET.Test.Sdk generates, as for an xUnit v2 "
                    + "project. Use a test project with a runner of its own, for example xUnit v3, TUnit, or the "
                    + "MSTest or NUnit runner."
            )
            .ConfigureAwait(false);

        return null;
    }

    /// <summary>
    /// Runs the test host against the unmutated, recompiled production assembly. Without a green run here,
    /// every mutant would be reported as killed. The recompiled assembly is used on purpose: the original
    /// one would not reveal that the rebuild from source differs from it.
    /// </summary>
    /// <returns>
    /// The assembly the baseline passed with and the time <see cref="BaselineRun" /> discarded, or
    /// <see langword="null" />.
    /// </returns>
    private static async Task<(byte[] Assembly, TimeSpan Discarded)?> VerifyBaselineAsync(
        Compilation compilation,
        ExecutionCliOptions options,
        TextWriter output,
        CancellationToken cancellationToken
    )
    {
        var emitResult = MutantAssemblyBuilder.TryEmit(compilation, cancellationToken);

        if (!emitResult.Success)
        {
            var errors = emitResult.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            await output
                .WriteLineAsync(
                    "Baseline failed: the unmutated production sources do not compile."
                        + Environment.NewLine
                        + string.Join(Environment.NewLine, errors)
                )
                .ConfigureAwait(false);

            return null;
        }

        var (runResult, noTestRan, discarded) = await BaselineRun
            .RunAsync(emitResult.AssemblyBytes!, options, cancellationToken)
            .ConfigureAwait(false);

        if (noTestRan)
        {
            await output
                .WriteLineAsync(
                    "Test run failed: the test host ran no test without any mutation, so no mutant could be killed. "
                        + "Check for skipped tests and for --test-arg values that filter every test out."
                        + Environment.NewLine
                        + runResult.StandardOutput
                        + runResult.StandardError
                )
                .ConfigureAwait(false);

            return null;
        }

        if (runResult.ExitCode == 0)
        {
            return (emitResult.AssemblyBytes!, discarded);
        }

        var reason = runResult.TimedOut
            ? string.Create(CultureInfo.InvariantCulture, $"timed out after {options.Timeout.TotalSeconds} second(s)")
            : string.Create(CultureInfo.InvariantCulture, $"failed with exit code {runResult.ExitCode}");
        await output
            .WriteLineAsync(
                $"Baseline failed: the test host {reason} without any mutation."
                    + Environment.NewLine
                    + HostMemoryLimit.Hint
                    + runResult.StandardOutput
                    + runResult.StandardError
            )
            .ConfigureAwait(false);

        return null;
    }

    /// <summary>
    /// The environment variable a GitHub Actions job exposes the path of its step summary file under; see
    /// https://docs.github.com/actions/using-workflows/workflow-commands-for-github-actions#adding-a-job-summary.
    /// </summary>
    private const string GitHubStepSummaryEnvironmentVariable = "GITHUB_STEP_SUMMARY";

    /// <summary>
    /// Writes the end-of-run report in the format <paramref name="options" /> selected.
    /// </summary>
    private static async Task WriteReportAsync(ExecutionCliOptions options, TextWriter output, ExecutionReport report)
    {
        if (options.ReportFormat == ReportFormat.Html)
        {
            var html = HtmlExecutionReportWriter.Write(report);
            await File.WriteAllTextAsync(options.ReportPath!, html).ConfigureAwait(false);

            return;
        }

        if (options.ReportFormat == ReportFormat.GitHubSummary)
        {
            var summaryPath = Environment.GetEnvironmentVariable(GitHubStepSummaryEnvironmentVariable);

            if (string.IsNullOrEmpty(summaryPath))
            {
                throw new InvalidOperationException(
                    $"The '{GitHubStepSummaryEnvironmentVariable}' environment variable is not set; "
                        + "'github-summary' is only usable inside a GitHub Actions job."
                );
            }

            var summaryMarkdown = MarkdownExecutionReportWriter.Write(report);
            await File.AppendAllTextAsync(summaryPath, summaryMarkdown + Environment.NewLine).ConfigureAwait(false);

            return;
        }

        if (options.ReportFormat == ReportFormat.Markdown)
        {
            var markdown = MarkdownExecutionReportWriter.Write(report);

            if (options.ReportPath is { Length: > 0 })
            {
                await File.WriteAllTextAsync(options.ReportPath, markdown).ConfigureAwait(false);
            }
            else
            {
                await output.WriteLineAsync(markdown).ConfigureAwait(false);
            }

            return;
        }

        if (options.ReportPath is { Length: > 0 })
        {
            var reportWriter = new StreamWriter(options.ReportPath);

            try
            {
                await ConsoleExecutionReportWriter.WriteAsync(reportWriter, report).ConfigureAwait(false);
            }
            finally
            {
                await reportWriter.DisposeAsync().ConfigureAwait(false);
            }

            return;
        }

        await ConsoleExecutionReportWriter.WriteAsync(output, report).ConfigureAwait(false);
    }

    private static async Task ReportResultAsync(
        TextWriter output,
        int index,
        int total,
        Mutation mutation,
        SyntaxTree tree,
        MutantExecutionResult result
    )
    {
        var notExecuted =
            result.DuplicateOf is { } original ? $" (same program as '{original.DisplayName}', not executed again)"
            : result.Unreached ? result.UnreachedNote
            : result.Unchanged ? " (never changed a value)"
            : result.EquivalenceReason is { } reason ? $" (not executed: {reason})"
            : null;
        var block =
            $"[{index + 1}/{total}] {DescribeLocation(mutation, tree)} '{mutation.DisplayName}' -> {result.Verdict}{notExecuted}";

        if (result.Diagnostics is { Length: > 0 })
        {
            block +=
                Environment.NewLine + "    " + result.Diagnostics.Replace("\n", "\n    ", StringComparison.Ordinal);
        }

        await output.WriteLineAsync(block).ConfigureAwait(false);
    }

    private static async Task ReportScoreAsync(TextWriter output, MutationScore score)
    {
        await output.WriteLineAsync().ConfigureAwait(false);
        await output
            .WriteLineAsync(
                $"Killed: {score.Killed}, Survived: {score.Survived}, "
                    + $"Build failed: {score.BuildFailed}, Timed out: {score.TimedOut}"
            )
            .ConfigureAwait(false);
        await output
            .WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"Mutation score: {score.Score:P1}"))
            .ConfigureAwait(false);
    }

    private static Task ReportTimingsAsync(
        TextWriter output,
        TimeSpan baselineDuration,
        TimeSpan totalDuration,
        double mutantsPerSecond,
        PhaseTimings timings
    ) =>
        output.WriteLineAsync(
            string.Create(
                CultureInfo.InvariantCulture,
                $"""
                Baseline duration: {baselineDuration.TotalSeconds:F2} s
                Total duration: {totalDuration.TotalSeconds:F2} s
                Mutants per second: {mutantsPerSecond:F3}
                Emit, accumulated over all mutants: {timings.Emit.TotalSeconds:F2} s
                Workspace preparation, accumulated over all mutants: {timings.Workspace.TotalSeconds:F2} s
                Test host, accumulated over all mutants: {timings.TestHost.TotalSeconds:F2} s
                """
            )
        );

    private static (CSharpCompilation Compilation, ImmutableArray<SyntaxTree> SourceTrees) CreateCompilation(
        ExecutionCliOptions options
    )
    {
        var sourceTrees = options
            .SourceFilePaths.Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path))
            .ToImmutableArray<SyntaxTree>();

        // The test assembly's own *.deps.json pins the production assembly's identity, including its
        // assembly version, and rejects a same-named file whose version does not match - which a
        // recompile from source always would, since Roslyn defaults an unversioned compilation to
        // 0.0.0.0 while the original SDK build defaulted to 1.0.0.0. Recording the real version as an
        // assembly-level attribute of the recompiled mutant keeps its identity indistinguishable from
        // the assembly *.deps.json already expects.
        var originalAssemblyPath = Path.Combine(options.TestOutputDirectory, options.ProductionAssemblyFileName);
        var originalVersion = AssemblyName.GetAssemblyName(originalAssemblyPath).Version ?? new Version(0, 0, 0, 0);
        var versionTree = CSharpSyntaxTree.ParseText(
            $"""[assembly: System.Reflection.AssemblyVersion("{originalVersion}")]""",
            path: "AssemblyVersion.g.cs"
        );

        var trees = sourceTrees.Add(versionTree);
        var references = CollectReferences(
            RuntimeAssemblyReferences.Resolve(Path.Combine(options.TestOutputDirectory, options.TestAssemblyFileName)),
            options.TestOutputDirectory,
            options.ProductionAssemblyFileName
        );
        var assemblyName = Path.GetFileNameWithoutExtension(options.ProductionAssemblyFileName);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        return (compilation, sourceTrees);
    }

    private static ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> CreateMutations(
        CSharpCompilation compilation,
        IEnumerable<SyntaxTree> sourceTrees
    )
    {
        var mutations = ImmutableArray.CreateBuilder<(Mutation, SyntaxTree)>();

        foreach (var tree in sourceTrees)
        {
            var semanticModel = compilation.GetSemanticModel(tree);

            foreach (
                var mutation in MutantGenerator.CreateMutations(tree.GetRoot(), semanticModel, CancellationToken.None)
            )
            {
                mutations.Add((mutation, tree));
            }
        }

        return mutations.ToImmutable();
    }

    /// <summary>
    /// References every assembly already sitting in the test output directory except the production
    /// assembly itself, which is recompiled fresh from <see cref="ExecutionCliOptions.SourceFilePaths" />
    /// instead.
    /// </summary>
    internal static ImmutableArray<MetadataReference> CollectReferences(
        ImmutableArray<MetadataReference> framework,
        string testOutputDirectory,
        string productionAssemblyFileName
    )
    {
        // The shared framework assemblies first: a framework-dependent build output directory never
        // contains them itself, see RuntimeAssemblyReferences. Everything actually sitting in the test
        // output directory - NuGet package dependencies, the test assembly itself - comes after. A
        // same-named file there overrides the shared one only with a higher version, as the host does.
        var references = framework.ToDictionary(
            reference => Path.GetFileName(reference.Display!),
            StringComparer.OrdinalIgnoreCase
        );

        foreach (var dllPath in Directory.EnumerateFiles(testOutputDirectory, DllSearchPattern))
        {
            var fileName = Path.GetFileName(dllPath);

            if (
                fileName.Equals(productionAssemblyFileName, StringComparison.OrdinalIgnoreCase)
                || references.TryGetValue(fileName, out var shared) && !IsNewer(dllPath, shared.Display!)
            )
            {
                continue;
            }

            references[fileName] = MetadataReference.CreateFromFile(dllPath);
        }

        return [.. references.Values];
    }

    private static bool IsNewer(string path, string other) =>
        AssemblyName.GetAssemblyName(path).Version > AssemblyName.GetAssemblyName(other).Version;

    private static string DescribeLocation(Mutation mutation, SyntaxTree tree)
    {
        var lineSpan = mutation.Location.GetLineSpan();

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Path.GetFileName(tree.FilePath)}:{lineSpan.StartLinePosition.Line + 1}"
        );
    }
}
