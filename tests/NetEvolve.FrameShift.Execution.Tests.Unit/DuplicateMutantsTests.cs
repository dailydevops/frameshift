namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System.Collections.Immutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// Verifies which mutants <see cref="DuplicateMutants" /> accepts as the same program.
/// </summary>
public class DuplicateMutantsTests
{
    private const string Source = """
        namespace Fixture;

        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Linq.Expressions;
        using System.Runtime.CompilerServices;

        public struct Flag
        {
            public static bool operator !(Flag flag) => true;
            public static bool operator true(Flag flag) => true;
            public static bool operator false(Flag flag) => false;
        }

        public struct Switch
        {
            public static implicit operator bool(Switch value) => true;
        }

        public sealed class Indexed
        {
            public string this[int value, [CallerArgumentExpression(nameof(value))] string text = ""] => text;
        }

        public sealed class Texts : List<string>
        {
            public void Add(int value, [CallerArgumentExpression(nameof(value))] string text = "") => Add(text);
        }

        public class Base
        {
            public Base(int value, [CallerArgumentExpression(nameof(value))] string text = "") { }
        }

        public sealed class Derived(bool c) : Base(c ? 1 : 2);

        public static class Receivers
        {
            public static IEnumerator<string> GetEnumerator(
                this int value,
                [CallerArgumentExpression(nameof(value))] string text = ""
            ) => new List<string> { text }.GetEnumerator();

            public static string Echo(this int value, [CallerArgumentExpression(nameof(value))] string text = "") =>
                text;
        }

        public sealed class Subject
        {
            private static string Name(int value, [CallerArgumentExpression(nameof(value))] string text = "") => text;
            private static int Line([CallerLineNumber] int line = 0) => line;
            private static int Plus(int value) => value + 1;

            public int Plain(bool c) => c ? 1 : 2;
            public int Negated(bool c) => !c ? 1 : 2;
            public int Doubles(double a, double b) => a < b ? 1 : 2;
            public int Call(bool c) => Plus(c ? 1 : 2);
            public int MultiLine(bool c) => c
                ? Plus(1)
                : 2;

            public int UserNegation(Flag flag) => !flag ? 1 : 2;
            public int UserTrue(Flag flag) => flag ? 1 : 2;
            public int UserConversion(Switch value) => value ? 1 : 2;
            public Expression<Func<bool, int>> Tree() => c => c ? 1 : 2;
            public IQueryable<int> Query(IQueryable<bool> values) => from c in values select c ? 1 : 2;
            public string Captured(bool c) => Name(c ? 1 : 2);
            public string CapturedOuter(bool c) => Name(1 + Plus(c ? 1 : 2));
            public string Index(bool c) => new Indexed()[c ? 1 : 2];
            public string Receiver(bool c) => (c ? 1 : 2).Echo();
            public string ConditionalReceiver(bool c) => ((int?)(c ? 1 : 2))?.Echo()!;
            public Texts Initializer(bool c) => new Texts { { c ? 1 : 2 } };
            public Base Creation(bool c) => new Base(c ? 1 : 2);
            public string ForEach(bool c)
            {
                foreach (var value in c ? 1 : 2)
                {
                    return value;
                }

                return "";
            }

            public string[] Spread(bool c) => [.. c ? 1 : 2];
            public int Lines(bool c) => c
                ? Line()
                : 2;
        }
        """;

    [Test]
    [Arguments("Plain", "swap-branches,negate-condition,negate-condition")]
    [Arguments("Negated", "swap-branches,negate-condition,remove-negation")]
    [Arguments("Doubles", "swap-branches,negate-condition,negate-condition")]
    [Arguments("Call", "swap-branches,negate-condition,negate-condition")]
    [Arguments("MultiLine", "negate-condition,negate-condition")]
    [Arguments("UserNegation", "")]
    [Arguments("UserTrue", "")]
    [Arguments("UserConversion", "")]
    [Arguments("Tree", "")]
    [Arguments("Query", "")]
    [Arguments("Captured", "")]
    [Arguments("CapturedOuter", "")]
    [Arguments("Index", "")]
    [Arguments("Initializer", "")]
    [Arguments("Receiver", "")]
    [Arguments("ForEach", "")]
    [Arguments("Spread", "")]
    [Arguments("ConditionalReceiver", "")]
    [Arguments("Creation", "")]
    [Arguments("Derived", "")]
    [Arguments("Lines", "negate-condition,negate-condition")]
    public async Task Group_Member_GroupsOnlyProvablyIdenticalMutants(string member, string expected)
    {
        var (compilation, mutations) = await CompileAsync(Source, member).ConfigureAwait(false);

        var groups = DuplicateMutants.Group(compilation, mutations);

        using (Assert.Multiple())
        {
            _ = await Assert.That(mutations).IsNotEmpty();
            _ = await Assert
                .That(groups.SelectMany(group => group).Order())
                .IsEquivalentTo(Enumerable.Range(0, mutations.Length));
            _ = await Assert
                .That(
                    string.Join(
                        ',',
                        groups
                            .Where(group => group.Length > 1)
                            .SelectMany(group => group)
                            .Select(index => mutations[index].Mutation.OperatorId.Split('.')[1])
                    )
                )
                .IsEqualTo(expected);
        }
    }

    private const string CallerLines = """
        namespace Fixture;

        using System;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;

        public sealed class Lines
        {
            public int Select(Func<int, int> selector, [CallerLineNumber] int line = 0) => line;
        }

        public static class Extensions
        {
            public static IEnumerator<int> GetEnumerator(this Lines lines, [CallerLineNumber] int line = 0)
            {
                yield return line;
            }
        }

        public static class Subject
        {
            private static int Line([CallerLineNumber] int line = 0) => line;

            public static int Call(bool c) => c
                ? Line()
                : 0;
            public static int Query(bool c) => c
                ? (from x in new Lines() select x)
                : 0;
            public static int Spread(bool c) => c
                ? ((int[])[.. new Lines()])[0]
                : 0;
            public static int Loop(bool c) => c
                ? new Func<int>(() => { foreach (var x in new Lines()) return x; return 0; })()
                : 0;
        }
        """;

    [Test]
    [Arguments("Call")]
    [Arguments("Query")]
    [Arguments("Spread")]
    [Arguments("Loop")]
    public async Task Group_MultiLineCallerLine_GroupsOnlyMutantsWithTheSameBehavior(string member)
    {
        var (compilation, mutations) = await CompileAsync(CallerLines, member).ConfigureAwait(false);
        var results = mutations.Select(entry => Run(compilation, entry, member)).ToList();
        var groups = DuplicateMutants.Group(compilation, mutations);

        using (Assert.Multiple())
        {
            // The mutants are no identical programs: swapping the branches moves the call.
            _ = await Assert.That(results.Distinct(StringComparer.Ordinal).Count()).IsGreaterThan(1);

            foreach (var group in groups)
            {
                _ = await Assert
                    .That(group.Select(index => results[index]).Distinct(StringComparer.Ordinal).Count())
                    .IsEqualTo(1);
            }

            _ = await Assert.That(groups.Count(group => group.Length > 1)).IsEqualTo(1);
        }
    }

    private static async Task<(
        CSharpCompilation Compilation,
        ImmutableArray<(Mutation Mutation, SyntaxTree Tree)> Mutations
    )> CompileAsync(string source, string member)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: "Subject.cs");
        var compilation = CSharpCompilation.Create(
            "Fixture",
            [tree],
            RuntimeReferences.Default,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var root = await tree.GetRootAsync().ConfigureAwait(false);
        var mutations = MutantGenerator
            .CreateMutations(root, compilation.GetSemanticModel(tree), CancellationToken.None)
            .Select(mutation => (Mutation: mutation, Tree: tree))
            .Where(entry => IsIn(entry.Mutation, member))
            .ToImmutableArray<(Mutation Mutation, SyntaxTree Tree)>();

        _ = await Assert
            .That(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
            .IsEmpty();

        return (compilation, mutations);
    }

    // What the member returns for both conditions when the mutant is built on its own.
    private static string Run(Compilation compilation, (Mutation Mutation, SyntaxTree Tree) mutant, string member)
    {
        var bytes = MutantAssemblyBuilder.TryEmit(compilation, mutant.Mutation, mutant.Tree).AssemblyBytes;

        if (bytes is null)
        {
            return "build failed";
        }

        var context = new AssemblyLoadContext("duplicates", isCollectible: true);

        try
        {
            using var stream = new MemoryStream(bytes);
            var method = context
                .LoadFromStream(stream)
                .GetType("Fixture.Subject", throwOnError: true)!
                .GetMethod(member)!;

            return $"{method.Invoke(null, [true])},{method.Invoke(null, [false])}";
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

    // Whether the mutation lies in the method or type of that name.
    private static bool IsIn(Mutation mutation, string name) =>
        mutation
            .Original.Ancestors()
            .Any(node =>
                node is Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax method
                    && string.Equals(method.Identifier.Text, name, StringComparison.Ordinal)
                || node is Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax type
                    && string.Equals(type.Identifier.Text, name, StringComparison.Ordinal)
            );
}
