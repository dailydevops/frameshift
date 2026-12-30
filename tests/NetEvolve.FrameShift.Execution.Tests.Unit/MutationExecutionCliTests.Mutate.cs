namespace NetEvolve.FrameShift.Execution.Tests.Unit;

/// <summary>
/// <c>--mutate</c> narrows which of the <c>--source</c> files are mutated, without changing what is compiled.
/// </summary>
public partial class MutationExecutionCliTests
{
    private const string GreeterSource = """
        namespace Fixture;

        public static class Greeter
        {
            public static int Twice(int value) => value * 2;

            public static int Untested() => 7;
        }
        """;

    // Needs both files to compile, and kills only part of the mutants of each.
    private const string TwoFileTestHostSource = """
        var calculator = new Fixture.Calculator();

        return calculator.Add(2, 3) == 5 && Fixture.Greeter.Twice(3) == 6 ? 0 : 1;
        """;

    [Test]
    public async Task RunAsync_Mutate_ReportsTheVerdictsOfTheFullRunForTheNamedFilesOnly()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-mutate-");

        try
        {
            var calculatorPath = Path.Combine(directory.FullName, "Calculator.cs");
            var greeterPath = Path.Combine(directory.FullName, "Greeter.cs");
            await File.WriteAllTextAsync(calculatorPath, ProductionSource).ConfigureAwait(false);
            await File.WriteAllTextAsync(greeterPath, GreeterSource).ConfigureAwait(false);
            await PrepareTestOutputAsync(
                    directory.FullName,
                    TwoFileTestHostSource,
                    ProductionSource + GreeterSource.Replace("namespace Fixture;", "", StringComparison.Ordinal)
                )
                .ConfigureAwait(false);

            var (fullScore, fullOutput) = await RunWithReportOptionsAsync(
                    directory.FullName,
                    calculatorPath,
                    "--source",
                    greeterPath
                )
                .ConfigureAwait(false);

            // The same file spelled differently: paths are compared in full.
            var (score, output) = await RunWithReportOptionsAsync(
                    directory.FullName,
                    calculatorPath,
                    "--source",
                    greeterPath,
                    "--mutate",
                    Path.Combine(directory.FullName, ".", "Greeter.cs")
                )
                .ConfigureAwait(false);

            var expected = VerdictsOf(fullOutput, "Greeter.cs:");

            using (Assert.Multiple())
            {
                _ = await Assert.That(VerdictsOf(fullOutput, "Calculator.cs:")).IsNotEmpty();
                _ = await Assert.That(expected).Contains("-> Killed");
                _ = await Assert.That(expected).Contains("-> Survived");
                _ = await Assert.That(VerdictsOf(output, "Calculator.cs:")).IsEmpty();
                _ = await Assert.That(VerdictsOf(output, "Greeter.cs:")).IsEqualTo(expected);
                _ = await Assert.That(score.Killed + score.Survived).IsLessThan(fullScore.Killed + fullScore.Survived);
                _ = await Assert.That(output).Contains("across 1 file(s)");
            }
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    private static string VerdictsOf(string output, string file) =>
        string.Join(
            '\n',
            output
                .ReplaceLineEndings("\n")
                .Split('\n')
                .Where(line => line.Contains("] " + file, StringComparison.Ordinal))
                .Select(line => line[(line.IndexOf(']', StringComparison.Ordinal) + 2)..])
                .Order(StringComparer.Ordinal)
        );
}
