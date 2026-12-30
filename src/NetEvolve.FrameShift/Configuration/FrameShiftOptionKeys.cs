namespace NetEvolve.FrameShift.Configuration;

/// <summary>
/// The <see cref="Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions" /> keys under which the
/// MSBuild configuration of FrameShift becomes visible to the analyzers.
/// </summary>
/// <remarks>
/// Every key is the MSBuild property name prefixed with <c>build_property.</c>, which is the form the
/// compiler generates for each <c>CompilerVisibleProperty</c>. The matching properties are declared in
/// the <c>NetEvolve.FrameShift.props</c> build asset shipped inside the package; both sides must be kept
/// in sync, therefore the names exist exactly once, here.
/// </remarks>
internal static class FrameShiftOptionKeys
{
    /// <summary>
    /// The prefix the compiler adds to every MSBuild property it exposes to analyzers.
    /// </summary>
    public const string BuildPropertyPrefix = "build_property.";

    /// <summary>
    /// MSBuild property <c>FrameShiftEnabled</c>: a <see cref="bool" /> switching the whole analysis on
    /// or off. Defaults to <see langword="true" />.
    /// </summary>
    public const string Enabled = BuildPropertyPrefix + "FrameShiftEnabled";

    /// <summary>
    /// MSBuild property <c>FrameShiftVerifyMutantCompilation</c>: a <see cref="bool" /> deciding whether
    /// every generated mutant is compiled before it is reported. Defaults to <see langword="true" />.
    /// </summary>
    public const string VerifyMutantCompilation = BuildPropertyPrefix + "FrameShiftVerifyMutantCompilation";

    /// <summary>
    /// MSBuild property <c>FrameShiftMaxMutantsPerMember</c>: an <see cref="int" /> capping the number of
    /// mutants generated for a single member. Defaults to <c>64</c> and is clamped to at least <c>1</c>.
    /// </summary>
    public const string MaxMutantsPerMember = BuildPropertyPrefix + "FrameShiftMaxMutantsPerMember";

    /// <summary>
    /// MSBuild property <c>FrameShiftReportTrivialMutants</c>: a <see cref="bool" /> deciding whether
    /// equivalent mutants (<c>FSH0002</c>) and those excluded by policy (<c>FSH0008</c>) are reported. Defaults to <see langword="true" />.
    /// </summary>
    public const string ReportTrivialMutants = BuildPropertyPrefix + "FrameShiftReportTrivialMutants";

    /// <summary>
    /// MSBuild property <c>FrameShiftEnableRegexPatternMutations</c>: a <see cref="bool" /> switching the
    /// regular expression pattern family - anchors, quantifiers, groups and alternation - on or off
    /// without touching any other operator. Defaults to <see langword="true" />.
    /// </summary>
    public const string EnableRegexPatternMutations = BuildPropertyPrefix + "FrameShiftEnableRegexPatternMutations";

    /// <summary>
    /// MSBuild property <c>FrameShiftTestAnalyzers</c>: a semicolon-separated list of the test-surface
    /// analyzers (by <see cref="TestSurface.ITestFrameworkProbe.ConfigurationToken" />) allowed to run.
    /// Defaults to <c>Discovery</c>, which runs every framework's analyzer exactly as before this
    /// property existed.
    /// </summary>
    public const string TestAnalyzers = BuildPropertyPrefix + "FrameShiftTestAnalyzers";

    /// <summary>
    /// MSBuild property <c>TargetFramework</c>: the SDK's own property naming the target framework
    /// moniker of the current inner build, for example <c>net8.0</c>. Not a <c>FrameShift</c>-prefixed
    /// switch and not read through <see cref="FrameShiftOptions" /> - <see cref="Generation.TestSurfaceManifestGenerator" />
    /// reads it directly, purely to annotate the manifest with the framework it was collected under.
    /// The SDK does not expose it to analyzers on its own, so <c>NetEvolve.FrameShift.props</c> declares
    /// it as a <c>CompilerVisibleProperty</c> itself.
    /// </summary>
    public const string TargetFramework = BuildPropertyPrefix + "TargetFramework";
}
