namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Globalization;

/// <summary>
/// The arguments of the mutant runs: those of <c>--test-arg</c>, plus the one that makes the test framework stop
/// at the first failing test, because that failure already decides the verdict.
/// </summary>
/// <remarks>
/// The framework is recognised by its assembly in the test output, and the argument is only used when the test
/// host passes the unmutated suite with it: a host that does not know it would exit with a failure, and every
/// mutant would be reported as killed.
/// </remarks>
internal sealed class FailFast : IDisposable
{
    // NUnit3TestAdapter reads this instead of --settings, which would replace it.
    private const string RunSettingsVariableName = "TESTINGPLATFORM_VSTESTBRIDGE_RUNSETTINGS_FILE";
    private const string NUnitAdapter = "NUnit3.TestAdapter.dll";
    private const string SettingsOption = "--settings";

    private static readonly (string Assembly, string[] Arguments)[] Frameworks =
    [
        ("TUnit.Engine.dll", ["--fail-fast"]),
        // Testing Platform runner and native runner, each rejects the argument of the other.
        ("xunit.v3.core.dll", ["--stop-on-fail", "on"]),
        ("xunit.v3.core.dll", ["-stopOnFail"]),
        ("MSTest.TestFramework.dll", ["--maximum-failed-tests", "1"]),
        // The assembly of MSTest before version 4.
        ("Microsoft.VisualStudio.TestPlatform.TestFramework.dll", ["--maximum-failed-tests", "1"]),
    ];

    private static readonly string[] Options =
    [
        "--fail-fast",
        "-stopOnFail",
        "--stop-on-fail",
        "--maximum-failed-tests",
    ];

    private string? _runSettings;

    private FailFast() { }

    /// <summary>
    /// Gets the arguments of every mutant run.
    /// </summary>
    public ImmutableArray<string> Arguments { get; private set; }

    /// <summary>
    /// Gets the line telling whether mutant runs stop early, and why not.
    /// </summary>
    public string Message { get; private set; } = string.Empty;

    /// <summary>
    /// Finds the argument for the test project of <paramref name="options" /> and tries it on the unmutated
    /// assembly.
    /// </summary>
    /// <param name="assemblyBytes">The unmutated, recompiled production assembly, whose baseline has passed.</param>
    /// <param name="options">The parsed command-line options.</param>
    /// <param name="cancellationToken">A token observed while the test host runs.</param>
    /// <returns>The result. The caller owns it and must dispose it after the last mutant run.</returns>
    public static async Task<FailFast> DetectAsync(
        byte[] assemblyBytes,
        ExecutionCliOptions options,
        CancellationToken cancellationToken
    )
    {
        var failFast = new FailFast { Arguments = options.TestArguments };

        if (!options.StopAtFirstFailure)
        {
            return failFast;
        }

        try
        {
            await failFast.TryAsync(assemblyBytes, options, cancellationToken).ConfigureAwait(false);

            return failFast;
        }
        catch
        {
            failFast.Dispose();
            throw;
        }
    }

    // Takes over the first argument the test host passes with, and says what happened.
    private async Task TryAsync(byte[] assemblyBytes, ExecutionCliOptions options, CancellationToken cancellationToken)
    {
        if (
            options.TestArguments.FirstOrDefault(argument => Array.Exists(Options, o => IsOption(argument, o))) is
            { } present
        )
        {
            Message = $"frameshift adds no fail-fast argument: --test-arg already passes {present}.";

            return;
        }

        if (FindCandidates(options) is not { } candidates)
        {
            return;
        }

        foreach (var candidate in candidates)
        {
            ImmutableArray<string> arguments = [.. options.TestArguments, .. candidate];
            var runResult = await MutationExecutionEngine
                .RunTestHostAsync(
                    assemblyBytes,
                    options.TestOutputDirectory,
                    options.ProductionAssemblyFileName,
                    options.TestAssemblyFileName,
                    options.Timeout,
                    testArguments: arguments,
                    cancellationToken: cancellationToken
                )
                .ConfigureAwait(false);

            if (runResult.ExitCode == 0)
            {
                Arguments = arguments;
                Message = $"Mutant runs stop at the first failing test: {string.Join(' ', candidate)}";

                return;
            }
        }

        Message =
            "Mutant runs do not stop at the first failing test: "
            + (
                candidates.Count == 0
                    ? "no known test framework in the test output."
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"the test host does not pass with {string.Join(" or ", candidates.Select(c => string.Join(' ', c)))}."
                    )
            );

        return;
    }

    // The arguments worth trying, or null when the user's own run settings stand in the way, which Message says.
    private List<string[]>? FindCandidates(ExecutionCliOptions options)
    {
        var candidates = Frameworks
            .Where(framework => Contains(options, framework.Assembly))
            .Select(framework => framework.Arguments)
            .ToList();

        if (!Contains(options, NUnitAdapter))
        {
            return candidates;
        }

        if (options.TestArguments.FirstOrDefault(argument => IsOption(argument, SettingsOption)) is { } settings)
        {
            Message = $"frameshift adds no fail-fast argument: --test-arg already passes {settings}.";

            return null;
        }

        if (Environment.GetEnvironmentVariable(RunSettingsVariableName) is not null)
        {
            Message = $"frameshift adds no fail-fast argument: {RunSettingsVariableName} already names run settings.";

            return null;
        }

        candidates.Add([SettingsOption, WriteRunSettings()]);

        return candidates;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            if (_runSettings is not null)
            {
                File.Delete(_runSettings);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; the OS temp cleanup reclaims what is left.
        }
    }

    private static bool Contains(ExecutionCliOptions options, string fileName) =>
        File.Exists(Path.Combine(options.TestOutputDirectory, fileName));

    private static bool IsOption(string argument, string option) =>
        argument.Equals(option, StringComparison.OrdinalIgnoreCase)
        || argument.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase)
        || argument.StartsWith(option + ":", StringComparison.OrdinalIgnoreCase);

    private string WriteRunSettings()
    {
        _runSettings = Path.Combine(Path.GetTempPath(), $"frameshift-{Guid.NewGuid():N}.runsettings");
        File.WriteAllText(_runSettings, "<RunSettings><NUnit><StopOnError>true</StopOnError></NUnit></RunSettings>");

        return _runSettings;
    }
}
