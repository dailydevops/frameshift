namespace NetEvolve.FrameShift.Execution;

using System.Globalization;

/// <summary>
/// The limit of the managed heap of a test host, so that a mutant allocating without end ends its own host instead
/// of exhausting the machine.
/// </summary>
internal static class HostMemoryLimit
{
    private const string Variable = "DOTNET_GCHeapHardLimit";
    private const long MiB = 1L << 20;
    private const long Floor = 2048 * MiB;

    // Ambient, so that every way of starting a host applies it; it flows into the parallel mutant runs of one run.
    private static readonly AsyncLocal<long?> Current = new();

    private static readonly string[] UserVariables =
    [
        Variable,
        "DOTNET_GCHeapHardLimitPercent",
        "COMPlus_GCHeapHardLimit",
        "COMPlus_GCHeapHardLimitPercent",
    ];

    /// <summary>
    /// Returns the limit in bytes, or <see langword="null" /> for none.
    /// </summary>
    /// <param name="megabytes">The value of <c>--max-host-memory-mb</c>, <see langword="null" /> without it.</param>
    /// <param name="availableBytes">The total memory of the machine.</param>
    /// <param name="workers">The number of test hosts running at the same time.</param>
    /// <param name="userLimit">Whether the user already limits the heap through the environment.</param>
    public static long? Resolve(int? megabytes, long availableBytes, int workers, bool userLimit)
    {
        if (userLimit || megabytes == 0)
        {
            return null;
        }

        return megabytes is { } value ? value * MiB : Math.Max(Floor, availableBytes / 4 * 3 / workers);
    }

    /// <summary>
    /// Limits every test host the calling async method starts from now on.
    /// </summary>
    public static void Apply(ExecutionCliOptions options) =>
        Current.Value = Resolve(
            options.MaxHostMemoryMegabytes,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            options.Workers,
            UserVariables.Any(name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
        );

    /// <summary>
    /// Sets the limit of the current run, if any, in the environment of a test host.
    /// </summary>
    public static void AddTo(IDictionary<string, string?> environment)
    {
        if (Current.Value is { } bytes)
        {
            // The runtime reads the value as hexadecimal.
            environment[Variable] = bytes.ToString("X", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Returns what to tell about the limit when a host failed, or an empty text without a limit.
    /// </summary>
    public static string Hint =>
        Current.Value is { } bytes
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"The test host was limited to {bytes / MiB} MiB of managed heap, see --max-host-memory-mb.{Environment.NewLine}"
            )
            : string.Empty;
}
