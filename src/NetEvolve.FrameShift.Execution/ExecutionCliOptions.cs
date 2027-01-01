namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;

/// <summary>
/// The parsed command-line invocation of the execution CLI: which already-built test project to run
/// mutants against, which file inside it is the production assembly, which source files to recompile and
/// which of them to mutate.
/// </summary>
internal sealed class ExecutionCliOptions
{
    private const string TestOutputFlag = "--test-output";
    private const string ProductionAssemblyFlag = "--production-dll";
    private const string TestAssemblyFlag = "--test-dll";
    private const string SourceFlag = "--source";
    private const string MutateFlag = "--mutate";
    private const string TestArgumentFlag = "--test-arg";
    private const string TimeoutFlag = "--timeout-seconds";
    private const string WorkersFlag = "--workers";
    private const string MaxHostMemoryFlag = "--max-host-memory-mb";
    private const string ReportFormatFlag = "--report-format";
    private const string ReportPathFlag = "--report-path";

    private const int DefaultTimeoutSeconds = 60;
    private const string ConsoleReportFormatValue = "console";
    private const string HtmlReportFormatValue = "html";
    private const string MarkdownReportFormatValue = "markdown";
    private const string GitHubSummaryReportFormatValue = "github-summary";

    private ExecutionCliOptions(
        string testOutputDirectory,
        string productionAssemblyFileName,
        string testAssemblyFileName,
        ImmutableArray<string> sourceFilePaths,
        ImmutableArray<string> mutatedFilePaths,
        TimeSpan timeout,
        int workers,
        ImmutableArray<string> testArguments,
        ReportFormat reportFormat,
        string? reportPath
    )
    {
        TestOutputDirectory = testOutputDirectory;
        ProductionAssemblyFileName = productionAssemblyFileName;
        TestAssemblyFileName = testAssemblyFileName;
        SourceFilePaths = sourceFilePaths;
        MutatedFilePaths = mutatedFilePaths;
        Timeout = timeout;
        Workers = workers;
        TestArguments = testArguments;
        ReportFormat = reportFormat;
        ReportPath = reportPath;
    }

    /// <summary>
    /// Gets the build output directory of the test project, containing the already-compiled test
    /// assembly and every assembly it depends on, including the unmutated production assembly.
    /// </summary>
    public string TestOutputDirectory { get; }

    /// <summary>
    /// Gets the file name (not a path) of the production assembly inside
    /// <see cref="TestOutputDirectory" />.
    /// </summary>
    public string ProductionAssemblyFileName { get; }

    /// <summary>
    /// Gets the file name (not a path) of the test assembly inside <see cref="TestOutputDirectory" />.
    /// </summary>
    public string TestAssemblyFileName { get; }

    /// <summary>
    /// Gets the production source files to recompile.
    /// </summary>
    public ImmutableArray<string> SourceFilePaths { get; }

    /// <summary>
    /// Gets the files of <see cref="SourceFilePaths" /> to generate mutations from, spelled as there: those
    /// named by <c>--mutate</c>, or all of them without that flag.
    /// </summary>
    public ImmutableArray<string> MutatedFilePaths { get; }

    /// <summary>
    /// Gets the time to wait for the test host of a single mutant before it is killed.
    /// </summary>
    public TimeSpan Timeout { get; }

    /// <summary>
    /// Gets the number of mutants executed at the same time. <c>1</c> executes them one after another.
    /// </summary>
    public int Workers { get; }

    /// <summary>
    /// Gets the managed heap limit of every test host in MiB as given by <c>--max-host-memory-mb</c>,
    /// <c>0</c> for none, or <see langword="null" /> to derive it, see <see cref="HostMemoryLimit" />.
    /// </summary>
    public int? MaxHostMemoryMegabytes { get; private init; }

    /// <summary>
    /// Gets the arguments passed to every test host, unchanged and in the order given.
    /// </summary>
    public ImmutableArray<string> TestArguments { get; }

    /// <summary>
    /// Gets or sets a value indicating whether mutant runs stop at the first failing test, see
    /// <see cref="Execution.FailFast" />. There is no flag for it: tests switch it off to compare the verdicts.
    /// </summary>
    public bool StopAtFirstFailure { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a switched mutant runs only the tests that reach it, see
    /// <see cref="TestSelection" />. There is no flag for it: tests switch it off to observe full suite runs.
    /// </summary>
    public bool SelectTests { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the tests are not recorded when that costs more than it can save,
    /// see <see cref="TestSelection.IsRecordingWorthwhile" />. There is no flag for it: tests switch it off to
    /// select tests on fixtures too small for recording to pay.
    /// </summary>
    public bool SkipUnprofitableRecording { get; set; } = true;

    /// <summary>
    /// Gets the format the end-of-run report is written in. Defaults to <see cref="ReportFormat.Console" />.
    /// </summary>
    public ReportFormat ReportFormat { get; }

    /// <summary>
    /// Gets the file the end-of-run report is written to, or <see langword="null" /> to write a console
    /// or Markdown report to the same <see cref="TextWriter" /> the run's progress is written to. Required
    /// when <see cref="ReportFormat" /> is <see cref="ReportFormat.Html" />. Ignored when
    /// <see cref="ReportFormat" /> is <see cref="ReportFormat.GitHubSummary" />, which always appends to
    /// the file named by the <c>GITHUB_STEP_SUMMARY</c> environment variable instead.
    /// </summary>
    public string? ReportPath { get; }

    /// <summary>
    /// The usage text printed on a parse failure or an explicit <c>--help</c>.
    /// </summary>
    public static string Usage => $"""
        Usage: frameshift {TestOutputFlag} <dir> {ProductionAssemblyFlag} <file.dll> {TestAssemblyFlag} <file.dll> {SourceFlag} <file.cs> [{SourceFlag} <file.cs> ...] [{MutateFlag} <file.cs> ...] [{TimeoutFlag} <seconds>] [{WorkersFlag} <n>] [{MaxHostMemoryFlag} <n>] [{TestArgumentFlag} <arg> ...] [{ReportFormatFlag} <console|html|markdown|github-summary>] [{ReportPathFlag} <file>]

          {TestOutputFlag}         The build output directory of the test project (contains the test
                                   assembly, the production assembly and every dependency of both).
          {ProductionAssemblyFlag}       The file name of the production assembly inside that directory,
                                   e.g. MyApp.dll. Recompiled fresh from --source; the copy already in
                                   the output directory is never read.
          {TestAssemblyFlag}             The file name of the test assembly inside that directory.
                                   xUnit v2 and other projects without a runner of their own are rejected.
          {SourceFlag}              A production source file to compile and generate mutations from.
                                   Repeatable; pass every source file of the production assembly.
          {MutateFlag}              A {SourceFlag} file to generate mutations from. Repeatable. The other
                                   {SourceFlag} files are then only compiled. Without it every {SourceFlag}
                                   file is mutated.
          {TimeoutFlag}    The longest one test host run may take before it is killed. The unmutated
                                   baseline gets all of it and aborts the run beyond it. A mutant gets
                                   10 seconds plus 5 times the baseline duration, never more than this,
                                   and is then reported as timed out. Defaults to {DefaultTimeoutSeconds}.
          {WorkersFlag}            How many mutants are executed at the same time. Defaults to half the
                                   processors, at least 1. Use 1 if the tests share ports, databases or
                                   files with fixed paths.
          {MaxHostMemoryFlag} The managed heap limit of every test host in MiB, the baseline included.
                                   Defaults to 75 % of the total memory divided by {WorkersFlag}, at least
                                   2048. 0 sets no limit. A DOTNET_GCHeapHardLimit or
                                   DOTNET_GCHeapHardLimitPercent already set is left as it is.
          {TestArgumentFlag}           An argument passed unchanged to every test host. Repeatable. Mutant runs
                                   stop at the first failing test without one. A run whose unmutated
                                   baseline runs no test ends without a score.
          {ReportFormatFlag}      The format of the end-of-run report: '{ConsoleReportFormatValue}', '{HtmlReportFormatValue}',
                                   '{MarkdownReportFormatValue}' or '{GitHubSummaryReportFormatValue}'. Defaults to '{ConsoleReportFormatValue}'.
          {ReportPathFlag}        The file the end-of-run report is written to. Required for
                                   '{HtmlReportFormatValue}'; optional for '{ConsoleReportFormatValue}' and '{MarkdownReportFormatValue}', which write
                                   to the console when omitted; ignored for '{GitHubSummaryReportFormatValue}', which always
                                   appends to the file named by the GITHUB_STEP_SUMMARY environment variable.
        """;

    /// <summary>
    /// Parses the command-line arguments of a mutation run.
    /// </summary>
    /// <param name="args">The raw command-line arguments.</param>
    /// <param name="options">The parsed options, or <see langword="null" /> on failure.</param>
    /// <param name="error">The description of the problem, or <see langword="null" /> on success.</param>
    /// <returns><see langword="true" /> if <paramref name="args" /> parsed successfully.</returns>
    public static bool TryParse(
        string[] args,
        [NotNullWhen(true)] out ExecutionCliOptions? options,
        [NotNullWhen(false)] out string? error
    )
    {
        ArgumentNullException.ThrowIfNull(args);

        options = null;

        if (!TryParseFlags(args, out var raw, out error))
        {
            return false;
        }

        if (!TryValidate(raw, out error))
        {
            return false;
        }

        options = new ExecutionCliOptions(
            raw.TestOutputDirectory!,
            raw.ProductionAssemblyFileName!,
            raw.TestAssemblyFileName!,
            raw.SourceFilePaths.ToImmutable(),
            SelectMutatedFilePaths(raw),
            TimeSpan.FromSeconds(raw.TimeoutSeconds),
            raw.Workers,
            raw.TestArguments.ToImmutable(),
            raw.ReportFormat,
            raw.ReportPath
        )
        {
            MaxHostMemoryMegabytes = raw.MaxHostMemoryMegabytes,
        };

        return true;
    }

    private static bool TryParseFlags(string[] args, out RawOptions raw, [NotNullWhen(false)] out string? error)
    {
        raw = new RawOptions
        {
            SourceFilePaths = ImmutableArray.CreateBuilder<string>(),
            MutateFilePaths = ImmutableArray.CreateBuilder<string>(),
            TestArguments = ImmutableArray.CreateBuilder<string>(),
            TimeoutSeconds = DefaultTimeoutSeconds,
            Workers = Math.Max(1, Environment.ProcessorCount / 2),
            ReportFormat = ReportFormat.Console,
        };

        var index = 0;

        while (index < args.Length)
        {
            var flag = args[index];

            if (!TryReadValue(args, ref index, out var value))
            {
                error = $"The flag '{flag}' requires a value.";

                return false;
            }

            if (!TryApplyFlag(raw, flag, value, out error))
            {
                return false;
            }
        }

        error = null;

        return true;
    }

    private static bool TryApplyFlag(RawOptions raw, string flag, string value, [NotNullWhen(false)] out string? error)
    {
        switch (flag)
        {
            case TestOutputFlag:
                raw.TestOutputDirectory = value;
                break;
            case ProductionAssemblyFlag:
                raw.ProductionAssemblyFileName = value;
                break;
            case TestAssemblyFlag:
                raw.TestAssemblyFileName = value;
                break;
            case SourceFlag:
                raw.SourceFilePaths.Add(value);
                break;
            case MutateFlag:
                raw.MutateFilePaths.Add(value);
                break;
            case TestArgumentFlag:
                raw.TestArguments.Add(value);
                break;
            case TimeoutFlag:
                if (!TryParseTimeoutSeconds(value, out var timeoutSeconds, out error))
                {
                    return false;
                }

                raw.TimeoutSeconds = timeoutSeconds;
                break;
            case WorkersFlag:
                if (!TryParseWorkers(value, out var workers, out error))
                {
                    return false;
                }

                raw.Workers = workers;
                break;
            case MaxHostMemoryFlag:
                if (!TryParseMaxHostMemory(value, out var megabytes, out error))
                {
                    return false;
                }

                raw.MaxHostMemoryMegabytes = megabytes;
                break;
            case ReportFormatFlag:
                if (!TryParseReportFormat(value, out var reportFormat, out error))
                {
                    return false;
                }

                raw.ReportFormat = reportFormat;
                break;
            case ReportPathFlag:
                raw.ReportPath = value;
                break;
            default:
                error = $"Unrecognised argument '{flag}'.";

                return false;
        }

        error = null;

        return true;
    }

    private static bool TryParseTimeoutSeconds(
        string value,
        out int timeoutSeconds,
        [NotNullWhen(false)] out string? error
    )
    {
        if (
            !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out timeoutSeconds)
            || timeoutSeconds <= 0
        )
        {
            error = $"'{value}' is not a positive number of seconds.";

            return false;
        }

        error = null;

        return true;
    }

    private static bool TryParseWorkers(string value, out int workers, [NotNullWhen(false)] out string? error)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out workers) || workers <= 0)
        {
            error = $"'{value}' is not a positive number of workers.";

            return false;
        }

        error = null;

        return true;
    }

    private static bool TryParseReportFormat(
        string value,
        out ReportFormat reportFormat,
        [NotNullWhen(false)] out string? error
    )
    {
        if (string.Equals(value, ConsoleReportFormatValue, StringComparison.OrdinalIgnoreCase))
        {
            reportFormat = ReportFormat.Console;
        }
        else if (string.Equals(value, HtmlReportFormatValue, StringComparison.OrdinalIgnoreCase))
        {
            reportFormat = ReportFormat.Html;
        }
        else if (string.Equals(value, MarkdownReportFormatValue, StringComparison.OrdinalIgnoreCase))
        {
            reportFormat = ReportFormat.Markdown;
        }
        else if (string.Equals(value, GitHubSummaryReportFormatValue, StringComparison.OrdinalIgnoreCase))
        {
            reportFormat = ReportFormat.GitHubSummary;
        }
        else
        {
            reportFormat = default;
            error =
                $"'{value}' is not a valid report format. Expected '{ConsoleReportFormatValue}', "
                + $"'{HtmlReportFormatValue}', '{MarkdownReportFormatValue}' or '{GitHubSummaryReportFormatValue}'.";

            return false;
        }

        error = null;

        return true;
    }

    private static bool TryValidate(RawOptions raw, [NotNullWhen(false)] out string? error)
    {
        if (string.IsNullOrEmpty(raw.TestOutputDirectory))
        {
            error = $"Missing required argument '{TestOutputFlag}'.";

            return false;
        }

        if (string.IsNullOrEmpty(raw.ProductionAssemblyFileName))
        {
            error = $"Missing required argument '{ProductionAssemblyFlag}'.";

            return false;
        }

        if (string.IsNullOrEmpty(raw.TestAssemblyFileName))
        {
            error = $"Missing required argument '{TestAssemblyFlag}'.";

            return false;
        }

        if (raw.SourceFilePaths.Count == 0)
        {
            error = $"At least one '{SourceFlag}' is required.";

            return false;
        }

        if (!Directory.Exists(raw.TestOutputDirectory))
        {
            error = $"The test output directory '{raw.TestOutputDirectory}' does not exist.";

            return false;
        }

        var missingSourceFilePath = raw.SourceFilePaths.FirstOrDefault(path => !File.Exists(path));

        if (missingSourceFilePath is not null)
        {
            error = $"The source file '{missingSourceFilePath}' does not exist.";

            return false;
        }

        if (!TryValidateMutatedFiles(raw, out error))
        {
            return false;
        }

        if (raw.ReportFormat == ReportFormat.Html && string.IsNullOrEmpty(raw.ReportPath))
        {
            error = $"'{ReportPathFlag}' is required when '{ReportFormatFlag}' is '{HtmlReportFormatValue}'.";

            return false;
        }

        error = null;

        return true;
    }

    private static bool TryValidateMutatedFiles(RawOptions raw, [NotNullWhen(false)] out string? error)
    {
        var sourceFilePaths = raw.SourceFilePaths.Select(Path.GetFullPath).ToHashSet(PathComparer);
        var strayFilePath = raw.MutateFilePaths.FirstOrDefault(path =>
            path.Length == 0 || !sourceFilePaths.Contains(Path.GetFullPath(path))
        );

        error = strayFilePath is null
            ? null
            : $"The file '{strayFilePath}' given to '{MutateFlag}' is not one of the '{SourceFlag}' files.";

        return error is null;
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static ImmutableArray<string> SelectMutatedFilePaths(RawOptions raw)
    {
        if (raw.MutateFilePaths.Count == 0)
        {
            return raw.SourceFilePaths.ToImmutable();
        }

        var mutated = raw.MutateFilePaths.Select(Path.GetFullPath).ToHashSet(PathComparer);

        return [.. raw.SourceFilePaths.Where(path => mutated.Contains(Path.GetFullPath(path)))];
    }

    private static bool TryParseMaxHostMemory(string value, out int megabytes, [NotNullWhen(false)] out string? error)
    {
        // NumberStyles.None: digits only, so a negative number is rejected as well.
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out megabytes))
        {
            error = $"'{value}' is not a number of MiB, 0 or more.";

            return false;
        }

        error = null;

        return true;
    }

    /// <summary>
    /// The unvalidated values collected while scanning the command line, before they are checked and
    /// turned into an <see cref="ExecutionCliOptions" />.
    /// </summary>
    private sealed class RawOptions
    {
        public string? TestOutputDirectory { get; set; }

        public string? ProductionAssemblyFileName { get; set; }

        public string? TestAssemblyFileName { get; set; }

        public required ImmutableArray<string>.Builder SourceFilePaths { get; init; }

        public required ImmutableArray<string>.Builder MutateFilePaths { get; init; }

        public required ImmutableArray<string>.Builder TestArguments { get; init; }

        public int TimeoutSeconds { get; set; }

        public int Workers { get; set; }

        public int? MaxHostMemoryMegabytes { get; set; }

        public ReportFormat ReportFormat { get; set; }

        public string? ReportPath { get; set; }
    }

    private static bool TryReadValue(string[] args, ref int index, out string value)
    {
        if (index + 1 >= args.Length)
        {
            value = string.Empty;
            index++;

            return false;
        }

        value = args[index + 1];
        index += 2;

        return true;
    }
}
