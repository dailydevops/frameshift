namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>
/// Drives <see cref="MutationExecutionCli.RunAsync" /> end to end, but without spawning a real
/// <c>dotnet build</c>: the production and test host assemblies are emitted directly through Roslyn, the
/// same way every other fixture of this project is, which is enough to exercise every step
/// <see cref="MutationExecutionCli" /> itself performs - recompiling the source, generating mutations,
/// running each through the real test host subprocess, and reporting progress and the final score.
/// </summary>
public partial class MutationExecutionCliTests
{
    private const string GitHubStepSummaryConstraintKey = nameof(MutationExecutionCliTests) + ".GITHUB_STEP_SUMMARY";

    private const string ProductionSource = """
        namespace Fixture;

        public sealed class Calculator
        {
            public int Add(int left, int right) => left + right;

            public int AlwaysZero() => 0;
        }
        """;

    private const string TestHostSource = """
        var calculator = new Fixture.Calculator();

        return calculator.Add(2, 3) == 5 ? 0 : 1;
        """;

    private const string ProductionAssemblyFileName = "Production.dll";
    private const string TestHostAssemblyFileName = "TestHost.dll";
    private static readonly TimeSpan MutantTimeout = TimeSpan.FromSeconds(30);

    [Test]
    public async Task RunAsync_HandEmittedProductionAndTestHost_ReportsAScoreWithoutBuildFailures()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-unit-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);

            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            var parsed = ExecutionCliOptions.TryParse(
                [
                    "--test-output",
                    directory.FullName,
                    "--production-dll",
                    ProductionAssemblyFileName,
                    "--test-dll",
                    TestHostAssemblyFileName,
                    "--source",
                    sourcePath,
                    "--timeout-seconds",
                    ((int)MutantTimeout.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ],
                out var options,
                out var error
            );

            _ = await Assert.That(parsed).IsTrue();
            _ = await Assert.That(error).IsNull();

            using var output = new StringWriter();
            var score = (await MutationExecutionCli.RunAsync(options!, output).ConfigureAwait(false))!;

            using (Assert.Multiple())
            {
                _ = await Assert.That(score.BuildFailed).IsEqualTo(0);
                _ = await Assert.That(score.Killed + score.Survived).IsGreaterThan(0);
                _ = await Assert.That(output.ToString()).Contains("Mutation score:");
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_CancelledBeforeAnyMutant_ThrowsOperationCanceled()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-unit-cancel-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);

            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            var parsed = ExecutionCliOptions.TryParse(
                [
                    "--test-output",
                    directory.FullName,
                    "--production-dll",
                    ProductionAssemblyFileName,
                    "--test-dll",
                    TestHostAssemblyFileName,
                    "--source",
                    sourcePath,
                ],
                out var options,
                out var error
            );

            _ = await Assert.That(parsed).IsTrue();
            _ = await Assert.That(error).IsNull();

            using var output = new StringWriter();
            using var cancellationSource = new CancellationTokenSource();
            await cancellationSource.CancelAsync().ConfigureAwait(false);

            _ = await Assert
                .That(async () =>
                    await MutationExecutionCli
                        .RunAsync(options!, output, cancellationSource.Token)
                        .ConfigureAwait(false)
                )
                .Throws<OperationCanceledException>();
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_HtmlReportFormat_WritesHtmlFileToReportPath()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-report-html-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            var reportPath = Path.Combine(directory.FullName, "report.html");
            _ = await RunWithReportOptionsAsync(
                    directory.FullName,
                    sourcePath,
                    "--report-format",
                    "html",
                    "--report-path",
                    reportPath
                )
                .ConfigureAwait(false);

            var html = await File.ReadAllTextAsync(reportPath).ConfigureAwait(false);

            _ = await Assert.That(html).StartsWith("<!doctype html>");
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_MarkdownReportFormatWithPath_WritesMarkdownFileToReportPath()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-report-markdown-path-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            var reportPath = Path.Combine(directory.FullName, "report.md");
            _ = await RunWithReportOptionsAsync(
                    directory.FullName,
                    sourcePath,
                    "--report-format",
                    "markdown",
                    "--report-path",
                    reportPath
                )
                .ConfigureAwait(false);

            var markdown = await File.ReadAllTextAsync(reportPath).ConfigureAwait(false);

            _ = await Assert.That(markdown).Contains("Mutation execution report");
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_MarkdownReportFormatWithoutPath_WritesMarkdownToOutput()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-report-markdown-console-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            var (_, output) = await RunWithReportOptionsAsync(
                    directory.FullName,
                    sourcePath,
                    "--report-format",
                    "markdown"
                )
                .ConfigureAwait(false);

            _ = await Assert.That(output).Contains("Mutation execution report");
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_ConsoleReportFormatWithPath_WritesConsoleReportToFile()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-report-console-path-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            var reportPath = Path.Combine(directory.FullName, "report.txt");
            var (_, output) = await RunWithReportOptionsAsync(
                    directory.FullName,
                    sourcePath,
                    "--report-path",
                    reportPath
                )
                .ConfigureAwait(false);

            var console = await File.ReadAllTextAsync(reportPath).ConfigureAwait(false);

            using (Assert.Multiple())
            {
                _ = await Assert.That(console).Contains("Next steps:");
                _ = await Assert.That(output).DoesNotContain("Next steps:");
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    /// <summary>
    /// This test and <see cref="RunAsync_GitHubSummaryFormatWithEnvironmentVariable_AppendsMarkdownToSummaryFile" />
    /// both mutate the process-wide <c>GITHUB_STEP_SUMMARY</c> environment variable; without
    /// <see cref="NotInParallelAttribute" /> pinning them to the same constraint key, TUnit's default
    /// parallel execution can run them concurrently and have one test's save-and-restore race the
    /// other's, so either can observe a value neither test itself set.
    /// </summary>
    [Test]
    [NotInParallel(GitHubStepSummaryConstraintKey)]
    public async Task RunAsync_GitHubSummaryFormatWithoutEnvironmentVariable_ThrowsInvalidOperationException()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-report-github-summary-missing-");
        var previousSummaryPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");

        try
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", null);

            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            _ = await Assert
                .That(async () =>
                    await RunWithReportOptionsAsync(directory.FullName, sourcePath, "--report-format", "github-summary")
                        .ConfigureAwait(false)
                )
                .Throws<InvalidOperationException>();
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previousSummaryPath);
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    /// <summary>
    /// See the summary on
    /// <see cref="RunAsync_GitHubSummaryFormatWithoutEnvironmentVariable_ThrowsInvalidOperationException" />:
    /// this test shares the same <c>GITHUB_STEP_SUMMARY</c> constraint key for the same reason.
    /// </summary>
    [Test]
    [NotInParallel(GitHubStepSummaryConstraintKey)]
    public async Task RunAsync_GitHubSummaryFormatWithEnvironmentVariable_AppendsMarkdownToSummaryFile()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-report-github-summary-");
        var previousSummaryPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        var summaryPath = Path.Combine(directory.FullName, "step-summary.md");

        try
        {
            await File.WriteAllTextAsync(summaryPath, "# Existing summary\n").ConfigureAwait(false);
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", summaryPath);

            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            _ = await RunWithReportOptionsAsync(directory.FullName, sourcePath, "--report-format", "github-summary")
                .ConfigureAwait(false);

            var summary = await File.ReadAllTextAsync(summaryPath).ConfigureAwait(false);

            using (Assert.Multiple())
            {
                _ = await Assert.That(summary).StartsWith("# Existing summary");
                _ = await Assert.That(summary).Contains("Mutation execution report");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previousSummaryPath);
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_CompletedRun_PrintsTimingsToTheProgressOutputOnly()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-timings-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName).ConfigureAwait(false);

            var reportPath = Path.Combine(directory.FullName, "report.md");
            var (_, output) = await RunWithReportOptionsAsync(
                    directory.FullName,
                    sourcePath,
                    "--report-format",
                    "markdown",
                    "--report-path",
                    reportPath
                )
                .ConfigureAwait(false);

            var report = await File.ReadAllTextAsync(reportPath).ConfigureAwait(false);

            using (Assert.Multiple())
            {
                _ = await Assert.That(output).Contains("Baseline duration: ");
                _ = await Assert.That(output).Contains("Total duration: ");
                _ = await Assert.That(output).Contains("Mutants per second: ");
                _ = await Assert.That(output).Contains("Emit, accumulated over all mutants: ");
                _ = await Assert.That(output).Contains("Workspace preparation, accumulated over all mutants: ");
                _ = await Assert.That(output).Contains("Test host, accumulated over all mutants: ");
                _ = await Assert.That(report).DoesNotContain("duration");
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_CancelledWhileTestHostsRun_ThrowsAndLeavesNoneRunning()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-cancel-running-");
        var processIds = directory.CreateSubdirectory("pids");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);

            await PrepareTestOutputAsync(directory.FullName, HangingHost(processIds.FullName)).ConfigureAwait(false);

            using var cancellationSource = new CancellationTokenSource();
            using var output = new StringWriter();
            var options = ParseOptions(directory.FullName, sourcePath);

#pragma warning disable CA2025 // The run is awaited below, before anything it uses is disposed
            var run = MutationExecutionCli.RunAsync(options, output, cancellationSource.Token);
#pragma warning restore CA2025

            while (processIds.GetFiles().Length == 0 && !run.IsCompleted)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }

            await cancellationSource.CancelAsync().ConfigureAwait(false);

            var cancelled = false;

            try
            {
                _ = await run.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            using (Assert.Multiple())
            {
                _ = await Assert.That(cancelled).IsTrue();
                _ = await Assert.That(RunningProcessIds(processIds)).IsEmpty();
            }
        }
        finally
        {
            foreach (var id in RunningProcessIds(processIds))
            {
                using var leftover = System.Diagnostics.Process.GetProcessById(id);
                leftover.Kill(entireProcessTree: true);
            }

            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    /// <summary>
    /// A test host that is green for the baseline and hangs for every mutant that changes the sum, after
    /// recording its process id.
    /// </summary>
    private static string HangingHost(string processIdDirectory) => $$"""
        if (new Fixture.Calculator().Add(2, 3) == 5) return 0;
        System.IO.File.WriteAllText(System.IO.Path.Combine(@"{{processIdDirectory}}", System.Environment.ProcessId.ToString()), "");
        System.Threading.Thread.Sleep(-1);
        return 1;
        """;

    private static ExecutionCliOptions ParseOptions(string testOutputDirectory, string sourcePath) =>
        ExecutionCliOptions.TryParse(
            [
                "--test-output",
                testOutputDirectory,
                "--production-dll",
                ProductionAssemblyFileName,
                "--test-dll",
                TestHostAssemblyFileName,
                "--source",
                sourcePath,
            ],
            out var options,
            out var error
        )
            ? options
            : throw new InvalidOperationException($"Fixture options failed to parse: {error}");

    private static List<int> RunningProcessIds(DirectoryInfo processIds) =>
        [.. processIds.GetFiles().Select(file => int.Parse(file.Name, CultureInfo.InvariantCulture)).Where(IsRunning)];

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);

            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Test]
    public async Task RunAsync_OneAndFourWorkers_ReportTheSameVerdictsInTheSameOrderAsWholeBlocks()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-workers-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);

            // Two output lines per mutant, so that an interleaved progress block would show.
            const string noisyHost = """
                System.Console.WriteLine("first");
                System.Console.WriteLine("second");
                return new Fixture.Calculator().Add(2, 3) == 5 ? 0 : 1;
                """;
            await PrepareTestOutputAsync(directory.FullName, noisyHost).ConfigureAwait(false);

            var reports = new List<string>();
            var blocks = new List<string[]>();

            foreach (var workers in new[] { "1", "4" })
            {
                var reportPath = Path.Combine(directory.FullName, $"report-{workers}.md");
                var (_, output) = await RunWithReportOptionsAsync(
                        directory.FullName,
                        sourcePath,
                        "--workers",
                        workers,
                        "--report-format",
                        "markdown",
                        "--report-path",
                        reportPath
                    )
                    .ConfigureAwait(false);

                reports.Add(await File.ReadAllTextAsync(reportPath).ConfigureAwait(false));
                blocks.Add([
                    .. System
                        .Text.RegularExpressions.Regex.Matches(
                            output.ReplaceLineEndings("\n"),
                            @"^\[\d+/\d+\].*(\n    .*)*",
                            System.Text.RegularExpressions.RegexOptions.Multiline
                                | System.Text.RegularExpressions.RegexOptions.ExplicitCapture,
                            TimeSpan.FromSeconds(1)
                        )
                        .Select(match => match.Value.TrimEnd())
                        .Order(StringComparer.Ordinal),
                ]);
            }

            using (Assert.Multiple())
            {
                _ = await Assert.That(reports[1]).IsEqualTo(reports[0]);
                _ = await Assert.That(blocks[0]).IsNotEmpty();
                _ = await Assert.That(string.Join('\n', blocks[1])).IsEqualTo(string.Join('\n', blocks[0]));
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_TestArguments_ReachTheBaselineAndEveryMutantUnchanged()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-test-args-");
        var invocations = directory.CreateSubdirectory("invocations");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);

            var recordingHost = $$"""
                System.IO.File.WriteAllLines(System.IO.Path.Combine(@"{{invocations.FullName}}", System.Guid.NewGuid().ToString()), args);
                return 0;
                """;
            await PrepareTestOutputAsync(directory.FullName, recordingHost).ConfigureAwait(false);

            string[] expected = ["--filter", "a value with \"quotes\" and spaces", "--source", ""];
            var (score, _) = await RunWithReportOptionsAsync(
                    directory.FullName,
                    sourcePath,
                    [.. expected.SelectMany(value => new[] { "--test-arg", value })]
                )
                .ConfigureAwait(false);

            var recorded = invocations.GetFiles().Select(file => File.ReadAllLines(file.FullName)).ToList();

            using (Assert.Multiple())
            {
                // Every mutant survives; the two other runs are the baseline and the one without an active mutant.
                _ = await Assert.That(recorded.Count).IsEqualTo(score.Survived + 2);

                foreach (var arguments in recorded)
                {
                    _ = await Assert.That(string.Join('|', arguments)).IsEqualTo(string.Join('|', expected));
                }
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_EndlessLoopMutantOnAFastSuite_EndsWellBeforeTheConfiguredTimeout()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-derived-timeout-");
        var processIds = directory.CreateSubdirectory("pids");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, ProductionSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(directory.FullName, HangingHost(processIds.FullName)).ConfigureAwait(false);

            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var (score, output) = await RunWithReportOptionsAsync(
                    directory.FullName,
                    sourcePath,
                    "--timeout-seconds",
                    "600"
                )
                .ConfigureAwait(false);

            using (Assert.Multiple())
            {
                _ = await Assert.That(score.TimedOut).IsGreaterThan(0);
                _ = await Assert
                    .That(System.Diagnostics.Stopwatch.GetElapsedTime(start))
                    .IsLessThan(TimeSpan.FromSeconds(300));
                _ = await Assert.That(output).Contains("Timeout per mutant: ");
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    [Arguments(60, 1, 15)]
    [Arguments(60, 10, 60)]
    [Arguments(600, 10, 60)]
    [Arguments(5, 1, 5)]
    public async Task DeriveMutantTimeout_IsTenSecondsPlusFiveBaselines_CappedByTheConfiguredTimeout(
        int configuredSeconds,
        int baselineSeconds,
        int expectedSeconds
    )
    {
        var timeout = MutationExecutionCli.DeriveMutantTimeout(
            TimeSpan.FromSeconds(configuredSeconds),
            TimeSpan.FromSeconds(baselineSeconds)
        );

        _ = await Assert.That(timeout).IsEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    }

    private static async Task<(MutationScore Score, string Output)> RunWithReportOptionsAsync(
        string testOutputDirectory,
        string sourcePath,
        params string[] extraArgs
    )
    {
        var parsed = ExecutionCliOptions.TryParse(
            [
                "--test-output",
                testOutputDirectory,
                "--production-dll",
                ProductionAssemblyFileName,
                "--test-dll",
                TestHostAssemblyFileName,
                "--source",
                sourcePath,
                "--timeout-seconds",
                ((int)MutantTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture),
                .. extraArgs,
            ],
            out var options,
            out var error
        );

        if (!parsed)
        {
            throw new InvalidOperationException($"Fixture options failed to parse: {error}");
        }

        using var output = new StringWriter();
        var score = await MutationExecutionCli.RunAsync(options!, output).ConfigureAwait(false);

        return (score!, output.ToString());
    }

    private static async Task PrepareTestOutputAsync(
        string testOutputDirectory,
        string testHostSource = TestHostSource,
        string productionSource = ProductionSource
    )
    {
        var productionTree = CSharpSyntaxTree.ParseText(productionSource, path: "Production.cs");
        var productionCompilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(ProductionAssemblyFileName),
            [productionTree],
            RuntimeReferences.Default,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var productionBytes = Emit(productionCompilation);

        await File.WriteAllBytesAsync(Path.Combine(testOutputDirectory, ProductionAssemblyFileName), productionBytes)
            .ConfigureAwait(false);

        var testHostTree = CSharpSyntaxTree.ParseText(testHostSource, path: "Program.cs");
        var testHostReferences = RuntimeReferences.Default.Add(MetadataReference.CreateFromImage(productionBytes));
        var testHostCompilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(TestHostAssemblyFileName),
            [testHostTree],
            testHostReferences,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication)
        );
        var testHostBytes = Emit(testHostCompilation);

        await File.WriteAllBytesAsync(Path.Combine(testOutputDirectory, TestHostAssemblyFileName), testHostBytes)
            .ConfigureAwait(false);

        var ownRuntimeConfigPath = Path.ChangeExtension(
            typeof(MutationExecutionCliTests).Assembly.Location,
            ".runtimeconfig.json"
        );
        var testHostRuntimeConfigPath = Path.Combine(
            testOutputDirectory,
            Path.ChangeExtension(TestHostAssemblyFileName, ".runtimeconfig.json")
        );
        File.Copy(ownRuntimeConfigPath, testHostRuntimeConfigPath, overwrite: true);
    }

    private static byte[] Emit(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var emitResult = compilation.Emit(stream);

        return emitResult.Success
            ? stream.ToArray()
            : throw new InvalidOperationException(
                "Fixture failed to compile: " + string.Join("; ", emitResult.Diagnostics)
            );
    }
}
