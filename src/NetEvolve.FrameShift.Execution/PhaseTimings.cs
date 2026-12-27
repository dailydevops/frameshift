namespace NetEvolve.FrameShift.Execution;

/// <summary>
/// The time spent in each phase of executing mutants, added up over every mutant of a run. Once mutants
/// run in parallel these sums exceed the wall-clock time of the run.
/// </summary>
internal sealed class PhaseTimings
{
    private long _emitTicks;
    private long _workspaceTicks;
    private long _testHostTicks;

    /// <summary>
    /// Gets the time spent compiling mutants.
    /// </summary>
    public TimeSpan Emit => TimeSpan.FromTicks(Interlocked.Read(ref _emitTicks));

    /// <summary>
    /// Gets the time spent creating and removing the copies of the test output directory.
    /// </summary>
    public TimeSpan Workspace => TimeSpan.FromTicks(Interlocked.Read(ref _workspaceTicks));

    /// <summary>
    /// Gets the time spent running test host processes.
    /// </summary>
    public TimeSpan TestHost => TimeSpan.FromTicks(Interlocked.Read(ref _testHostTicks));

    /// <summary>
    /// Adds to <see cref="Emit" />. Safe to call from several workers at once.
    /// </summary>
    /// <param name="elapsed">The time to add.</param>
    public void AddEmit(TimeSpan elapsed) => Interlocked.Add(ref _emitTicks, elapsed.Ticks);

    /// <summary>
    /// Adds to <see cref="Workspace" />. Safe to call from several workers at once.
    /// </summary>
    /// <param name="elapsed">The time to add.</param>
    public void AddWorkspace(TimeSpan elapsed) => Interlocked.Add(ref _workspaceTicks, elapsed.Ticks);

    /// <summary>
    /// Adds to <see cref="TestHost" />. Safe to call from several workers at once.
    /// </summary>
    /// <param name="elapsed">The time to add.</param>
    public void AddTestHost(TimeSpan elapsed) => Interlocked.Add(ref _testHostTicks, elapsed.Ticks);
}
