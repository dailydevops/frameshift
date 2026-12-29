namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;

/// <summary>
/// The tests reaching one mutant.
/// </summary>
/// <param name="Tests">The tests, fastest first.</param>
/// <param name="Duration">The time their recording runs took together, host starts included.</param>
internal sealed record SelectedTests(ImmutableArray<TestIdentity> Tests, TimeSpan Duration);
