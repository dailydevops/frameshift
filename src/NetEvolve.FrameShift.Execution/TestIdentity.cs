namespace NetEvolve.FrameShift.Execution;

/// <summary>
/// What identifies a test in every test host. The ids of the hosts do not: xUnit derives them from the path of
/// the test assembly, and every host runs a copy of its own.
/// </summary>
/// <param name="Type">The full name of the declaring type, or an empty string when the host does not name it.</param>
/// <param name="Method">The name of the test method, or an empty string when the host does not name it.</param>
/// <param name="DisplayName">The display name, which tells data rows apart.</param>
internal sealed record TestIdentity(string Type, string Method, string DisplayName);
