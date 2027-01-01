namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;

/// <summary>
/// The base class library references the CLI's own compilation needs, on top of whatever is already
/// sitting in a test project's build output directory.
/// </summary>
/// <remarks>
/// A framework-dependent build output directory never contains the shared framework assemblies
/// themselves - <c>System.Private.CoreLib</c>, <c>System.Runtime</c> and the rest are resolved from the
/// installed shared runtime at execution time, not copied next to the application. Recompiling a
/// production source file from scratch therefore needs them named explicitly. An assembly compiled against
/// a newer runtime than the one executing it does not load, so they are taken from the installed runtime
/// matching the target framework of the test project, see <see cref="Resolve" />.
/// </remarks>
internal static class RuntimeAssemblyReferences
{
    private const string TrustedPlatformAssembliesKey = "TRUSTED_PLATFORM_ASSEMBLIES";
    private const string AssemblyExtension = ".dll";
    private const string FrameworkName = "Microsoft.NETCore.App";

    private static readonly Lazy<ImmutableArray<MetadataReference>> _shared = new Lazy<
        ImmutableArray<MetadataReference>
    >(CreateShared, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Gets the shared framework assemblies of the runtime this process is executing on.
    /// </summary>
    public static ImmutableArray<MetadataReference> Shared => _shared.Value;

    /// <summary>
    /// Returns the shared framework assemblies a mutant of the test project is compiled against.
    /// </summary>
    /// <param name="testAssemblyPath">The path of the test assembly, next to its <c>*.runtimeconfig.json</c>.</param>
    /// <returns>
    /// <see cref="Shared" /> when the test project targets the runtime of this process or names none, otherwise
    /// the assemblies of the installed runtime <see cref="SelectRuntimeDirectory" /> picks.
    /// </returns>
    /// <exception cref="InvalidOperationException">No installed runtime can run the test project.</exception>
    public static ImmutableArray<MetadataReference> Resolve(string testAssemblyPath)
    {
        var target = ReadTargetMajor(Path.ChangeExtension(testAssemblyPath, ".runtimeconfig.json"));

        if (target is not { } major || major == Environment.Version.Major)
        {
            return Shared;
        }

        var directory = SelectRuntimeDirectory(ListRuntimes(), major)
            ?? throw new InvalidOperationException(
                $"The test project targets .NET {major}, but 'dotnet --list-runtimes' shows no "
                    + $"{FrameworkName} {major} or newer to compile the mutants against."
            );

        return FromDirectory(directory);
    }

    /// <summary>
    /// Returns the major version of <c>runtimeOptions.tfm</c>, or <see langword="null" /> without a readable one.
    /// </summary>
    internal static int? ReadTargetMajor(string runtimeConfigPath)
    {
        if (!File.Exists(runtimeConfigPath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(runtimeConfigPath));
            var tfm = document.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString();
            var version = tfm?.TrimStart("netcoreapp".ToCharArray());

            return Version.TryParse(version, out var parsed) ? parsed.Major : null;
        }
        catch (Exception exception)
            when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // The test host cannot read it either, which the baseline run reports.
            return null;
        }
    }

    /// <summary>
    /// Picks the directory of the newest patch of the lowest installed major version that is at least
    /// <paramref name="major" />: the runtime a host runs on is never older than that.
    /// </summary>
    /// <param name="listRuntimes">The output of <c>dotnet --list-runtimes</c>.</param>
    /// <param name="major">The major version the test project targets.</param>
    internal static string? SelectRuntimeDirectory(string listRuntimes, int major)
    {
        var candidates =
            from line in listRuntimes.Split('\n', StringSplitOptions.TrimEntries)
            let parts = line.Split(' ', 3)
            where parts.Length == 3 && parts[0] == FrameworkName
            let version = Version.TryParse(parts[1].Split('-')[0], out var parsed) ? parsed : null
            where version is not null && version.Major >= major
            orderby version.Major, version descending
            select Path.Combine(parts[2].Trim('[', ']'), parts[1]);

        return candidates.FirstOrDefault();
    }

    /// <summary>
    /// References every managed assembly of <paramref name="directory" />; a shared runtime on Windows also
    /// holds native libraries.
    /// </summary>
    internal static ImmutableArray<MetadataReference> FromDirectory(string directory) =>
        [
            .. Directory
                .EnumerateFiles(directory, "*" + AssemblyExtension)
                .Where(IsManaged)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ];

    private static bool IsManaged(string path)
    {
        using var image = new PEReader(File.OpenRead(path));

        return image.HasMetadata;
    }

    // The same "dotnet" from PATH that runs the test host, see ProcessTestHostRunner.
    private static string ListRuntimes()
    {
#pragma warning disable S4036 // Use an absolute path for this command
        var startInfo = new ProcessStartInfo("dotnet", "--list-runtimes")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
#pragma warning restore S4036
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        return output;
    }

    private static ImmutableArray<MetadataReference> CreateShared()
    {
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);

        var frameworkPaths = GetTrustedPlatformAssemblies()
            .Where(path =>
                string.Equals(Path.GetDirectoryName(path), runtimeDirectory, StringComparison.OrdinalIgnoreCase)
            )
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return [.. frameworkPaths.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))];
    }

    private static ImmutableArray<string> GetTrustedPlatformAssemblies()
    {
        // Plain assigned local instead of a negated pattern variable: Stryker mutates the guard, and a
        // pattern variable left unassigned afterwards fails to compile (CS0165), which discards the method.
        var value = AppContext.GetData(TrustedPlatformAssembliesKey) as string;
        if (string.IsNullOrEmpty(value))
        {
            throw new InvalidOperationException(
                $"The current process does not publish '{TrustedPlatformAssembliesKey}', "
                    + "so no shared framework references can be resolved."
            );
        }

        return
        [
            .. value
                .Split(Path.PathSeparator)
                .Where(path => path.EndsWith(AssemblyExtension, StringComparison.OrdinalIgnoreCase)),
        ];
    }
}
