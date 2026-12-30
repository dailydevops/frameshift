namespace NetEvolve.FrameShift.Execution.Tests.Integration;

using System.Text.RegularExpressions;
using NetEvolve.FrameShift.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// That mutant runs stop at the first failing test with each real test framework, without changing a verdict.
/// </summary>
/// <remarks>
/// Every test of the fixtures writes a file naming the active mutant of its process, so that the files tell how
/// many tests each run executed.
/// </remarks>
public partial class MutationExecutionCliRealProjectTests
{
    private const int TestCount = 6;

    // Every mutant of Add fails all tests; the mutant of Max that turns > into >= survives.
    private const string FailFastProductionSource = """
        namespace Fixture;

        public static class Calculator
        {
            public static int Add(int left, int right) => left + right;

            public static int Max(int left, int right) => left > right ? left : right;
        }
        """;

    private const string TUnitPackages = """<PackageReference Include="TUnit" Version="1.95.10" />""";
    private const string XUnitPackages = """<PackageReference Include="xunit.v3" Version="4.0.4" />""";

    private const string MSTestPackages = """
        <PackageReference Include="MSTest.TestFramework" Version="4.5.3" />
        <PackageReference Include="MSTest.TestAdapter" Version="4.5.3" />
        """;

    private const string NUnitPackages = """
        <PackageReference Include="NUnit" Version="5.0.0" />
        <PackageReference Include="NUnit3TestAdapter" Version="6.4.0" />
        """;

    [Test]
    [Arguments("TUnit.Core", TUnitPackages, "", "[NotInParallel] ", "[Test]", "--fail-fast")]
    [Arguments("Xunit", XUnitPackages, "", "", "[Fact]", "-stopOnFail")]
    [Arguments(
        "Xunit",
        XUnitPackages,
        "<UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>",
        "",
        "[Fact]",
        "--stop-on-fail on"
    )]
    [Arguments(
        "Microsoft.VisualStudio.TestTools.UnitTesting",
        MSTestPackages,
        "<EnableMSTestRunner>true</EnableMSTestRunner>",
        "[TestClass] ",
        "[TestMethod]",
        "--maximum-failed-tests 1"
    )]
    [Arguments(
        "NUnit.Framework",
        NUnitPackages,
        "<EnableNUnitRunner>true</EnableNUnitRunner>",
        "",
        "[Test]",
        "--settings "
    )]
    public async Task RunAsync_RealTestFramework_StopsEarlyWithTheSameVerdicts(
        string testNamespace,
        string packages,
        string properties,
        string classAttribute,
        string testAttribute,
        string argument
    )
    {
        var projectDirectory = Directory.CreateTempSubdirectory("frameshift-cli-fail-fast-").FullName;

        try
        {
            var log = Directory.CreateDirectory(Path.Combine(projectDirectory, "log")).FullName;
            var (sourcePath, testOutputDirectory) = await CreateAndBuildTestProjectAsync(
                    projectDirectory,
                    packages,
                    properties,
                    CreateTests(testNamespace, log, classAttribute, testAttribute)
                )
                .ConfigureAwait(false);

            var (_, _, fullVerdicts, fullRuns) = await RunFailFastAsync(sourcePath, testOutputDirectory, log, false)
                .ConfigureAwait(false);
            var (score, output, verdicts, runs) = await RunFailFastAsync(sourcePath, testOutputDirectory, log, true)
                .ConfigureAwait(false);
            // The default: stopping early together with running only the tests that reach a mutant.
            var (_, _, selectedVerdicts, _) = await RunFailFastAsync(sourcePath, testOutputDirectory, log, true, true)
                .ConfigureAwait(false);

            var switchedFull = fullRuns.Where(run => run.Key is not ("unset" or "0")).ToList();
            var switchedEarly = runs.Where(run => run.Key is not ("unset" or "0")).ToList();

            using (Assert.Multiple())
            {
                _ = await Assert.That(output).Contains($"Mutant runs stop at the first failing test: {argument}");
                _ = await Assert.That(string.Join('\n', verdicts)).IsEqualTo(string.Join('\n', fullVerdicts));
                _ = await Assert.That(string.Join('\n', selectedVerdicts)).IsEqualTo(string.Join('\n', fullVerdicts));
                _ = await Assert.That(score.Killed).IsGreaterThan(0);
                _ = await Assert.That(score.Survived).IsGreaterThan(0);
                _ = await Assert.That(score.TimedOut).IsEqualTo(0);
                // The run without an active mutant executes every test.
                _ = await Assert.That(runs["0"]).IsEqualTo(TestCount);
                _ = await Assert.That(switchedFull.Where(run => run.Value != TestCount)).IsEmpty();
                _ = await Assert
                    .That(switchedEarly.Sum(run => run.Value))
                    .IsLessThan(switchedFull.Sum(run => run.Value));
            }
        }
        finally
        {
            Directory.Delete(projectDirectory, recursive: true);
        }
    }

    private static string CreateTests(string testNamespace, string log, string classAttribute, string testAttribute)
    {
        var tests = string.Join(
            '\n',
            Enumerable.Range(0, TestCount).Select(index => $"    {testAttribute} public void Test{index}() => Check();")
        );

        return $$"""
            using {{testNamespace}};

            {{classAttribute}}public class CalculatorTests
            {
            {{tests}}

                private static void Check()
                {
                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(@"{{log}}", System.Guid.NewGuid().ToString("N")),
                        System.Environment.GetEnvironmentVariable("FRAMESHIFT_ACTIVE_MUTANT") ?? "unset");
                    System.Threading.Thread.Sleep(300);

                    if (Fixture.Calculator.Add(2, 3) != 5 || Fixture.Calculator.Max(1, 2) != 2
                        || Fixture.Calculator.Max(2, 1) != 2)
                    {
                        throw new System.InvalidOperationException("wrong result");
                    }
                }
            }
            """;
    }

    // Returns the output, its verdict lines and how many tests the runs of each mutant executed.
    private static async Task<(
        MutationScore Score,
        string Output,
        List<string> Verdicts,
        Dictionary<string, int> Runs
    )> RunFailFastAsync(string sourcePath, string testOutputDirectory, string log, bool stop, bool select = false)
    {
        foreach (var file in Directory.GetFiles(log))
        {
            File.Delete(file);
        }

        var parsed = ExecutionCliOptions.TryParse(
            [
                "--test-output",
                testOutputDirectory,
                "--production-dll",
                "Production.dll",
                "--test-dll",
                "TestHost.dll",
                "--source",
                sourcePath,
                "--workers",
                "1",
            ],
            out var options,
            out var error
        );

        _ = await Assert.That(parsed).IsTrue();
        _ = await Assert.That(error).IsNull();

        options!.StopAtFirstFailure = stop;
        options.SelectTests = select;
        using var output = new StringWriter();
        var score = (await MutationExecutionCli.RunAsync(options, output).ConfigureAwait(false))!;
        var text = output.ToString();
        var verdicts = Regex
            .Matches(text, @"^\[\d+/\d+\] [^\r\n]*", RegexOptions.Multiline, TimeSpan.FromSeconds(1))
            .Select(match => match.Value)
            .Order(StringComparer.Ordinal)
            .ToList();
        var runs = Directory
            .GetFiles(log)
            .GroupBy(File.ReadAllText, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        return (score, text, verdicts, runs);
    }

    private static async Task<(string SourcePath, string TestOutputDirectory)> CreateAndBuildTestProjectAsync(
        string projectDirectory,
        string packages,
        string properties,
        string tests
    )
    {
        var productionDirectory = Directory.CreateDirectory(Path.Combine(projectDirectory, "Production")).FullName;
        var testHostDirectory = Directory.CreateDirectory(Path.Combine(projectDirectory, "TestHost")).FullName;
        var sourcePath = Path.Combine(productionDirectory, "Calculator.cs");

        await File.WriteAllTextAsync(sourcePath, FailFastProductionSource).ConfigureAwait(false);
        await File.WriteAllTextAsync(
                Path.Combine(productionDirectory, "Production.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """
            )
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(testHostDirectory, "Tests.cs"), tests).ConfigureAwait(false);

        var testHostProjectPath = Path.Combine(testHostDirectory, "TestHost.csproj");
        await File.WriteAllTextAsync(
                testHostProjectPath,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    {properties}
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Production/Production.csproj" />
                    {packages}
                  </ItemGroup>
                </Project>
                """
            )
            .ConfigureAwait(false);

        await RunDotnetBuildAsync(testHostProjectPath).ConfigureAwait(false);

        return (sourcePath, Path.Combine(testHostDirectory, "bin", "Debug", "net10.0"));
    }
}
