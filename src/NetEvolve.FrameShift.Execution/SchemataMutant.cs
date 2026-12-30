namespace NetEvolve.FrameShift.Execution;

using Microsoft.CodeAnalysis;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// One mutation as <see cref="MutantSchemataBuilder" /> sorted it.
/// </summary>
/// <param name="Id">
/// The positive number that activates the mutant in the schemata assembly, or <c>0</c> for an excluded
/// mutant, which is not part of that assembly.
/// </param>
/// <param name="Mutation">The mutation.</param>
/// <param name="Tree">The unmutated syntax tree the mutation belongs to.</param>
internal sealed record SchemataMutant(int Id, Mutation Mutation, SyntaxTree Tree)
{
    /// <summary>
    /// Gets a value indicating whether the recording run compares the mutant's value with the original's.
    /// </summary>
    public bool ObservesValue { get; init; }
}
