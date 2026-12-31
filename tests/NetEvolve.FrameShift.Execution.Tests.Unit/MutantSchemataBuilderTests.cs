namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Execution;
using NetEvolve.FrameShift.Mutations;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// Compares the single schemata assembly of <see cref="MutantSchemataBuilder" /> against the original and
/// against the per-mutant build of every mutant it includes, by really executing all of them.
/// </summary>
// Alone, not only one at a time: Run sets the variable of the active mutant in this process, and every test host
// that another test starts meanwhile inherits it.
[NotInParallel]
public class MutantSchemataBuilderTests
{
    private static readonly Lazy<Fixture> _fixture = new Lazy<Fixture>(() => Build(SchemataFixture.Subject));

    [Test]
    public async Task Build_WithoutActiveMutant_BehavesLikeTheOriginal()
    {
        var fixture = _fixture.Value;
        var original = MutantAssemblyBuilder.TryEmit(fixture.Compilation).AssemblyBytes!;

        _ = await Assert.That(Run(fixture.Result.AssemblyBytes!, 0)).IsEqualTo(Run(original, 0));
    }

    [Test]
    public async Task Build_Assembly_HasTheOptimizationLevelOfThePerMutantBuild()
    {
        var fixture = _fixture.Value;
        var original = MutantAssemblyBuilder.TryEmit(fixture.Compilation).AssemblyBytes!;

        _ = await Assert.That(JitOptimizerDisabled(fixture.Result.AssemblyBytes!)).IsTrue();
        _ = await Assert.That(JitOptimizerDisabled(original)).IsTrue();
    }

    [Test]
    public async Task Build_EveryIncludedMutant_BehavesLikeItsPerMutantBuild()
    {
        var fixture = _fixture.Value;
        var differences = new List<string>();

        foreach (var mutant in fixture.Result.Included)
        {
            var single = MutantAssemblyBuilder.TryEmit(fixture.Compilation, mutant.Mutation, mutant.Tree);
            var expected = single.Success ? Run(single.AssemblyBytes!, 0) : "build failed";
            var actual = Run(fixture.Result.AssemblyBytes!, mutant.Id);

            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                differences.Add($"{Describe(mutant.Mutation)}: {expected} <> {actual}");
            }
        }

        _ = await Assert.That(differences).IsEmpty();
        _ = await Assert.That(fixture.Result.Included.Length).IsGreaterThan(fixture.Mutations.Length / 2);
    }

    [Test]
    public async Task Activate_EveryIncludedMutant_IsActiveWithoutTheVariable()
    {
        var fixture = _fixture.Value;
        var bytes = fixture.Result.AssemblyBytes!;
        var differences = fixture
            .Result.Included.Where(mutant =>
                !string.Equals(
                    RunWithoutVariable(MutantSchemataBuilder.Activate(bytes, mutant.Id)),
                    Run(bytes, mutant.Id),
                    StringComparison.Ordinal
                )
            )
            .Select(mutant => Describe(mutant.Mutation));

        _ = await Assert.That(differences).IsEmpty();
    }

    [Test]
    public async Task Activate_AssemblyWithoutASwitch_Throws() =>
        _ = await Assert.That(() => MutantSchemataBuilder.Activate([1, 2, 3], 1)).Throws<InvalidOperationException>();

    [Test]
    public async Task Build_EveryMutation_IsEitherIncludedOrExcluded()
    {
        var fixture = _fixture.Value;
        var returned = fixture
            .Result.Included.Select(mutant => mutant.Mutation)
            .Concat(fixture.Result.Excluded.Select(mutant => mutant.Mutation))
            .ToList();

        _ = await Assert.That(returned.Count).IsEqualTo(fixture.Mutations.Length);
        _ = await Assert
            .That(
                returned
                    .ToHashSet(ReferenceEqualityComparer.Instance)
                    .SetEquals(fixture.Mutations.Select(m => m.Mutation))
            )
            .IsTrue();
        _ = await Assert
            .That(fixture.Result.Included.Select(mutant => mutant.Id).Distinct().Count())
            .IsEqualTo(fixture.Result.Included.Length);
    }

    [Test]
    public async Task Build_FixtureCoversEveryOperatorFamily()
    {
        var covered = _fixture.Value.Mutations.Select(mutant => mutant.Mutation.Kind).ToList();
        var missing = Enum.GetValues<MutationKind>().Where(kind => !covered.Contains(kind)).ToList();

        _ = await Assert.That(missing).IsEmpty();
    }

    [Test]
    [Arguments("public static int Nested(", true)]
    [Arguments("public static readonly int StaticSum", true)]
    [Arguments("static Subject() =>", true)]
    [Arguments("public static int Lambdas(", true)]
    [Arguments("public static ref int Slot(", true)]
    [Arguments("public const int Limit", false)]
    [Arguments("case 1 + 1:", false)]
    [Arguments("public static string ConstantOverload()", false)]
    [Arguments("Expression<Func<int, int>> tree", false)]
    [Arguments("public static int Query(", false)]
    [Arguments("public static int Marked(", false)]
    [Arguments("public static int Disposed(", false)]
    [Arguments("public static string RawCaller(", false)]
    public async Task Build_MutantsOfLine_AreIncludedOrExcluded(string marker, bool included)
    {
        var fixture = _fixture.Value;
        var line = LineOf(SchemataFixture.Subject, marker);
        bool OnLine(SchemataMutant mutant) =>
            mutant.Mutation.Location.GetLineSpan().StartLinePosition.Line == line
            && (
                included
                || !string.Equals(mutant.Mutation.Original.ToString(), "tree.Body.ToString()", StringComparison.Ordinal)
            );

        var inSchemata = fixture.Result.Included.Count(OnLine);
        var outside = fixture.Result.Excluded.Count(OnLine);

        _ = await Assert.That(included ? inSchemata : outside).IsGreaterThan(0);
    }

    // These mutants used to be built on their own. Build_EveryIncludedMutant_BehavesLikeItsPerMutantBuild and
    // Activate_EveryIncludedMutant compare their behavior with their own build.
    [Test]
    [Arguments("public static string Raw(", "c ? a : b => c ? b : a", "")]
    [Arguments("public static string RawHoles(", "c ? a : b => c ? b : a", "{{a + 1,4}}")]
    [Arguments("public static string Branches(", "c ? a : b => c ? b : a", "two")]
    [Arguments("public static int Collections(", "[ ... ] => []", "a + 1")]
    [Arguments("public static int Chains(", "a ?? b => b", "?.Trim()")]
    [Arguments("new[] { a, -a }.ToList()", "", "out var")]
    [Arguments("return sum + (new object[]", "+ => -", "is int n")]
    [Arguments("public static int Tuples(", "c ? a : b => c ? b : a", "(1, \"x\")")]
    public async Task Build_FormerlySeparateMutant_IsSwitched(string marker, string name, string original)
    {
        var line = LineOf(SchemataFixture.Subject, marker);
        var switched = _fixture.Value.Result.Included.Where(mutant =>
            mutant.Mutation.Location.GetLineSpan().StartLinePosition.Line == line
            && mutant.Mutation.DisplayName.Contains(name, StringComparison.Ordinal)
            && mutant.Mutation.Original.ToString().Contains(original, StringComparison.Ordinal)
        );

        _ = await Assert.That(switched).IsNotEmpty();
    }

    [Test]
    // The typed argument would pick the generic overload.
    [Arguments(
        "static int Pick(IEnumerable<int> v, long n) => 1; static int Pick<T>(T v, int n) => 2; static int M(int a) => Pick([a], 1);",
        "[ ... ] => []"
    )]
    [Arguments("static int M(bool a) => (a ? \"\"\"\n    x\n    \"\"\"u8 : default).Length;", "c ? a : b => c ? b : a")]
    [Arguments("static string M(bool a, int b) => a ? $@\"one\n{b}\" : \"\";", "c ? a : b => c ? b : a")]
    [Arguments("static int M(string s) { if (int.TryParse(s, out var n) && n > 0) return n; return 0; }", "&& => ||")]
    [Arguments(
        "struct S { public int V; public int Next() => ++V; } static S _a, _b; static int M(bool c) => (c ? ref _a : ref _b).Next();",
        "c ? a : b => c ? b : a"
    )]
    // Folded to _a, the mutant would change that field.
    [Arguments(
        "struct S { public int V; public int Next() => ++V; } static S _a, _b; static int M(bool c) => (c ? _a : _b).Next();",
        "c ? a : b => true ? a : b"
    )]
    public async Task Build_MutantThatCannotBeProvenEqual_StaysSeparate(string members, string name)
    {
        var fixture = Build(
            $"namespace Fixture; using System; using System.Collections.Generic; public static class Subject {{ {members} }}"
        );

        _ = await Assert.That(fixture.Result.Excluded.Select(mutant => mutant.Mutation.DisplayName)).Contains(name);
        _ = await Assert
            .That(fixture.Result.Included.Select(mutant => mutant.Mutation.DisplayName))
            .DoesNotContain(name);
    }

    [Test]
    public async Task Build_NestedMutations_AreAllIncluded()
    {
        var line = LineOf(SchemataFixture.Subject, "public static int Nested(");
        var excluded = _fixture.Value.Result.Excluded.Where(mutant =>
            mutant.Mutation.Location.GetLineSpan().StartLinePosition.Line == line
        );

        _ = await Assert.That(excluded.Select(mutant => Describe(mutant.Mutation))).IsEmpty();
    }

    [Test]
    public async Task Build_ErrorAtAMutant_RemovesOnlyThatMutant()
    {
        // A conditional expression is no statement, so the incrementor only fails in the schemata build.
        var fixture = Build(
            """
            namespace Fixture;
            public static class Subject
            {
                public static int Sum(int n) { var r = 0; for (var i = 0; i < n; i++) r += i; return r; }
            }
            """
        );

        _ = await Assert.That(fixture.Result.AssemblyBytes).IsNotNull();
        _ = await Assert.That(fixture.Result.Excluded.Select(m => m.Mutation.Kind)).Contains(MutationKind.Increment);
        _ = await Assert.That(fixture.Result.Included).IsNotEmpty();
    }

    [Test]
    public async Task Build_UnattributableError_ExcludesTheWholeFile()
    {
        // Wrapping the constant condition loses the definite assignment of x, reported at its later use.
        var fixture = Build(
            """
            namespace Fixture;
            public static class Subject
            {
                public static int Assigned() { int x; _ = 1 > 0 ? (x = 1) : 0; return x; }
            }
            """,
            "namespace Fixture; public static class Other { public static int Add(int a) => a + 2; }"
        );

        var included = fixture
            .Result.Included.Select(m => Path.GetFileName(m.Tree.FilePath))
            .Distinct(StringComparer.Ordinal);

        _ = await Assert.That(fixture.Result.AssemblyBytes).IsNotNull();
        _ = await Assert.That(included).IsEquivalentTo(["Other.cs"]);
    }

    [Test]
    public async Task Build_CompilationThatNeverCompiles_TerminatesWithoutAnAssembly()
    {
        var fixture = Build("public static class Subject { public static int F(int a) => a + missing; }");

        _ = await Assert.That(fixture.Result.AssemblyBytes).IsNull();
        _ = await Assert.That(fixture.Result.Included).IsEmpty();
        _ = await Assert.That(fixture.Result.Excluded.Length).IsEqualTo(fixture.Mutations.Length);
    }

    private static bool JitOptimizerDisabled(byte[] assemblyBytes)
    {
        var context = new AssemblyLoadContext("optimization", isCollectible: true);

        try
        {
            using var stream = new MemoryStream(assemblyBytes);

            return context
                .LoadFromStream(stream)
                .GetCustomAttributes(typeof(System.Diagnostics.DebuggableAttribute), inherit: false)
                .Cast<System.Diagnostics.DebuggableAttribute>()
                .Single()
                .IsJITOptimizerDisabled;
        }
        finally
        {
            context.Unload();
        }
    }

    private static string RunWithoutVariable(byte[] assemblyBytes)
    {
        var context = new AssemblyLoadContext("schemata", isCollectible: true);

        try
        {
            using var stream = new MemoryStream(assemblyBytes);
            var probe = context.LoadFromStream(stream).GetType("Fixture.Probe", throwOnError: true)!;

            return (string)probe.GetMethod("Run")!.Invoke(null, null)!;
        }
        catch (System.Reflection.TargetInvocationException exception)
        {
            return exception.InnerException!.GetType().Name;
        }
        finally
        {
            context.Unload();
        }
    }

    private static Fixture Build(string subject, string? other = null)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(subject, parseOptions, "Subject.cs") };
        var probe = string.Equals(subject, SchemataFixture.Subject, StringComparison.Ordinal);

        if (other is not null)
        {
            trees.Add(CSharpSyntaxTree.ParseText(other, parseOptions, "Other.cs"));
        }

        var compilation = CSharpCompilation.Create(
            "Fixture",
            probe ? [.. trees, CSharpSyntaxTree.ParseText(SchemataFixture.Probe, parseOptions, "Probe.cs")] : trees,
            RuntimeReferences.Default,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var mutations = trees
            .SelectMany(tree =>
                MutantGenerator
                    .CreateMutations(tree.GetRoot(), compilation.GetSemanticModel(tree), CancellationToken.None)
                    .Select(mutation => (Mutation: mutation, Tree: tree))
            )
            .ToImmutableArray();

        return new Fixture(compilation, mutations, MutantSchemataBuilder.Build(compilation, mutations));
    }

    private static string Run(byte[] assemblyBytes, int activeMutant)
    {
        var context = new AssemblyLoadContext("schemata", isCollectible: true);
        Environment.SetEnvironmentVariable(
            MutantSchemataBuilder.EnvironmentVariableName,
            activeMutant.ToString(CultureInfo.InvariantCulture)
        );

        try
        {
            using var stream = new MemoryStream(assemblyBytes);
            var probe = context.LoadFromStream(stream).GetType("Fixture.Probe", throwOnError: true)!;

            return (string)probe.GetMethod("Run")!.Invoke(null, null)!;
        }
        catch (System.Reflection.TargetInvocationException exception)
        {
            return exception.InnerException!.GetType().Name;
        }
        finally
        {
            Environment.SetEnvironmentVariable(MutantSchemataBuilder.EnvironmentVariableName, null);
            context.Unload();
        }
    }

    private static int LineOf(string source, string marker) =>
        source[..source.IndexOf(marker, StringComparison.Ordinal)].Count(character => character == '\n');

    private static string Describe(Mutation mutation) =>
        $"{mutation.OperatorId} line {mutation.Location.GetLineSpan().StartLinePosition.Line + 1} "
        + $"'{mutation.Original}' {mutation.DisplayName}";

    private sealed record Fixture(
        CSharpCompilation Compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> Mutations,
        MutantSchemataResult Result
    );
}
