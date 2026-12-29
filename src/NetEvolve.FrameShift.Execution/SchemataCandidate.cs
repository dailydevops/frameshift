namespace NetEvolve.FrameShift.Execution;

using Microsoft.CodeAnalysis;

/// <summary>
/// A mutant <see cref="SchemataEligibility" /> accepted for the schemata assembly.
/// </summary>
/// <param name="Mutant">The mutant and its id.</param>
/// <param name="Target">The expression or statement of the unmutated tree the switch is put around.</param>
/// <param name="Replacement">What <paramref name="Target" /> becomes while the mutant is active.</param>
/// <param name="TypeName">
/// The fully qualified type of an expression target, or <see langword="null" /> for a statement target.
/// </param>
internal sealed record SchemataCandidate(
    SchemataMutant Mutant,
    SyntaxNode Target,
    SyntaxNode Replacement,
    string? TypeName
);
