namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;

/// <summary>
/// The tests reaching one mutant.
/// </summary>
/// <param name="Tests">The tests, fastest first.</param>
/// <param name="Duration">The time their recording runs took together, host starts included.</param>
/// <param name="Complete">
/// Whether no other test can kill the mutant. When <see langword="false" />, only a failure of these tests
/// counts, and everything else is decided by the whole suite.
/// </param>
internal sealed record SelectedTests(ImmutableArray<TestIdentity> Tests, TimeSpan Duration, bool Complete);
