namespace NetEvolve.FrameShift.Equivalence;

/// <summary>
/// The immutable outcome of classifying a mutant as trivial, meaning that it is not reported as a
/// testing gap, either because no test could distinguish it from the original code or because it is
/// excluded by policy.
/// </summary>
/// <remarks>
/// A verdict is either <see cref="NotTrivial" /> or a trivial verdict carrying the
/// <see cref="Reason" /> that made it trivial. <see cref="IsExcludedByPolicy" /> tells the two kinds apart:
/// a provably equivalent mutant is reported as <c>FSH0002</c>, one excluded by policy, which a test may well
/// kill, as <c>FSH0008</c>. The reason is used as the second message argument of both, therefore it is written lowercase and phrased as a clause, so that it reads
/// naturally inside the parentheses of the diagnostic message.
/// </remarks>
internal sealed class EquivalenceVerdict
{
    private static readonly EquivalenceVerdict _notTrivial = new EquivalenceVerdict(
        isTrivial: false,
        isExcludedByPolicy: false,
        reason: null
    );

    /// <summary>
    /// Initializes a new instance of the <see cref="EquivalenceVerdict" /> class.
    /// </summary>
    /// <param name="isTrivial">Whether the mutant cannot change observable behaviour.</param>
    /// <param name="isExcludedByPolicy">Whether the verdict is a policy rather than a proof.</param>
    /// <param name="reason">The reason the mutant is trivial, or <see langword="null" />.</param>
    private EquivalenceVerdict(bool isTrivial, bool isExcludedByPolicy, string? reason)
    {
        IsTrivial = isTrivial;
        IsExcludedByPolicy = isExcludedByPolicy;
        Reason = reason;
    }

    /// <summary>
    /// Gets the verdict used whenever triviality could not be proven, which is the conservative
    /// default of the classification.
    /// </summary>
    public static EquivalenceVerdict NotTrivial => _notTrivial;

    /// <summary>
    /// Gets a value indicating whether the mutant is not reported as a testing gap.
    /// </summary>
    public bool IsTrivial { get; }

    /// <summary>
    /// Gets a value indicating whether the mutant is excluded by policy. A test may be able to kill it.
    /// </summary>
    public bool IsExcludedByPolicy { get; }

    /// <summary>
    /// Gets a value indicating whether the mutant is proven to leave observable behaviour unchanged.
    /// </summary>
    public bool IsProvablyEquivalent => IsTrivial && !IsExcludedByPolicy;

    /// <summary>
    /// Gets the short, lowercase reason clause explaining why the mutant is trivial, or
    /// <see langword="null" /> if <see cref="IsTrivial" /> is <see langword="false" />.
    /// </summary>
    public string? Reason { get; }

    /// <summary>
    /// Creates the verdict of a provably equivalent mutant carrying <paramref name="reason" />.
    /// </summary>
    /// <param name="reason">
    /// The short, lowercase reason clause, e.g. <c>the mutated expression folds to the same constant</c>.
    /// </param>
    /// <returns>A trivial verdict.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reason" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="reason" /> is empty.</exception>
    public static EquivalenceVerdict Trivial(string reason) => Create(isExcludedByPolicy: false, reason);

    /// <summary>
    /// Creates the verdict of a mutant excluded by policy, carrying <paramref name="reason" />.
    /// </summary>
    /// <param name="reason">The short, lowercase reason clause.</param>
    /// <returns>A trivial verdict that claims no equivalence.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reason" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="reason" /> is empty.</exception>
    public static EquivalenceVerdict Excluded(string reason) => Create(isExcludedByPolicy: true, reason);

    private static EquivalenceVerdict Create(bool isExcludedByPolicy, string reason)
    {
        if (reason is null)
        {
            throw new ArgumentNullException(nameof(reason));
        }

        if (reason.Length == 0)
        {
            throw new ArgumentException("The reason must not be empty.", nameof(reason));
        }

        return new EquivalenceVerdict(isTrivial: true, isExcludedByPolicy, reason);
    }

    /// <inheritdoc />
    public override string ToString() => Reason ?? "not trivial";
}
