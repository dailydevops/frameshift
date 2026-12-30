namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using NetEvolve.FrameShift.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// Which mutants <see cref="SwitchedExecution" /> skips because their value never differed. Every verdict, skipped
/// or not, is compared with that of the mutant's own build.
/// </summary>
public partial class SwitchedExecutionTests
{
    private const string Less = "public static bool F(int a, int b) => a < b;";

    [Test]
    [Arguments(Less, "\"\" + Subject.F(1, 2) + Subject.F(3, 2)", "< => <=", true)]
    [Arguments(Less, "\"\" + Subject.F(1, 2) + Subject.F(2, 2)", "< => <=", false)]
    // Spread over several lines, the original is copied into the comparison without adding any line.
    [Arguments("public static bool F(int a, int b) => a\n < /* c */\n b;", "\"\" + Subject.F(1, 2)", "< => <=", true)]
    [Arguments(
        "public static int F(int a, int b) { var c = a; return c + b; }",
        "\"\" + Subject.F(5, 0)",
        "+ => -",
        true
    )]
    // -0.0 + 0.0 is 0.0 and -0.0 - 0.0 is -0.0, which == does not tell apart. The probes compare bits: formatted
    // numbers depend on the culture, which can differ between this process and the test host.
    [Arguments(
        "public static double F(double a, double b) => a + b;",
        "\"\" + System.BitConverter.DoubleToInt64Bits(Subject.F(-0.0, 0.0))",
        "+ => -",
        false
    )]
    [Arguments(
        "public static float F(float a, float b) => a + b;",
        "\"\" + System.BitConverter.SingleToInt32Bits(Subject.F(-0f, 0f))",
        "+ => -",
        false
    )]
    [Arguments(
        "public static double F(double a, double b) => a + b;",
        "\"\" + System.BitConverter.DoubleToInt64Bits(Subject.F(1.5, 0.0))",
        "+ => -",
        true
    )]
    // The mutant throws.
    [Arguments("public static int F(int a, int b) => a * b;", "\"\" + Subject.F(0, 0)", "* => /", false)]
    // The original throws, the mutant does not.
    [Arguments("public static int F(int a, int b) => a / b;", "Catch(() => Subject.F(0, 0))", "/ => *", false)]
    [Arguments("public static int F(int a, int b) => checked(a + b);", "\"\" + Subject.F(1, 0)", "+ => -", false)]
    // Not eligible although the value never differs: a call, a field, decimal, a user-defined operator, by reference.
    [Arguments(
        "public static bool F(int a, int b) => Id(a) < b; static int Id(int a) => a;",
        "\"\" + Subject.F(1, 2)",
        "< => <=",
        false
    )]
    [Arguments("static int _b = 2; public static bool F(int a) => a < _b;", "\"\" + Subject.F(1)", "< => <=", false)]
    [Arguments("public static bool F(decimal a, decimal b) => a < b;", "\"\" + Subject.F(1, 2)", "< => <=", false)]
    [Arguments(
        "public static bool F(System.Version a, System.Version b) => a < b;",
        "\"\" + Subject.F(new System.Version(1, 0), new System.Version(2, 0))",
        "< => <=",
        false
    )]
    [Arguments("public static bool F(in int a, int b) => a < b;", "\"\" + Subject.F(1, 2)", "< => <=", false)]
    // Conditional expressions, numeric conversions, unary operators and floating point division are eligible.
    [Arguments(
        "public static int F(bool x, int a, int b) => (x ? a : 1) + b;",
        "\"\" + Subject.F(true, 5, 0)",
        "+ => -",
        true
    )]
    [Arguments("public static long F(int a, long b) => a + b;", "\"\" + Subject.F(5, 0)", "+ => -", true)]
    [Arguments("public static int F(int a, int b) => -a + b;", "\"\" + Subject.F(5, 0)", "+ => -", true)]
    [Arguments(
        "public static double F(double a, double b) => a / b;",
        "\"\" + System.BitConverter.DoubleToInt64Bits(Subject.F(3, 1))",
        "/ => *",
        true
    )]
    // Neither a ref local nor a string comparison is.
    [Arguments(
        "public static int F(int a, int b) { ref var c = ref a; return c + b; }",
        "\"\" + Subject.F(5, 0)",
        "+ => -",
        false
    )]
    [Arguments(
        "public static bool F(string a, string b) => a == b;",
        "\"\" + Subject.F(\"a\", \"b\")",
        "== => !=",
        false
    )]
    public async Task ExecuteAsync_Mutant_IsSkippedOnlyWhenItsValueNeverDiffers(
        string members,
        string run,
        string displayName,
        bool skipped
    )
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-switched-unchanged-");

        try
        {
            var (compilation, mutations) = await PrepareAsync(
                    directory.FullName,
                    $"namespace Fixture; public static class Subject {{ {members} }}",
                    "namespace Fixture; public static class Probe { public static string Run() => "
                        + $"{run}; static string Catch(System.Func<int> f) "
                        + "{ try { return \"\" + f(); } catch (System.DivideByZeroException) { return \"thrown\"; } } }"
                )
                .ConfigureAwait(false);
            var options = ParseOptions(directory.FullName);
            using var output = new StringWriter();
            using var execution = await SwitchedExecution
                .PrepareAsync(compilation, mutations, options, options.Timeout, output, new PhaseTimings())
                .ConfigureAwait(false);

            var differences = await CompareAsync(compilation, mutations, options, execution).ConfigureAwait(false);
            var (mutation, tree) = mutations.Single(candidate =>
                string.Equals(candidate.Mutation.DisplayName, displayName, StringComparison.Ordinal)
            );
            var result = await execution.ExecuteAsync(mutation, tree).ConfigureAwait(false);

            using (Assert.Multiple())
            {
                _ = await Assert.That(output.ToString()).DoesNotContain("Warning:");
                _ = await Assert.That(differences).IsEmpty();
                _ = await Assert.That(result.Unchanged).IsEqualTo(skipped);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
