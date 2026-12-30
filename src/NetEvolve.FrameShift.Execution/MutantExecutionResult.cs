namespace NetEvolve.FrameShift.Execution;

using NetEvolve.FrameShift.Mutations;

/// <summary>
/// The execution-based outcome of a single mutant.
/// </summary>
internal sealed class MutantExecutionResult
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MutantExecutionResult" /> class.
    /// </summary>
    /// <param name="mutation">The mutation that was executed.</param>
    /// <param name="verdict">The verdict the execution reached.</param>
    /// <param name="failure">
    /// The exception the test method threw, when <paramref name="verdict" /> is
    /// <see cref="MutantVerdict.Killed" /> and the mutant was run in-process; otherwise
    /// <see langword="null" />.
    /// </param>
    /// <param name="diagnostics">
    /// The captured standard output and standard error of the test host, when the mutant was run as a
    /// subprocess; otherwise <see langword="null" />.
    /// </param>
    public MutantExecutionResult(
        Mutation mutation,
        MutantVerdict verdict,
        Exception? failure,
        string? diagnostics = null
    )
    {
        Mutation = mutation ?? throw new ArgumentNullException(nameof(mutation));
        Verdict = verdict;
        Failure = failure;
        Diagnostics = diagnostics;
    }

    /// <summary>
    /// Gets the mutation that was executed.
    /// </summary>
    public Mutation Mutation { get; }

    /// <summary>
    /// Gets the verdict the execution reached.
    /// </summary>
    public MutantVerdict Verdict { get; }

    /// <summary>
    /// Gets the exception the test method threw when the mutant was killed running in-process, or
    /// <see langword="null" /> otherwise.
    /// </summary>
    public Exception? Failure { get; }

    /// <summary>
    /// Gets the captured standard output and standard error of the test host, when the mutant was run as
    /// a subprocess through <see cref="ProcessTestHostRunner" />; otherwise <see langword="null" />.
    /// </summary>
    public string? Diagnostics { get; }

    /// <summary>
    /// Gets why the mutant was reported as survived without a test host run, or <see langword="null" />
    /// when it was executed or did not compile.
    /// </summary>
    public string? EquivalenceReason { get; init; }

    /// <summary>
    /// Gets a value indicating whether the mutant was reported as survived without a test host run because
    /// no test reaches it.
    /// </summary>
    public bool Unreached { get; init; }

    /// <summary>
    /// Gets the note the progress line and the reports put behind an <see cref="Unreached" /> mutant, or
    /// <see langword="null" /> when the mutant is reached.
    /// </summary>
    public string? UnreachedNote => Unreached ? " (not executed by any test)" : null;

    /// <summary>
    /// Gets a value indicating whether the mutant was reported as survived without a test host run of its own
    /// because its value never differed from the original's.
    /// </summary>
    public bool Unchanged { get; init; }

    /// <summary>
    /// Gets the mutation this result was copied from, because it is the same program, or <see langword="null" />
    /// when the result is the mutant's own.
    /// </summary>
    public Mutation? DuplicateOf { get; private init; }

    /// <summary>
    /// Returns this result for <paramref name="duplicate" />, a mutation that is the same program.
    /// </summary>
    public MutantExecutionResult CopyTo(Mutation duplicate) =>
        new MutantExecutionResult(duplicate, Verdict, Failure, Diagnostics)
        {
            EquivalenceReason = EquivalenceReason,
            Unreached = Unreached,
            Unchanged = Unchanged,
            DuplicateOf = Mutation,
        };
}
