namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using NetEvolve.FrameShift.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// Limits how many test host processes a whole run of <see cref="MutationExecutionCli" /> starts. The number does
/// not depend on the speed of the machine, so a lost saving shows where a time limit could not.
/// </summary>
public class TestHostRunLimitTests
{
    // One mutated member for every way a mutant gets its verdict without a run of its own.
    private const string Production = """
        namespace Fixture;

        public static class Subject
        {
            public static int Add(int a, int b) => a + b;

            public static int Unused(int a) => a - 1;

            public static bool Less(int a) => a < 10;

            public static int Pick(bool first) => first ? 1 : 2;

            public static int Dead(int a)
            {
                return a;
                a++;
                return a;
            }
        }
        """;

    private const string Suite = """
        namespace Fixture;

        public sealed class Suite
        {
            public void Adds() => Check(Subject.Add(2, 3) == 5);

            public void Compares() => Check(Subject.Less(1) && !Subject.Less(20));

            public void Picks() => Check(Subject.Pick(true) == 1 && Subject.Pick(false) == 2);

            public void Dies() => Check(Subject.Dead(1) == 1);

            private static void Check(bool condition) { if (!condition) throw new System.Exception("failed"); }
        }
        """;

    // Baseline, run without an active mutant, test discovery, one recording run per test and one run for each
    // mutant that has to be executed. Lower it when a run gets cheaper; raise it only for a new mutation operator
    // or a run that the verdicts need.
    private const int Limit = 21;

    [Test]
    public async Task RunAsync_FixedFixture_StartsNoMoreTestHostsThanTheLimit()
    {
        using var fixture = await PlatformHostFixture.CreateAsync(Production, Suite).ConfigureAwait(false);
        using var output = new StringWriter();

        _ = await MutationExecutionCli.RunAsync(fixture.ParseOptions("--workers", "1"), output).ConfigureAwait(false);

        var report = output.ToString();

        using (Assert.Multiple())
        {
            // Without these the limit would hold without the savings it guards.
            _ = await Assert.That(report).Contains("not executed by any test");
            _ = await Assert.That(report).Contains("never changed a value");
            _ = await Assert.That(report).Contains("not executed again");
            _ = await Assert.That(report).Contains("switched mutant(s) run only the tests that reach them");
            _ = await Assert.That(report).Contains("not executed: ");
            _ = await Assert.That(fixture.CountHosts()).IsLessThanOrEqualTo(Limit);
        }
    }
}
