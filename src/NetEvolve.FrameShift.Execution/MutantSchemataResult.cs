namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;

/// <summary>
/// The outcome of <see cref="MutantSchemataBuilder.Build" />.
/// </summary>
/// <param name="AssemblyBytes">
/// The emitted schemata assembly, or <see langword="null" /> when even the sources without any mutant do
/// not emit.
/// </param>
/// <param name="Included">The mutants compiled into the assembly.</param>
/// <param name="Excluded">The mutants that still need a build of their own.</param>
internal sealed record MutantSchemataResult(
    byte[]? AssemblyBytes,
    ImmutableArray<SchemataMutant> Included,
    ImmutableArray<SchemataMutant> Excluded
);
