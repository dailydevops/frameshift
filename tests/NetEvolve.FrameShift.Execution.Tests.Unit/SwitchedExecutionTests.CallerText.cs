namespace NetEvolve.FrameShift.Execution.Tests.Unit;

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

    [Test]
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

        public static class Extensions
        {
            public static int Echo(this int key, [CallerArgumentExpression(nameof(key))] string text = "") =>
                {{keeps}} ? key : 999;

            extension(int key)
            {
                public int Shout([CallerArgumentExpression(nameof(key))] string text = "") =>
                    {{keeps}} ? key : 999;
            }
        }

        public static class Subject
        {
            public static int Call(int a) => {{expression}};
        }
        """;
}
