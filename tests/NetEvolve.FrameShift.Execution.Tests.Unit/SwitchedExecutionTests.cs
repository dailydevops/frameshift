namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System.Collections.Immutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Execution;
using NetEvolve.FrameShift.Mutations;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// Compares the verdicts of <see cref="SwitchedExecution" /> with those of a build per mutant, both reached
/// by real test host processes.
/// </summary>
public partial class SwitchedExecutionTests
{
    private const string ProductionFileName = "Fixture.dll";
    private const string HostFileName = "Host.dll";

    // Green exactly when the production assembly behaves as the unmutated one did.
    private const string Host =
        "return Fixture.Probe.Run() == System.IO.File.ReadAllText("
        + "System.IO.Path.Combine(System.AppContext.BaseDirectory, \"expected.txt\")) ? 0 : 1;";

    private const string NoSelection =
        "Tests are not selected per mutant: the test project does not use Microsoft.Testing.Platform. "
        + "Every switched mutant runs the full suite.";

    [Test]
    public async Task ExecuteAsync_EveryMutantOfTheSchemataFixture_HasTheVerdictOfItsOwnBuild()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-switched-");

        try
        {
            var (compilation, mutations) = await PrepareAsync(directory.FullName).ConfigureAwait(false);
            var options = ParseOptions(directory.FullName);
            var timings = new PhaseTimings();
            using var output = new StringWriter();
            using var execution = await SwitchedExecution
                .PrepareAsync(compilation, mutations, options, options.Timeout, output, timings)
                .ConfigureAwait(false);

            var differences = await CompareAsync(compilation, mutations, options, execution).ConfigureAwait(false);

            using (Assert.Multiple())
            {
                // No warning; a console test host only says that no tests are selected.
                _ = await Assert.That(output.ToString().TrimEnd()).IsEqualTo(NoSelection);
                _ = await Assert.That(execution.Switched).IsGreaterThan(mutations.Length / 2);
                _ = await Assert.That(differences).IsEmpty();
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ExecuteAsync_WithoutExcludedMutants_EmitsOnce()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-switched-emit-");

        try
        {
            var (compilation, mutations) = await PrepareAsync(
                    directory.FullName,
                    "namespace Fixture; public static class Subject { public static int F(int a, int b) => a + b; }",
                    "namespace Fixture; public static class Probe { public static string Run() => \"\" + Subject.F(5, 3); }"
                )
                .ConfigureAwait(false);
            var timings = new PhaseTimings();
            using var output = new StringWriter();
            using var execution = await SwitchedExecution
                .PrepareAsync(
                    compilation,
                    mutations,
                    ParseOptions(directory.FullName),
                    TimeSpan.FromSeconds(60),
                    output,
                    timings
                )
                .ConfigureAwait(false);

            foreach (var (mutation, tree) in mutations)
            {
                _ = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);
            }

            using (Assert.Multiple())
            {
                _ = await Assert.That(mutations.Length).IsGreaterThan(1);
                _ = await Assert.That(execution.Switched).IsEqualTo(mutations.Length);
                _ = await Assert.That(timings.Emits).IsEqualTo(1);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ExecuteAsync_EquivalentMutant_IsNotExecutedAndNeedsNoBuild()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-switched-equivalent-");

        try
        {
            var (compilation, mutations) = await PrepareAsync(
                    directory.FullName,
                    "namespace Fixture; public static class Subject { public static int F(int a) { return a + 2; a++; return a; } }",
                    "namespace Fixture; public static class Probe { public static string Run() => \"\" + Subject.F(5); }"
                )
                .ConfigureAwait(false);
            var timings = new PhaseTimings();
            using var output = new StringWriter();
            using var execution = await SwitchedExecution
                .PrepareAsync(
                    compilation,
                    mutations,
                    ParseOptions(directory.FullName),
                    TimeSpan.FromSeconds(60),
                    output,
                    timings
                )
                .ConfigureAwait(false);
            var skipped = 0;

            foreach (var (mutation, tree) in mutations)
            {
                var result = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);
                skipped += result.EquivalenceReason is null ? 0 : 1;
            }

            using (Assert.Multiple())
            {
                _ = await Assert.That(skipped).IsGreaterThan(0);
                _ = await Assert.That(execution.Switched).IsEqualTo(mutations.Length - skipped);
                _ = await Assert.That(execution.Rebuilt).IsEqualTo(0);
                _ = await Assert.That(timings.Emits).IsEqualTo(1);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ExecuteAsync_UnreachedMutants_HaveTheVerdictOfTheirOwnBuild()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-switched-unreached-");

        try
        {
            var (compilation, mutations) = await PrepareAsync(
                    directory.FullName,
                    "namespace Fixture; public static class Subject { public static readonly int Offset = 2 * 3; "
                        + "public static int F(int a) => a + Offset; public static int Unused(int a) => a - 1; }",
                    "namespace Fixture; public static class Probe { public static string Run() => \"\" + Subject.F(5); }"
                )
                .ConfigureAwait(false);
            var options = ParseOptions(directory.FullName);
            using var output = new StringWriter();
            using var execution = await SwitchedExecution
                .PrepareAsync(compilation, mutations, options, options.Timeout, output, new PhaseTimings())
                .ConfigureAwait(false);

            var differences = await CompareAsync(compilation, mutations, options, execution).ConfigureAwait(false);
            var unreached = new List<string>();

            foreach (var (mutation, tree) in mutations)
            {
                var result = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);

                if (result.Unreached)
                {
                    unreached.Add(mutation.Original.ToString());
                }
            }

            using (Assert.Multiple())
            {
                _ = await Assert.That(differences).IsEmpty();
                // Only Unused is never executed; the static initializer is.
                _ = await Assert.That(unreached).IsEquivalentTo(["a - 1", "a - 1", "a - 1", "a - 1", "1"]);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<List<string>> CompareAsync(
        CSharpCompilation compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> mutations,
        ExecutionCliOptions options,
        SwitchedExecution execution
    )
    {
        var differences = new System.Collections.Concurrent.ConcurrentBag<string>();

        await Parallel
            .ForEachAsync(
                mutations,
                new ParallelOptions { MaxDegreeOfParallelism = options.Workers },
                async (candidate, token) =>
                {
                    var (mutation, tree) = candidate;
                    var expected = await MutationExecutionEngine
                        .ExecuteViaTestHostAsync(
                            compilation,
                            mutation,
                            tree,
                            options.TestOutputDirectory,
                            ProductionFileName,
                            HostFileName,
                            options.Timeout,
                            cancellationToken: token
                        )
                        .ConfigureAwait(false);
                    var actual = await execution.ExecuteAsync(mutation, tree, token).ConfigureAwait(false);

                    if (expected.Verdict != actual.Verdict)
                    {
                        differences.Add(
                            $"{mutation.Location.GetLineSpan()} {mutation.DisplayName}: {expected.Verdict}"
                        );
                    }
                }
            )
            .ConfigureAwait(false);

        return [.. differences];
    }

    private static async Task<(
        CSharpCompilation Compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> Mutations
    )> PrepareAsync(string directory, string subject = SchemataFixture.Subject, string probe = SchemataFixture.Probe)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var tree = CSharpSyntaxTree.ParseText(subject, parseOptions, "Subject.cs");
        var compilation = CSharpCompilation.Create(
            "Fixture",
            [tree, CSharpSyntaxTree.ParseText(probe, parseOptions, "Probe.cs")],
            RuntimeReferences.Default,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var production = MutantAssemblyBuilder.TryEmit(compilation).AssemblyBytes!;
        await WriteOutputAsync(directory, production).ConfigureAwait(false);

        var root = await tree.GetRootAsync().ConfigureAwait(false);
        var mutations = MutantGenerator
            .CreateMutations(root, compilation.GetSemanticModel(tree), CancellationToken.None)
            .Select(mutation => (Mutation: mutation, Tree: (SyntaxTree)tree))
            .ToImmutableArray();

        return (compilation, mutations);
    }

    private static async Task WriteOutputAsync(string directory, byte[] production)
    {
        var host = CSharpCompilation.Create(
            "Host",
            [CSharpSyntaxTree.ParseText(Host)],
            RuntimeReferences.Default.Add(MetadataReference.CreateFromImage(production)),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication)
        );
        var context = new AssemblyLoadContext("expected", isCollectible: true);

        try
        {
            using var stream = new MemoryStream(production);
            var probe = context.LoadFromStream(stream).GetType("Fixture.Probe", throwOnError: true)!;
            var expected = (string)probe.GetMethod("Run")!.Invoke(null, null)!;
            await File.WriteAllTextAsync(Path.Combine(directory, "expected.txt"), expected).ConfigureAwait(false);
        }
        finally
        {
            context.Unload();
        }

        await File.WriteAllBytesAsync(Path.Combine(directory, ProductionFileName), production).ConfigureAwait(false);
        await File.WriteAllBytesAsync(
                Path.Combine(directory, HostFileName),
                MutantAssemblyBuilder.TryEmit(host).AssemblyBytes!
            )
            .ConfigureAwait(false);
        File.Copy(
            Path.ChangeExtension(typeof(SwitchedExecutionTests).Assembly.Location, ".runtimeconfig.json"),
            Path.Combine(directory, "Host.runtimeconfig.json")
        );
    }

    private static ExecutionCliOptions ParseOptions(string directory) =>
        ExecutionCliOptions.TryParse(
            [
                "--test-output",
                directory,
                "--production-dll",
                ProductionFileName,
                "--test-dll",
                HostFileName,
                "--source",
                Path.Combine(directory, ProductionFileName), // Only has to exist; nothing reads it here.
                "--timeout-seconds",
                "60",
            ],
            out var options,
            out var error
        )
            ? options
            : throw new InvalidOperationException($"Fixture options failed to parse: {error}");
}
