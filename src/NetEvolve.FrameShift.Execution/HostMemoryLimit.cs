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

    // Set while hosts run with the startup hook; the marker is null once an OutOfMemoryException ends the host.
    private static readonly AsyncLocal<(bool Active, string? Marker)> Watch = new();

    private const string HooksVariable = "DOTNET_STARTUP_HOOKS";
    private const string MarkerVariable = "FRAMESHIFT_OUT_OF_MEMORY_MARKER";

    private static readonly string HookPath = Path.Combine(
        AppContext.BaseDirectory,
        "NetEvolve.FrameShift.Execution.Hook.dll"
    );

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
    /// <remarks>
    /// Unless the limit is <c>0</c>, the hosts also record whether they raise an
    /// <see cref="OutOfMemoryException" />, until <see cref="EndOnOutOfMemory" />.
    /// </remarks>
    public static void Apply(ExecutionCliOptions options)
    {
        Current.Value = Resolve(
            options.MaxHostMemoryMegabytes,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            options.Workers,
            UserVariables.Any(name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
        );
        Watch.Value =
            options.MaxHostMemoryMegabytes == 0
                ? default
                : (true, Path.Combine(Path.GetTempPath(), $"frameshift-oom-{Guid.NewGuid():N}"));
    }

    /// <summary>
    /// Makes every host started from now on end at its first <see cref="OutOfMemoryException" />, even one that
    /// would be caught. Call it after the baseline: when the baseline raised one itself, the hosts are left alone
    /// and a warning is returned.
    /// </summary>
    public static string? EndOnOutOfMemory()
    {
        if (Watch.Value is not (true, { } marker))
        {
            return null;
        }

        var raised = File.Exists(marker);
        File.Delete(marker);
        Watch.Value = (!raised, null);

        return raised
            ? "Warning: the test suite raises an OutOfMemoryException without a mutant; a mutant that reaches the "
                + "memory limit and has it caught can be reported as survived."
            : null;
    }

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

        if (Watch.Value is (true, var marker))
        {
            _ = environment.TryGetValue(HooksVariable, out var hooks);
            environment[HooksVariable] = string.IsNullOrEmpty(hooks) ? HookPath : hooks + Path.PathSeparator + HookPath;
            environment[MarkerVariable] = marker;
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
