namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;

/// <summary>
/// The shared framework references the CLI's own compilation needs, on top of whatever is already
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
    /// Returns the shared framework assemblies a mutant of the test project is compiled against: those of
    /// <c>Microsoft.NETCore.App</c> and of every other framework its <c>*.runtimeconfig.json</c> names.
    /// </summary>
    /// <param name="testAssemblyPath">The path of the test assembly, next to its <c>*.runtimeconfig.json</c>.</param>
    /// <returns>
    /// <see cref="Shared" /> for <c>Microsoft.NETCore.App</c> when the test project targets the runtime of this
    /// process or names none, otherwise the assemblies of the installed runtime
    /// <see cref="SelectRuntimeDirectory" /> picks.
    /// </returns>
    /// <exception cref="InvalidOperationException">No installed framework can run the test project.</exception>
    public static ImmutableArray<MetadataReference> Resolve(string testAssemblyPath)
    {
        var runtimeConfigPath = Path.ChangeExtension(testAssemblyPath, ".runtimeconfig.json");
        var major = ReadTargetMajor(runtimeConfigPath) ?? Environment.Version.Major;
        var additional = ReadFrameworkNames(runtimeConfigPath).Where(name => name != FrameworkName).ToImmutableArray();

        if (major == Environment.Version.Major && additional.IsEmpty)
        {
            return Shared;
        }

        var runtimes = ListRuntimes();
        ImmutableArray<MetadataReference> Installed(string name) =>
            FromDirectory(
                SelectRuntimeDirectory(runtimes, major, name)
                    ?? throw new InvalidOperationException(
                        $"The test project targets .NET {major}, but 'dotnet --list-runtimes' shows no "
                            + $"{name} {major} or newer to compile the mutants against."
                    )
            );

        return additional.Aggregate(
            major == Environment.Version.Major ? Shared : Installed(FrameworkName),
            (references, name) => Merge(references, Installed(name).Select(reference => reference.Display!))
        );
    }

    /// <summary>
    /// Adds <paramref name="paths" /> to <paramref name="references" />. A same-named file replaces a reference
    /// only with a higher version, as in the test host.
    /// </summary>
    internal static ImmutableArray<MetadataReference> Merge(
        ImmutableArray<MetadataReference> references,
        IEnumerable<string> paths
    )
    {
        var byName = references.ToDictionary(
            reference => Path.GetFileName(reference.Display!),
            StringComparer.OrdinalIgnoreCase
        );

        foreach (var path in paths)
        {
            var fileName = Path.GetFileName(path);

            if (!byName.TryGetValue(fileName, out var existing) || IsNewer(path, existing.Display!))
            {
                byName[fileName] = MetadataReference.CreateFromFile(path);
            }
        }

        return [.. byName.Values];
    }

    /// <summary>
    /// Returns the major version of <c>runtimeOptions.tfm</c>, or <see langword="null" /> without a readable one.
    /// </summary>
    internal static int? ReadTargetMajor(string runtimeConfigPath) =>
        ReadRuntimeOptions<int?>(runtimeConfigPath, options =>
        {
            var version = options.GetProperty("tfm").GetString()?.TrimStart("netcoreapp".ToCharArray());

            return Version.TryParse(version, out var parsed) ? parsed.Major : null;
        });

    /// <summary>
    /// Returns the names in <c>runtimeOptions.framework</c> and <c>runtimeOptions.frameworks</c>.
    /// </summary>
    internal static ImmutableArray<string> ReadFrameworkNames(string runtimeConfigPath) =>
        ReadRuntimeOptions<ImmutableArray<string>?>(runtimeConfigPath, options =>
        {
            var frameworks = options.TryGetProperty("frameworks", out var several)
                ? several.EnumerateArray().ToList()
                : [];

            if (options.TryGetProperty("framework", out var single))
            {
                frameworks.Add(single);
            }

            return [.. frameworks.Select(framework => framework.GetProperty("name").GetString()!)];
        }) ?? [];

    private static T? ReadRuntimeOptions<T>(string runtimeConfigPath, Func<JsonElement, T> read)
    {
        if (!File.Exists(runtimeConfigPath))
        {
            return default;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(runtimeConfigPath));

            return read(document.RootElement.GetProperty("runtimeOptions"));
        }
        catch (Exception exception)
            when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // The test host cannot read it either, which the baseline run reports.
            return default;
        }
    }

    /// <summary>
    /// Picks the directory of the newest patch of the lowest installed major version that is at least
    /// <paramref name="major" />: the runtime a host runs on is never older than that.
    /// </summary>
    /// <param name="listRuntimes">The output of <c>dotnet --list-runtimes</c>.</param>
    /// <param name="major">The major version the test project targets.</param>
    /// <param name="name">The name of the shared framework.</param>
    internal static string? SelectRuntimeDirectory(string listRuntimes, int major, string name = FrameworkName)
    {
        var candidates =
            from line in listRuntimes.Split('\n', StringSplitOptions.TrimEntries)
            let parts = line.Split(' ', 3)
            where parts.Length == 3 && parts[0] == name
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

    private static bool IsNewer(string path, string other) =>
        AssemblyName.GetAssemblyName(path).Version > AssemblyName.GetAssemblyName(other).Version;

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

    // The directory as the core library reports it, with symbolic links resolved. The trusted platform
    // assemblies keep them, so matching their paths against it would find the core library alone.
    private static ImmutableArray<MetadataReference> CreateShared() =>
        FromDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
}
