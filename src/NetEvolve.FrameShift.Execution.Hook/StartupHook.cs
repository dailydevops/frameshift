// The runtime looks for exactly this type: internal, in no namespace, with a static parameterless Initialize.
#pragma warning disable CA1050, S3903 // Declare types in namespaces
/// <summary>
/// Notices every <see cref="OutOfMemoryException" /> of a test host, also one that a test or the code under test
/// catches, so that a mutant reaching the memory limit is not reported as survived.
/// </summary>
internal static class StartupHook
#pragma warning restore CA1050, S3903
{
    // Both are also the names in HostMemoryLimit.
    private const string HooksVariable = "DOTNET_STARTUP_HOOKS";
    private const string MarkerVariable = "FRAMESHIFT_OUT_OF_MEMORY_MARKER";
    private const int ExitCode = 70;

    public static void Initialize()
    {
        var marker = Environment.GetEnvironmentVariable(MarkerVariable);

        // A process the tests start may run on a runtime that cannot load this assembly.
        var hooks = Environment.GetEnvironmentVariable(HooksVariable)?.Split(Path.PathSeparator) ?? [];
        var own = typeof(StartupHook).Assembly.Location;
        var others = string.Join(Path.PathSeparator, hooks.Where(hook => hook != own));
        Environment.SetEnvironmentVariable(HooksVariable, others.Length == 0 ? null : others);

        AppDomain.CurrentDomain.FirstChanceException += (_, args) =>
        {
            if (args.Exception is not OutOfMemoryException)
            {
                return;
            }

            if (marker is null)
            {
                // A hang while exiting is a timeout, which is no survivor either.
                Environment.Exit(ExitCode);
            }

            File.WriteAllBytes(marker, []);
        };
    }
}
