namespace NetEvolve.FrameShift.Execution;

/// <summary>
/// The time spent in each phase of executing mutants, added up over every mutant of a run. Once mutants
/// run in parallel these sums exceed the wall-clock time of the run.
/// </summary>
internal sealed class PhaseTimings
{
    /// <summary>
    /// Gets or sets the time spent compiling mutants.
    /// </summary>
    public TimeSpan Emit { get; set; }

    /// <summary>
    /// Gets or sets the time spent creating and removing the copies of the test output directory.
    /// </summary>
    public TimeSpan Workspace { get; set; }

    /// <summary>
    /// Gets or sets the time spent running test host processes.
    /// </summary>
    public TimeSpan TestHost { get; set; }
}
