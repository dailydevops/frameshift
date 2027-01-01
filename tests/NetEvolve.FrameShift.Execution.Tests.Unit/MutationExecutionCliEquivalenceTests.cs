namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// Verifies which mutants <see cref="MutationExecutionCli.RunAsync" /> reports without running a test
/// host, and that doing so changes neither a verdict nor the score.
/// </summary>
public class MutationExecutionCliEquivalenceTests
{
    private const string ProductionSource = """
        namespace Fixture;

        public sealed class Calculator
        {
            public int Zero() => 0 + 0;

            public int Absolute() => System.Math.Abs(0 + 0);

            public int One()
            {
                return 1;
                var unused = 2;
                return unused;
            }

            public override string ToString() => "calculator";
        }
        """;

    // Every test host run creates a file of its own in the log directory, which makes the number of runs
    // observable. One shared file would not do: Windows refuses a second writer while mutants run in parallel.
    private const string TestHostSource = """
        System.IO.File.WriteAllText(System.IO.Path.Combine(@"{RunLog}", System.Guid.NewGuid().ToString("N")), "");

        var calculator = new Fixture.Calculator();
        var passed = calculator.Zero() == 0
            && calculator.Absolute() == 0
            && calculator.One() == 1
            && calculator.ToString() == "calculator";

        return passed ? 0 : 1;
        """;

    private const string ConditionalSource = """
        namespace Fixture;

        public static class Choice
        {
            public static int Max(int a, int b) => a > b ? a : b;

            public static int Pick(bool first) => !first ? 2 : 1;
        }
        """;

    private const string ConditionalHostSource = """
        System.IO.File.WriteAllText(System.IO.Path.Combine(@"{RunLog}", System.Guid.NewGuid().ToString("N")), "");

        var passed = Fixture.Choice.Max(1, 2) == 2
            && Fixture.Choice.Max(2, 1) == 2
            && Fixture.Choice.Pick(true) == 1;

        return passed ? 0 : 1;
        """;

    private const string CapturedSource = """
        namespace Fixture;

        using System.Collections;
        using System.Runtime.CompilerServices;

        public sealed class Log : IEnumerable
        {
            public string Text = "";

            public void Add(int key, [CallerArgumentExpression(nameof(key))] string text = "") => Text = text;

            IEnumerator IEnumerable.GetEnumerator() => throw new System.NotSupportedException();
        }

        [InterpolatedStringHandler]
        public struct Handler
        {
            public string Text;

            public Handler(int literalLength, int formattedCount) => Text = "";

            public void AppendFormatted(int key, [CallerArgumentExpression(nameof(key))] string text = "") =>
                Text = text;
        }

        public static class Receivers
        {
            public static string Echo(this int value, [CallerArgumentExpression(nameof(value))] string text = "") =>
                text;

            public static System.Collections.Generic.IEnumerator<string> GetEnumerator(
                this int value,
                [CallerArgumentExpression(nameof(value))] string text = ""
            ) => new System.Collections.Generic.List<string> { text }.GetEnumerator();

            public static async System.Collections.Generic.IAsyncEnumerator<string> GetAsyncEnumerator(
                this int value,
                [CallerArgumentExpression(nameof(value))] string text = ""
            )
            {
                await System.Threading.Tasks.Task.Yield();
                yield return text;
            }

            public static string Select(
                this int value,
                System.Func<int, int> selector,
                [CallerArgumentExpression(nameof(value))] string text = ""
            ) => text;

            public static string Select(
                this long value,
                System.Func<long, int> selector,
                [CallerArgumentExpression(nameof(selector))] string text = ""
            ) => text;

            extension(int number)
            {
                public string Shout([CallerArgumentExpression(nameof(number))] string text = "") => text;
            }
        }

        public static class Captured
        {
            private static string Read(Handler handler) => handler.Text;

            public static string Initializer() => new Log { 0 + 0 }.Text;

            public static string Collection() => ((Log)([0 + 0])).Text;

            public static string Interpolation() => Read($"{0 + 0}");

            public static string Receiver() => (0 + 0).Echo();

            public static string ConditionalReceiver() => ((int?)(0 + 0))?.Echo()!;

            public static string ExtensionBlockReceiver() => (0 + 0).Shout();

            public static string ForEach()
            {
                foreach (var text in 0 + 0)
                {
                    return text;
                }

                return "";
            }

            public static string AwaitForEach() => AwaitForEachAsync().Result;

            private static async System.Threading.Tasks.Task<string> AwaitForEachAsync()
            {
                await foreach (var text in 0 + 0)
                {
                    return text;
                }

                return "";
            }

            public static string Spread() => ((string[])[.. 0 + 0])[0];

            public static string QueryReceiver() => from value in 0 + 0 select value;

            public static string QueryArgument() => from value in 1L select 0 + 0;
        }
        """;

    private const string CapturedHostSource = """
        System.IO.File.WriteAllText(System.IO.Path.Combine(@"{RunLog}", System.Guid.NewGuid().ToString("N")), "");

        var passed = Fixture.Captured.Initializer() == "0 + 0"
            && Fixture.Captured.Collection() == "0 + 0"
            && Fixture.Captured.Interpolation() == "0 + 0"
            && Fixture.Captured.Receiver() == "0 + 0"
            && Fixture.Captured.ConditionalReceiver() == "(int?)(0 + 0)"
            && Fixture.Captured.ExtensionBlockReceiver() == "0 + 0"
            && Fixture.Captured.ForEach() == "0 + 0"
            && Fixture.Captured.AwaitForEach() == "0 + 0"
            && Fixture.Captured.Spread() == "0 + 0"
            && Fixture.Captured.QueryReceiver() == "from value in 0 + 0"
            && Fixture.Captured.QueryArgument() == "0 + 0";

        return passed ? 0 : 1;
        """;

    private const string MultiLineSource = """
        namespace Fixture;

        public static class Lines
        {
            public static void Unreached()
            {
                return;
                System.Console.WriteLine(
                    "never"
                );
            }

            public static int Below() => Here();

            private static int Here([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => line;
        }
        """;

    private const string MultiLineHostSource = """
        System.IO.File.WriteAllText(System.IO.Path.Combine(@"{RunLog}", System.Guid.NewGuid().ToString("N")), "");

        return Fixture.Lines.Below() == 13 ? 0 : 1;
        """;

    private const string ProductionAssemblyFileName = "Production.dll";
    private const string TestHostAssemblyFileName = "TestHost.dll";
    private const string SkippedMarker = "-> Survived (not executed: ";
    private const string FoldingReason = "the mutated expression folds to the same constant";
    private const string UnreachableReason = "the mutated statement is already unreachable";
    private static readonly TimeSpan MutantTimeout = TimeSpan.FromSeconds(30);

    [Test]
    public async Task RunAsync_ProvablyEquivalentMutants_StartNoTestHostAndPrintTheReason()
    {
        using var fixture = await Fixture.CreateAsync().ConfigureAwait(false);

        var (score, lines) = await fixture.RunCliAsync().ConfigureAwait(false);

        var skipped = lines.Where(line => line.Contains(SkippedMarker, StringComparison.Ordinal)).ToArray();
        var runs = Directory.GetFiles(fixture.RunLog).Length;

        using (Assert.Multiple())
        {
            _ = await Assert.That(skipped.Any(line => line.Contains(FoldingReason, StringComparison.Ordinal))).IsTrue();
            _ = await Assert
                .That(skipped.Any(line => line.Contains(UnreachableReason, StringComparison.Ordinal)))
                .IsTrue();
            var unchanged = lines.Count(line =>
                line.TrimEnd().EndsWith("(never changed a value)", StringComparison.Ordinal)
            );

            // The baseline, the run without an active mutant, and every mutant that compiled and was not skipped.
            _ = await Assert
                .That(runs)
                .IsEqualTo(2 + score.Results.Length - score.BuildFailed - skipped.Length - unchanged);
        }
    }

    [Test]
    public async Task RunAsync_TrivialButObservableMutants_AreExecuted()
    {
        using var fixture = await Fixture.CreateAsync().ConfigureAwait(false);

        var (score, lines) = await fixture.RunCliAsync().ConfigureAwait(false);

        var toStringResult = score.Results.First(result => GetLine(result) == GetLineOf("ToString"));
        var argumentLines = lines.Where(line => line.Contains("'+ => -' -> ", StringComparison.Ordinal)).ToArray();

        using (Assert.Multiple())
        {
            // The classifier calls every ToString mutant trivial, yet a test kills it.
            _ = await Assert.That(toStringResult.Verdict).IsEqualTo(MutantVerdict.Killed);
            // A folded argument can still differ through [CallerArgumentExpression].
            _ = await Assert.That(argumentLines.Length).IsEqualTo(2);
            _ = await Assert
                .That(argumentLines.Count(line => line.Contains(SkippedMarker, StringComparison.Ordinal)))
                .IsEqualTo(1);
        }
    }

    [Test]
    public async Task RunAsync_Score_EqualsARunThatExecutesEveryMutant()
    {
        using var fixture = await Fixture.CreateAsync().ConfigureAwait(false);

        var (score, _) = await fixture.RunCliAsync().ConfigureAwait(false);
        var executed = await fixture.ExecuteEveryMutantAsync().ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert
                .That(score.Results.Select(result => result.Verdict))
                .IsEquivalentTo(executed.Results.Select(result => result.Verdict));
            _ = await Assert.That(score.Score).IsEqualTo(executed.Score);
        }
    }

    [Test]
    public async Task ExecuteViaTestHostAsync_EquivalentMutantThatDoesNotCompile_IsStillBuildFailed()
    {
        var tree = CSharpSyntaxTree.ParseText(ProductionSource, path: "Calculator.cs");
        var literal = (await tree.GetRootAsync().ConfigureAwait(false))
            .DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>()
            .First();
        var mutation = new Mutation(
            MutationKind.NumericLiteral,
            "test.unbound-replacement",
            "0 => Unbound",
            literal,
            SyntaxFactory.IdentifierName("Unbound")
        );

        var result = await MutationExecutionEngine
            .ExecuteViaTestHostAsync(
                CreateCompilation(tree),
                mutation,
                tree,
                Path.GetTempPath(),
                ProductionAssemblyFileName,
                TestHostAssemblyFileName,
                MutantTimeout,
                equivalenceReason: FoldingReason
            )
            .ConfigureAwait(false);

        _ = await Assert.That(result.Verdict).IsEqualTo(MutantVerdict.BuildFailed);
    }

    [Test]
    public async Task RunAsync_IdenticalMutantsOfAConditional_AreExecutedOnceAndKeepTheirOwnReportEntry()
    {
        using var fixture = await Fixture.CreateAsync(ConditionalSource, ConditionalHostSource).ConfigureAwait(false);

        var (score, lines) = await fixture.RunCliAsync().ConfigureAwait(false);
        var executed = await fixture.ExecuteEveryMutantAsync().ConfigureAwait(false);
        var runs = Directory.GetFiles(fixture.RunLog).Length;

        var copies = score.Results.Count(result => result.DuplicateOf is not null);
        var skipped = score.Results.Count(result =>
            result.DuplicateOf is null && (result.Unchanged || result.Unreached || result.EquivalenceReason is not null)
        );

        using (Assert.Multiple())
        {
            // Per conditional: swapped branches and two negated conditions.
            _ = await Assert.That(copies).IsEqualTo(4);
            _ = await Assert
                .That(lines.Count(line => line.Contains("(same program as ", StringComparison.Ordinal)))
                .IsEqualTo(copies);
            // The baseline, the run without an active mutant, one per remaining mutant, and the runs of the
            // comparison, which executes every mutant that compiles.
            _ = await Assert
                .That(runs)
                .IsEqualTo(
                    2
                        + score.Results.Length
                        - score.BuildFailed
                        - copies
                        - skipped
                        + executed.Results.Length
                        - executed.BuildFailed
                );
            _ = await Assert.That(score.Results.Select(Describe)).IsEquivalentTo(executed.Results.Select(Describe));
            _ = await Assert.That(score.Score).IsEqualTo(executed.Score);
        }
    }

    [Test]
    public async Task RunAsync_SameConstantCapturedAsText_HasTheVerdictOfARunThatExecutesEveryMutant()
    {
        using var fixture = await Fixture.CreateAsync(CapturedSource, CapturedHostSource).ConfigureAwait(false);

        var (score, _) = await fixture.RunCliAsync().ConfigureAwait(false);
        var executed = await fixture.ExecuteEveryMutantAsync().ConfigureAwait(false);

        _ = await Assert.That(score.Results.Select(Describe)).IsEquivalentTo(executed.Results.Select(Describe));
    }

    [Test]
    public async Task RunAsync_UnreachableRemovalThatMovesLines_IsExecutedAndKilled()
    {
        using var fixture = await Fixture.CreateAsync(MultiLineSource, MultiLineHostSource).ConfigureAwait(false);

        var (score, _) = await fixture.RunCliAsync().ConfigureAwait(false);

        var removal = score.Results.Single(result =>
            result.Mutation.OperatorId.StartsWith("statement-removal", StringComparison.Ordinal)
            && result.Mutation.Original.ToString().Contains("never", StringComparison.Ordinal)
        );

        using (Assert.Multiple())
        {
            _ = await Assert.That(removal.EquivalenceReason).IsNull();
            _ = await Assert.That(removal.Verdict).IsEqualTo(MutantVerdict.Killed);
        }
    }

    private static string Describe(MutantExecutionResult result) =>
        $"{GetLine(result)} {result.Mutation.OperatorId} {result.Verdict}";

    private static int GetLine(MutantExecutionResult result) =>
        result.Mutation.Location.GetLineSpan().StartLinePosition.Line;

    private static int GetLineOf(string text) =>
        Array.FindIndex(ProductionSource.Split('\n'), line => line.Contains(text, StringComparison.Ordinal));

    private static CSharpCompilation CreateCompilation(SyntaxTree tree) =>
        CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(ProductionAssemblyFileName),
            [tree],
            RuntimeReferences.Default,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

    private static byte[] Emit(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var emitResult = compilation.Emit(stream);

        return emitResult.Success
            ? stream.ToArray()
            : throw new InvalidOperationException(
                "Fixture failed to compile: " + string.Join("; ", emitResult.Diagnostics)
            );
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("frameshift-cli-equivalence-");

        private string SourcePath => Path.Combine(_directory.FullName, "Calculator.cs");

        public string RunLog => Path.Combine(_directory.FullName, "runs");

        private string _source = ProductionSource;
        private string _host = TestHostSource;

        public static async Task<Fixture> CreateAsync(string source = ProductionSource, string host = TestHostSource)
        {
            var fixture = new Fixture { _source = source, _host = host };
            await fixture.WriteAsync().ConfigureAwait(false);

            return fixture;
        }

        public async Task<(MutationScore Score, string[] Lines)> RunCliAsync()
        {
            var parsed = ExecutionCliOptions.TryParse(
                [
                    "--test-output",
                    _directory.FullName,
                    "--production-dll",
                    ProductionAssemblyFileName,
                    "--test-dll",
                    TestHostAssemblyFileName,
                    "--source",
                    SourcePath,
                ],
                out var options,
                out var error
            );

            if (!parsed)
            {
                throw new InvalidOperationException($"Fixture options failed to parse: {error}");
            }

            using var output = new StringWriter();
            var score = await MutationExecutionCli.RunAsync(options!, output).ConfigureAwait(false);

            return (score!, output.ToString().Split('\n'));
        }

        public async Task<MutationScore> ExecuteEveryMutantAsync()
        {
            var tree = CSharpSyntaxTree.ParseText(_source, path: SourcePath);
            var compilation = CreateCompilation(tree);
            var mutations = MutantGenerator.CreateMutations(
                (await tree.GetRootAsync().ConfigureAwait(false)),
                compilation.GetSemanticModel(tree),
                CancellationToken.None
            );

            var results = new List<MutantExecutionResult>();

            foreach (var mutation in mutations)
            {
                results.Add(
                    await MutationExecutionEngine
                        .ExecuteViaTestHostAsync(
                            compilation,
                            mutation,
                            tree,
                            _directory.FullName,
                            ProductionAssemblyFileName,
                            TestHostAssemblyFileName,
                            MutantTimeout
                        )
                        .ConfigureAwait(false)
                );
            }

            return MutationScore.FromResults(results);
        }

        public void Dispose() => _directory.Delete(recursive: true);

        private async Task WriteAsync()
        {
            _ = Directory.CreateDirectory(RunLog);
            await File.WriteAllTextAsync(SourcePath, _source).ConfigureAwait(false);

            var production = Emit(CreateCompilation(CSharpSyntaxTree.ParseText(_source)));
            await File.WriteAllBytesAsync(Path.Combine(_directory.FullName, ProductionAssemblyFileName), production)
                .ConfigureAwait(false);

            var testHost = CSharpCompilation.Create(
                Path.GetFileNameWithoutExtension(TestHostAssemblyFileName),
                [CSharpSyntaxTree.ParseText(_host.Replace("{RunLog}", RunLog, StringComparison.Ordinal))],
                RuntimeReferences.Default.Add(MetadataReference.CreateFromImage(production)),
                new CSharpCompilationOptions(OutputKind.ConsoleApplication)
            );
            await File.WriteAllBytesAsync(Path.Combine(_directory.FullName, TestHostAssemblyFileName), Emit(testHost))
                .ConfigureAwait(false);

            File.Copy(
                Path.ChangeExtension(typeof(Fixture).Assembly.Location, ".runtimeconfig.json"),
                Path.Combine(_directory.FullName, Path.ChangeExtension(TestHostAssemblyFileName, ".runtimeconfig.json"))
            );
        }
    }
}
