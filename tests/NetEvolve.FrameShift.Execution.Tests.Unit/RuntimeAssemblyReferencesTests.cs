namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System.Collections.Immutable;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>
/// Pins the contract the execution CLI's reference collection relies on: every reference resolves to a
/// file that actually exists, at least the core library the executing runtime is built on is included,
/// and every reference sits in the very same directory the executing runtime's core library lives in.
/// </summary>
public class RuntimeAssemblyReferencesTests
{
    [Test]
    public async Task Shared_IsNotEmpty() => _ = await Assert.That(RuntimeAssemblyReferences.Shared).IsNotEmpty();

    [Test]
    public async Task Shared_EveryReference_ResolvesToAnExistingFile()
    {
        var missing = RuntimeAssemblyReferences.Shared.Where(reference => !File.Exists(reference.Display));

        _ = await Assert.That(missing).IsEmpty();
    }

    [Test]
    public async Task Shared_IncludesTheExecutingCoreLibrary()
    {
        var coreLibraryPath = typeof(object).Assembly.Location;

        var matches = RuntimeAssemblyReferences.Shared.Any(reference =>
            string.Equals(reference.Display, coreLibraryPath, StringComparison.OrdinalIgnoreCase)
        );

        _ = await Assert.That(matches).IsTrue();
    }

    [Test]
    public async Task Shared_EveryReference_SitsInTheRuntimeDirectory()
    {
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);

        var mismatched = RuntimeAssemblyReferences.Shared.Where(reference =>
            !string.Equals(
                Path.GetDirectoryName(reference.Display),
                runtimeDirectory,
                StringComparison.OrdinalIgnoreCase
            )
        );

        _ = await Assert.That(mismatched).IsEmpty();
    }

    [Test]
    public async Task Shared_CalledTwice_ReturnsTheSameCachedInstance()
    {
        var first = RuntimeAssemblyReferences.Shared;
        var second = RuntimeAssemblyReferences.Shared;

        _ = await Assert.That(first).IsEqualTo(second);
    }

    [Test]
    public async Task Shared_ContainsNoDuplicateFileNames()
    {
        var fileNames = RuntimeAssemblyReferences
            .Shared.Select(reference => Path.GetFileName(reference.Display ?? string.Empty))
            .ToImmutableArray();

        var duplicateCount = fileNames.Length - fileNames.Distinct(StringComparer.OrdinalIgnoreCase).Count();

        _ = await Assert.That(duplicateCount).IsEqualTo(0);
    }

    private const string Runtimes = """
        Microsoft.AspNetCore.App 8.0.20 [/dotnet/shared/Microsoft.AspNetCore.App]
        Microsoft.NETCore.App unknown [/dotnet/shared/Microsoft.NETCore.App]
        Microsoft.NETCore.App 8.0.4 [/dotnet/shared/Microsoft.NETCore.App]
        Microsoft.NETCore.App 8.0.20 [/dotnet/shared/Microsoft.NETCore.App]
        Microsoft.NETCore.App 10.0.1 [/program files/dotnet/shared/Microsoft.NETCore.App]
        Microsoft.NETCore.App 11.0.0-rc.1.1 [/dotnet/shared/Microsoft.NETCore.App]
        """;

    [Test]
    [Arguments(8, "/dotnet/shared/Microsoft.NETCore.App", "8.0.20")]
    [Arguments(9, "/program files/dotnet/shared/Microsoft.NETCore.App", "10.0.1")]
    [Arguments(11, "/dotnet/shared/Microsoft.NETCore.App", "11.0.0-rc.1.1")]
    public async Task SelectRuntimeDirectory_PicksTheNewestPatchOfTheLowestLoadableMajor(
        int major,
        string root,
        string version
    ) =>
        _ = await Assert
            .That(RuntimeAssemblyReferences.SelectRuntimeDirectory(Runtimes, major))
            .IsEqualTo(Path.Combine(root, version));

    [Test]
    public async Task SelectRuntimeDirectory_WithoutALoadableRuntime_ReturnsNull() =>
        _ = await Assert.That(RuntimeAssemblyReferences.SelectRuntimeDirectory(Runtimes, 12)).IsNull();

    [Test]
    [Arguments("""{ "runtimeOptions": { "tfm": "net8.0" } }""", 8)]
    [Arguments("""{ "runtimeOptions": { "tfm": "netcoreapp3.1" } }""", 3)]
    [Arguments("""{ "runtimeOptions": {} }""", null)]
    [Arguments("""{ "runtimeOptions": { "tfm": null } }""", null)]
    [Arguments("""{ "runtimeOptions": { "tfm": "unknown" } }""", null)]
    [Arguments("""{ "runtimeOptions": { "tfm": 8 } }""", null)]
    [Arguments("[]", null)]
    [Arguments("not json", null)]
    public async Task ReadTargetMajor_ReadsTheTargetFramework(string content, int? expected)
    {
        var path = Path.GetTempFileName();

        try
        {
            await File.WriteAllTextAsync(path, content);

            _ = await Assert.That(RuntimeAssemblyReferences.ReadTargetMajor(path)).IsEqualTo(expected);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task FromDirectory_SkipsNativeLibraries()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-references-").FullName;

        try
        {
            var managed = Path.Combine(directory, "Managed.dll");
            File.Copy(typeof(RuntimeAssemblyReferencesTests).Assembly.Location, managed);
            // An image without CLI metadata, as coreclr.dll next to the managed assemblies on Windows.
            var native = await File.ReadAllBytesAsync(managed);
            ClearCliHeader(native);
            await File.WriteAllBytesAsync(Path.Combine(directory, "Native.dll"), native);

            var references = RuntimeAssemblyReferences.FromDirectory(directory);

            _ = await Assert
                .That(references.Select(reference => reference.Display))
                .IsEquivalentTo(new string?[] { managed });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Resolve_WithoutARuntimeForTheTargetFramework_SaysSo()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-references-").FullName;

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Tests.runtimeconfig.json"),
                """{ "runtimeOptions": { "tfm": "net99.0" } }"""
            );

            _ = await Assert
                .That(() => RuntimeAssemblyReferences.Resolve(Path.Combine(directory, "Tests.dll")))
                .Throws<InvalidOperationException>()
                .WithMessageContaining("targets .NET 99", StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments("""{ "runtimeOptions": { "framework": { "name": "A" } } }""", "A")]
    [Arguments("""{ "runtimeOptions": { "frameworks": [ { "name": "A" }, { "name": "B" } ] } }""", "A,B")]
    [Arguments("""{ "runtimeOptions": {} }""", "")]
    [Arguments("""{ "runtimeOptions": { "frameworks": 1 } }""", "")]
    public async Task ReadFrameworkNames_ReadsEveryFramework(string content, string expected)
    {
        var path = Path.GetTempFileName();

        try
        {
            await File.WriteAllTextAsync(path, content);

            _ = await Assert
                .That(string.Join(',', RuntimeAssemblyReferences.ReadFrameworkNames(path)))
                .IsEqualTo(expected);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // The tool's own major version and another one: .NET 1 is installed nowhere.
    [Test]
    [Arguments("net10.0")]
    [Arguments("netcoreapp1.0")]
    public async Task Resolve_WithAnAdditionalFramework_ReferencesItToo(string tfm)
    {
        var references = ResolveFor(
            $$"""
            { "runtimeOptions": { "tfm": "{{tfm}}", "frameworks": [
              { "name": "Microsoft.NETCore.App" }, { "name": "Microsoft.AspNetCore.App" } ] } }
            """
        );

        var fileNames = references.Select(reference => Path.GetFileName(reference.Display)).ToList();

        using (Assert.Multiple())
        {
            _ = await Assert.That(fileNames).Contains("System.Private.CoreLib.dll");
            _ = await Assert.That(fileNames).Contains("Microsoft.AspNetCore.Http.Abstractions.dll");
            _ = await Assert.That(fileNames.Distinct().Count()).IsEqualTo(fileNames.Count);
        }
    }

    [Test]
    public async Task Resolve_WithAFrameworkThatIsNotInstalled_SaysSo() =>
        _ = await Assert
            .That(() =>
                ResolveFor("""{ "runtimeOptions": { "tfm": "net10.0", "framework": { "name": "Unknown.App" } } }""")
            )
            .Throws<InvalidOperationException>()
            .WithMessageContaining("no Unknown.App 10 or newer", StringComparison.Ordinal);

    private static ImmutableArray<MetadataReference> ResolveFor(string runtimeConfig)
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-references-").FullName;

        try
        {
            File.WriteAllText(Path.Combine(directory, "Tests.runtimeconfig.json"), runtimeConfig);

            return RuntimeAssemblyReferences.Resolve(Path.Combine(directory, "Tests.dll"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task ReadTargetMajor_WithoutAFile_ReturnsNull() =>
        _ = await Assert
            .That(RuntimeAssemblyReferences.ReadTargetMajor(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}")))
            .IsNull();

    // .NET 1 is installed nowhere, so the next higher installed major is taken.
    [Test]
    public async Task Resolve_ForAnotherMajor_ReferencesAnInstalledRuntime()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-references-").FullName;

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Tests.runtimeconfig.json"),
                """{ "runtimeOptions": { "tfm": "netcoreapp1.0" } }"""
            );

            var references = RuntimeAssemblyReferences.Resolve(Path.Combine(directory, "Tests.dll"));

            _ = await Assert
                .That(references.Select(reference => Path.GetFileName(reference.Display)))
                .Contains("System.Private.CoreLib.dll");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_WithoutARuntimeForTheTargetFramework_FailsTheBaseline()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-references-").FullName;

        try
        {
            var assembly = typeof(RuntimeAssemblyReferencesTests).Assembly.Location;
            File.Copy(assembly, Path.Combine(directory, "Production.dll"));
            File.Copy(assembly, Path.Combine(directory, "Tests.dll"));
            var source = Path.Combine(directory, "Production.cs");
            await File.WriteAllTextAsync(source, "public static class Production;");
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Tests.runtimeconfig.json"),
                """{ "runtimeOptions": { "tfm": "net99.0" } }"""
            );
            _ = ExecutionCliOptions.TryParse(
                [
                    "--test-output",
                    directory,
                    "--production-dll",
                    "Production.dll",
                    "--test-dll",
                    "Tests.dll",
                    "--source",
                    source,
                ],
                out var options,
                out _
            );
            using var output = new StringWriter();

            var score = await MutationExecutionCli.RunAsync(options!, output);

            using (Assert.Multiple())
            {
                _ = await Assert.That(score).IsNull();
                _ = await Assert
                    .That(output.ToString())
                    .StartsWith("Baseline failed: The test project targets .NET 99");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // A package newer than the framework assembly of the same name is copied to the output and loaded instead.
    [Test]
    [Arguments("99.0.0.0", true)]
    [Arguments("1.0.0.0", false)]
    public async Task CollectReferences_SameNamedAssemblyInTheOutput_WinsOnlyWhenNewer(string version, bool wins)
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-references-").FullName;

        try
        {
            var path = Path.Combine(directory, "System.Linq.dll");
            var emit = CSharpCompilation
                .Create(
                    "System.Linq",
                    [CSharpSyntaxTree.ParseText($"""[assembly: System.Reflection.AssemblyVersion("{version}")]""")],
                    RuntimeAssemblyReferences.Shared,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                )
                .Emit(path);

            var references = MutationExecutionCli.CollectReferences(
                RuntimeAssemblyReferences.Shared,
                directory,
                "Production.dll"
            );

            var linq = references.Single(reference => Path.GetFileName(reference.Display) == "System.Linq.dll");
            using (Assert.Multiple())
            {
                _ = await Assert.That(emit.Success).IsTrue();
                _ = await Assert.That(linq.Display == path).IsEqualTo(wins);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Zeroes data directory 14 of the optional header, which points to the CLI header.
    private static void ClearCliHeader(byte[] image)
    {
        using var reader = new PEReader(new MemoryStream(image));
        var headers = reader.PEHeaders;
        var directories = headers.PEHeaderStartOffset + (headers.PEHeader!.Magic == PEMagic.PE32 ? 96 : 112);
        Array.Clear(image, directories + (14 * 8), 8);
    }
}
