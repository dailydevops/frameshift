namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;

/// <summary>
/// What is recorded and run as one: a single test, or every row of a method when a host does not name its rows as
/// the listing host did, for example because a row contains the current time.
/// </summary>
/// <param name="Type">The full name of the declaring type, see <see cref="TestIdentity.Type" />.</param>
/// <param name="Method">The name of the test method, see <see cref="TestIdentity.Method" />.</param>
/// <param name="ListedNames">The display names the listing host gave the tests of the method, sorted.</param>
/// <param name="DisplayName">The display name of the single test, or <see langword="null" /> for every row.</param>
internal sealed record TestUnit(string Type, string Method, ImmutableArray<string> ListedNames, string? DisplayName)
{
    /// <summary>
    /// Gets how messages call the unit.
    /// </summary>
    public string Name => DisplayName ?? $"{Type}.{Method}";

    /// <summary>
    /// Returns the tests of the unit among those of a host, or none when they cannot be told. A single test is
    /// only found by its name while the host names all tests of the method as the listing host did: otherwise the
    /// name may belong to another row.
    /// </summary>
    public IEnumerable<TestServerNode> FindIn(ILookup<TestIdentity, TestServerNode> tests)
    {
        var method = tests
            .Where(test =>
                string.Equals(test.Key.Type, Type, StringComparison.Ordinal)
                && string.Equals(test.Key.Method, Method, StringComparison.Ordinal)
            )
            .SelectMany(test => test)
            .ToList();

        if (DisplayName is null)
        {
            return method;
        }

        return ListedNames.SequenceEqual(Names(method), StringComparer.Ordinal)
            ? tests[new TestIdentity(Type, Method, DisplayName)]
            : [];
    }

    /// <summary>
    /// Returns the sorted display names of tests.
    /// </summary>
    public static ImmutableArray<string> Names(IEnumerable<TestServerNode> tests) =>
        [.. tests.Select(test => test.Identity.DisplayName).Order(StringComparer.Ordinal)];
}
