namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

/// <summary>
/// The run of the test host against the unmutated assembly. A host can exit with <c>0</c> without having run a
/// test, so the runners this class knows are asked for a proof on this run.
/// </summary>
/// <remarks>
/// A runner is recognised by its assembly in the test output and by accepting the argument asking for the proof.
/// When the host does not pass with it, the next one is tried, and at last the host runs without any, as an unknown
/// host does.
/// </remarks>
internal static class BaselineRun
{
    private const string PlatformAssembly = "Microsoft.Testing.Platform.dll";
    private const string XunitAssembly = "xunit.v3.core.dll";
    private const string MinimumOption = "--minimum-expected-tests";
    private const string XmlOption = "-xml";

    // Microsoft.Testing.Platform: fewer tests ran than expected.
    private const int MinimumNotReachedExitCode = 9;

    /// <summary>
    /// Runs the test host of <paramref name="options" /> with <paramref name="assemblyBytes" />.
    /// </summary>
    /// <returns>
    /// The run, whether it proves that no test ran, and the time spent on runs a host did not pass, which is no
    /// part of the baseline duration.
    /// </returns>
    public static async Task<(TestHostRunResult Result, bool NoTestRan, TimeSpan Discarded)> RunAsync(
        byte[] assemblyBytes,
        ExecutionCliOptions options,
        CancellationToken cancellationToken
    )
    {
        var discarded = TimeSpan.Zero;
        var arguments = options.TestArguments;

        if (Contains(options, PlatformAssembly) && !arguments.Any(IsMinimumOption))
        {
            var start = Stopwatch.GetTimestamp();
            var result = await RunHostAsync([.. arguments, MinimumOption, "1"]).ConfigureAwait(false);

            if (result.TimedOut || result.ExitCode is 0 or MinimumNotReachedExitCode)
            {
                return (result, result.ExitCode == MinimumNotReachedExitCode, discarded);
            }

            discarded += Stopwatch.GetElapsedTime(start);
        }

        if (Contains(options, XunitAssembly))
        {
            var start = Stopwatch.GetTimestamp();
            var (result, noTestRan) = await RunWithReportAsync(arguments, RunHostAsync).ConfigureAwait(false);

            if (result.TimedOut || result.ExitCode == 0)
            {
                return (result, noTestRan, discarded);
            }

            discarded += Stopwatch.GetElapsedTime(start);
        }

        return (await RunHostAsync(arguments).ConfigureAwait(false), false, discarded);

        Task<TestHostRunResult> RunHostAsync(ImmutableArray<string> testArguments) =>
            MutationExecutionEngine.RunTestHostAsync(
                assemblyBytes,
                options.TestOutputDirectory,
                options.ProductionAssemblyFileName,
                options.TestAssemblyFileName,
                options.Timeout,
                testArguments: testArguments,
                cancellationToken: cancellationToken
            );
    }

    // The native runner of xUnit writes the number of tests it ran into the report -xml names.
    private static async Task<(TestHostRunResult Result, bool NoTestRan)> RunWithReportAsync(
        ImmutableArray<string> arguments,
        Func<ImmutableArray<string>, Task<TestHostRunResult>> runHostAsync
    )
    {
        var report = Path.Combine(Path.GetTempPath(), $"frameshift-{Guid.NewGuid():N}.xml");

        try
        {
            // The runner accepts -xml only once, so the report of the user is taken over and copied back.
            var userReport = FindXmlValue(arguments);
            var result = await runHostAsync(
                    userReport < 0 ? [.. arguments, XmlOption, report] : arguments.SetItem(userReport, report)
                )
                .ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                return (result, false);
            }

            if (userReport >= 0 && Path.IsPathRooted(arguments[userReport]) && File.Exists(report))
            {
                File.Copy(report, arguments[userReport], overwrite: true);
            }

            return (result, RanNoTest(report));
        }
        finally
        {
            File.Delete(report);
        }
    }

    // False without a readable report: a host that ignores -xml is an unknown one.
    private static bool RanNoTest(string report)
    {
        if (!File.Exists(report))
        {
            return false;
        }

        try
        {
            var assemblies = XDocument.Load(report).Descendants("assembly").ToList();

            return assemblies.Count > 0
                && assemblies.Sum(assembly =>
                    Count(assembly, "total") - Count(assembly, "skipped") - Count(assembly, "not-run")
                ) <= 0;
        }
        catch (XmlException)
        {
            return false;
        }

        static int Count(XElement assembly, string name) =>
            int.TryParse((string?)assembly.Attribute(name), CultureInfo.InvariantCulture, out var count) ? count : 0;
    }

    private static int FindXmlValue(ImmutableArray<string> arguments)
    {
        for (var index = 0; index < arguments.Length - 1; index++)
        {
            if (arguments[index].Equals(XmlOption, StringComparison.OrdinalIgnoreCase))
            {
                return index + 1;
            }
        }

        return -1;
    }

    private static bool IsMinimumOption(string argument) =>
        argument.Equals(MinimumOption, StringComparison.OrdinalIgnoreCase)
        || argument.StartsWith(MinimumOption + "=", StringComparison.OrdinalIgnoreCase)
        || argument.StartsWith(MinimumOption + ":", StringComparison.OrdinalIgnoreCase);

    private static bool Contains(ExecutionCliOptions options, string fileName) =>
        File.Exists(Path.Combine(options.TestOutputDirectory, fileName));
}
