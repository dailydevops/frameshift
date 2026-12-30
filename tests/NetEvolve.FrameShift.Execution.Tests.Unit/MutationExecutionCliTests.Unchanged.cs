namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// How <see cref="MutationExecutionCli" /> reports mutants that never changed a value.
/// </summary>
public partial class MutationExecutionCliTests
{
    private const string ComparisonSource =
        "namespace Fixture; public sealed class Calculator { public bool Less(int a, int b) => a < b; }";

    [Test]
    [Arguments("", "Survived (never changed a value)", 0)]
    [Arguments(" && !calculator.Less(2, 2)", "Killed", 1)]
    public async Task RunAsync_ComparisonMutant_IsExecutedOnlyWhenATestUsesEqualOperands(
        string equalOperands,
        string verdict,
        int ownRuns
    )
    {
        var log = Directory.CreateTempSubdirectory("frameshift-cli-unchanged-");

        try
        {
            var path = Path.Combine(log.FullName, "log");
            var host = $$"""
                System.IO.File.AppendAllText(@"{{path}}",
                    System.Environment.GetEnvironmentVariable("FRAMESHIFT_ACTIVE_MUTANT") + ";");
                var calculator = new Fixture.Calculator();
                return calculator.Less(1, 2) && !calculator.Less(3, 2){{equalOperands}} ? 0 : 1;
                """;

            var output = await RunSwitchingFixtureAsync(host, ComparisonSource).ConfigureAwait(false);

            var line = output
                .Split('\n')
                .Single(text => text.StartsWith('[') && text.Contains("'< => <='", StringComparison.Ordinal));
            var id = line[1..line.IndexOf('/', StringComparison.Ordinal)];
            var runs = (await File.ReadAllTextAsync(path).ConfigureAwait(false)).Split(';');

            using (Assert.Multiple())
            {
                _ = await Assert.That(line.TrimEnd()).EndsWith(verdict);
                _ = await Assert
                    .That(runs.Count(run => string.Equals(run, id, StringComparison.Ordinal)))
                    .IsEqualTo(ownRuns);
            }
        }
        finally
        {
            log.Delete(recursive: true);
        }
    }
}
