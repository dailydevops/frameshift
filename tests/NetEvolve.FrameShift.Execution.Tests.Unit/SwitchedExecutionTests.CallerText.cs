namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

public partial class SwitchedExecutionTests
{
    // The original never depends on the source text, so the run without an active mutant cannot see a changed
    // one: only the verdict of a mutant can.
    private const string OnlyOffTheOriginalPath = "key > 0 || text.StartsWith(\"a\")";

    // True for the original and for the own build of every mutant, false once the lines are joined.
    private const string OnlyWithItsLineBreak = "text.Contains('\\n')";

    // True for the original and for the own build of every mutant, false once the double spaces are collapsed.
    private const string OnlyWithItsSpacing = "text.Contains(\"  \")";

    // True for the original and for the own build of every mutant, false for the much longer switch around them.
    private const string OnlyAsShortAsItsSource = "key > 0 || text.Length < 20";

    // Calls found by their name alone, which capture the text of their receiver.
    private const string ForEach = "{ var s = 0; foreach (var v in new Each(a - 4)) s += v; return s; }";

    private const string AwaitForEach =
        "{ async System.Threading.Tasks.Task<int> Read() { var s = 0; "
        + "await foreach (var v in new Each(a - 4)) s += v; return s; } return Read().Result; }";

    [Test]
    [Arguments(ForEach, OnlyAsShortAsItsSource)]
    [Arguments(AwaitForEach, OnlyAsShortAsItsSource)]
    [Arguments("((int[])[.. new Each(a - 4)])[0]", OnlyAsShortAsItsSource)]
    [Arguments("(from v in new Source(a - 4) select v).V", OnlyAsShortAsItsSource)]
    [Arguments("{ foreach (var v in new Other(a - 4)) return v; return 0; }", OnlyAsShortAsItsSource)]
    [Arguments("((int[])[.. new Other(a - 4)])[0]", OnlyAsShortAsItsSource)]
    [Arguments(
        "new System.Func<int>(() => { foreach (var v in new Each(a  -  4)) return v; return 0; })() + a",
        OnlyWithItsSpacing
    )]
    [Arguments("((int[])[.. new Each(a  -  4)])[0] + a", OnlyWithItsSpacing)]
    [Arguments("(from v in new Source(a  -  4) select v).V + a", OnlyWithItsSpacing)]
    [Arguments("new Table()[a - 4]", OnlyOffTheOriginalPath)]
    [Arguments("((Table?)new Table())?[a - 4] ?? 0", OnlyOffTheOriginalPath)]
    [Arguments("new Table { [a - 4] = 0 }.Sum", OnlyOffTheOriginalPath)]
    [Arguments("new Log { a - 4 }.Sum", OnlyOffTheOriginalPath)]
    [Arguments("new Log { { a - 4, 0 } }.Sum", OnlyOffTheOriginalPath)]
    [Arguments("new Table()[a -\n4] + a", OnlyWithItsLineBreak)]
    [Arguments("new Log { a -\n4 }.Sum + a", OnlyWithItsLineBreak)]
    [Arguments("((Log)([a - 4])).Sum", OnlyOffTheOriginalPath)]
    [Arguments("((Log)([a -\n4])).Sum + a", OnlyWithItsLineBreak)]
    [Arguments("Handler.Read($\"{a - 4}\")", OnlyOffTheOriginalPath)]
    [Arguments("Handler.Read($\"{a -\n4}\") + a", OnlyWithItsLineBreak)]
    [Arguments("new Table()[a  -  4] + a", OnlyWithItsSpacing)]
    [Arguments("new Log { a  -  4 }.Sum + a", OnlyWithItsSpacing)]
    [Arguments("((Log)([a  -  4])).Sum + a", OnlyWithItsSpacing)]
    [Arguments("Handler.Read($\"{a  -  4}\") + a", OnlyWithItsSpacing)]
    [Arguments("(a - 4).Echo()", OnlyAsShortAsItsSource)]
    [Arguments("((int?)(a - 4))?.Echo() ?? 0", OnlyAsShortAsItsSource)]
    [Arguments("(a - 4).Shout()", OnlyAsShortAsItsSource)]
    public async Task ExecuteAsync_CallCapturingSourceText_HasTheVerdictOfItsOwnBuild(string expression, string keeps)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var directory = Directory.CreateTempSubdirectory("frameshift-switched-text-");

        try
        {
            var (compilation, mutations) = await PrepareAsync(
                    directory.FullName,
                    CallerTextSubject(expression, keeps),
                    "namespace Fixture; public static class Probe { public static string Run() => Subject.Call(5) < 100 ? \"low\" : \"high\"; }"
                )
                .ConfigureAwait(false);
            var options = ParseOptions(directory.FullName);
            using var output = new StringWriter();
            using var execution = await SwitchedExecution
                .PrepareAsync(compilation, mutations, options, options.Timeout, output, new PhaseTimings())
                .ConfigureAwait(false);

            var differences = await CompareAsync(compilation, mutations, options, execution).ConfigureAwait(false);

            using (Assert.Multiple())
            {
                // No warning: the mutants are still switched.
                _ = await Assert.That(output.ToString().TrimEnd()).IsEqualTo(NoSelection);
                _ = await Assert.That(execution.Switched).IsGreaterThan(0);
                _ = await Assert.That(differences).IsEmpty();
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string CallerTextSubject(string expression, string keeps) => $$"""
        #nullable enable
        namespace Fixture;

        using System.Collections;
        using System.Runtime.CompilerServices;

        public sealed class Table
        {
            public int Sum;

            public int this[int key, [CallerArgumentExpression(nameof(key))] string text = ""]
            {
                get => {{keeps}} ? key : 999;
                set => Sum = {{keeps}} ? this.Sum + key : 999;
            }
        }

        public sealed class Log : IEnumerable
        {
            public int Sum;

            public void Add(int key, [CallerArgumentExpression(nameof(key))] string text = "") =>
                Sum = {{keeps}} ? key : 999;

            public void Add(int key, int other, [CallerArgumentExpression(nameof(key))] string text = "") =>
                Sum = {{keeps}} ? key : 999;

            IEnumerator IEnumerable.GetEnumerator() => throw new System.NotSupportedException();
        }

        [InterpolatedStringHandler]
        public struct Handler
        {
            public int Sum;

            public Handler(int literalLength, int formattedCount) => Sum = 0;

            public void AppendFormatted(int key, [CallerArgumentExpression(nameof(key))] string text = "") =>
                Sum = {{keeps}} ? key : 999;

            public static int Read(Handler handler) => handler.Sum;
        }

        public struct Each
        {
            public int V;

            public Each(int v) => V = v;
        }

        public struct Other
        {
            public int V;

            public Other(int v) => V = v;
        }

        public sealed class Source
        {
            public int V;

            public Source(int v) => V = v;
        }

        public static class Extensions
        {
            public static System.Collections.Generic.IEnumerator<int> GetEnumerator(
                this Each each,
                [CallerArgumentExpression(nameof(each))] string text = ""
            )
            {
                var key = each.V;
                return new System.Collections.Generic.List<int> { {{keeps}} ? key : 999 }.GetEnumerator();
            }

            public static async System.Collections.Generic.IAsyncEnumerator<int> GetAsyncEnumerator(
                this Each each,
                [CallerArgumentExpression(nameof(each))] string text = ""
            )
            {
                var key = each.V;
                await System.Threading.Tasks.Task.Yield();
                yield return {{keeps}} ? key : 999;
            }

            public static Source Select(
                this Source source,
                System.Func<int, int> selector,
                [CallerArgumentExpression(nameof(source))] string text = ""
            )
            {
                var key = source.V;
                return new Source(selector({{keeps}} ? key : 999));
            }

            public static int Echo(this int key, [CallerArgumentExpression(nameof(key))] string text = "") =>
                {{keeps}} ? key : 999;

            extension(Other other)
            {
                public System.Collections.Generic.IEnumerator<int> GetEnumerator(
                    [CallerArgumentExpression(nameof(other))] string text = ""
                )
                {
                    var key = other.V;
                    return new System.Collections.Generic.List<int> { {{keeps}} ? key : 999 }.GetEnumerator();
                }
            }

            extension(int key)
            {
                public int Shout([CallerArgumentExpression(nameof(key))] string text = "") =>
                    {{keeps}} ? key : 999;
            }
        }

        public static class Subject
        {
            public static int Call(int a) {{(expression[0] == '{' ? expression : $"=> {expression};")}}
        }
        """;

    // No test of a verdict for these: with a parameter to capture into, the compiler no longer finds the method.
    [Test]
    [Arguments("static void Deconstruct(this Box box, out int x, out int y", "var (x, y) = new Box();", "CS8129")]
    [Arguments("static void Deconstruct(this Box box, out int x, out int y", "_ = new Box() is (1, 2);", "CS8129")]
    [Arguments("static TaskAwaiter GetAwaiter(this Box box", "await new Box();", "CS1986")]
    [Arguments("static ref int GetPinnableReference(this Box box", "fixed (int* p = new Box()) { }", "CS8385")]
    [Arguments(
        "static System.Threading.Tasks.ValueTask DisposeAsync(this Box box",
        "await using var box = new Box();",
        "CS8410"
    )]
    public async Task PatternBasedCall_WithACapturingParameter_DoesNotBind(string method, string use, string error)
    {
        var source = $$"""
            using System.Runtime.CompilerServices;

            public sealed class Box;

            public static class Extensions
            {
                public {{method}}, [CallerArgumentExpression("box")] string text = "") => throw null!;
            }

            public static class Subject
            {
                public static async unsafe System.Threading.Tasks.Task Use() { {{use}} }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "Fixture",
            [CSharpSyntaxTree.ParseText(source)],
            RuntimeReferences.Default,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        _ = await Assert.That(compilation.GetDiagnostics().Select(diagnostic => diagnostic.Id)).Contains(error);
    }
}
