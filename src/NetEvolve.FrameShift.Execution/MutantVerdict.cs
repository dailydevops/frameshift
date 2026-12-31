namespace NetEvolve.FrameShift.Execution;

/// <summary>
/// The execution-based verdict of a single mutant, as opposed to the static verdicts the analyzer
/// reports (<c>FSH0001</c>, <c>FSH0006</c>, <c>FSH0007</c>): this one comes from actually running code.
/// </summary>
internal enum MutantVerdict
{
    /// <summary>
    /// A test failed against the mutant assembly: the suite notices this mutation.
    /// </summary>
    Killed,

    /// <summary>
    /// No test failed against the mutant assembly, as against the original program: the suite does not
    /// notice this mutation.
    /// </summary>
    Survived,

    /// <summary>
    /// The mutant did not compile at all, so it was never a real mutation of the program and is excluded
    /// from the mutation score the same way the analyzer excludes a mutant
    /// <see cref="Mutations.MutantViability.DoesNotCompile" /> ever reaches classification for.
    /// </summary>
    BuildFailed,

    /// <summary>
    /// The test host was killed for exceeding its timeout before it reported an exit code. This is not a
    /// kill: an infinite loop a mutation introduced is a real gap, but this runner cannot currently tell
    /// that apart from the host being slow or stuck for an unrelated reason, so a timeout is excluded
    /// from the mutation score the same way a mutant that never became a real program is.
    /// </summary>
    Timeout,
}
