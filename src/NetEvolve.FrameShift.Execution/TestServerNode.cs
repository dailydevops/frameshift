namespace NetEvolve.FrameShift.Execution;

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

/// <summary>
/// One test as a test host in server mode reports it, discovered or with a result.
/// </summary>
/// <param name="Uid">The id of the test. It may differ between copies of the test assembly.</param>
/// <param name="State">The reported execution state.</param>
/// <param name="Node">The reported node, which requests the same test from the same host.</param>
internal sealed record TestServerNode(string Uid, string State, JsonElement Node)
{
    /// <summary>
    /// Gets what identifies the test in every host.
    /// </summary>
    public TestIdentity Identity =>
        new TestIdentity(Read("location.type"), Read("location.method"), Read("display-name"));

    /// <summary>
    /// Gets a value indicating whether the node reports the end of a test.
    /// </summary>
    public bool IsResult => State is not ("discovered" or "in-progress");

    /// <summary>
    /// Gets a value indicating whether the result is not a pass. A skipped test did not fail, anything unknown
    /// counts as a failure.
    /// </summary>
    public bool Failed => State is not ("passed" or "skipped");

    /// <summary>
    /// Gets the duration of the test as the host measured it.
    /// </summary>
    public TimeSpan Duration =>
        Node.TryGetProperty("time.duration-ms", out var duration) && duration.ValueKind == JsonValueKind.Number
            ? TimeSpan.FromMilliseconds(duration.GetDouble())
            : TimeSpan.Zero;

    /// <summary>
    /// Creates a test from a node, unless it is none, such as a namespace or a class.
    /// </summary>
    public static bool TryCreate(JsonElement node, [NotNullWhen(true)] out TestServerNode? test)
    {
        test =
            node.TryGetProperty("node-type", out var type)
            && string.Equals(type.GetString(), "action", StringComparison.Ordinal)
            && node.TryGetProperty("execution-state", out var state)
                ? new TestServerNode(node.GetProperty("uid").GetString()!, state.GetString()!, node)
                : null;

        return test is not null;
    }

    private string Read(string name) =>
        Node.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;
}
