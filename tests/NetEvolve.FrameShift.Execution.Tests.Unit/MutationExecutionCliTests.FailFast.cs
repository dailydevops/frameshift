namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

/// <summary>
/// Which test host runs of <see cref="MutationExecutionCli" /> stop at the first failing test.
/// </summary>
public partial class MutationExecutionCliTests
{
    private const string TUnitMarker = "TUnit.Engine.dll";

    [Test]
    public async Task RunAsync_KnownFramework_StopsEarlyInMutantRunsOnly()
    {
        var (output, runs) = await RunFailFastFixtureAsync(TUnitMarker).ConfigureAwait(false);

        var baseline = runs.Where(run =>
            run.Active is "unset" && !run.Arguments.Contains("--fail-fast", StringComparison.Ordinal)
        );
        var control = runs.Where(run => run.Active is "0");
        var switched = runs.Where(run => run.Active is not ("unset" or "0")).ToList();
        var probeAndRebuilt = runs.Where(run =>
            run.Active is "unset" && run.Arguments.Contains("--fail-fast", StringComparison.Ordinal)
        );

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).Contains("Mutant runs stop at the first failing test: --fail-fast");
            _ = await Assert.That(output).Contains(SwitchingScore);
            _ = await Assert.That(baseline.Count()).IsEqualTo(1);
            _ = await Assert.That(control.Single().Arguments).IsEqualTo(string.Empty);
            _ = await Assert.That(switched).IsNotEmpty();
            _ = await Assert
                .That(switched.Select(run => run.Arguments).Distinct(StringComparer.Ordinal).Single())
                .IsEqualTo("--fail-fast");
            // The check that the host accepts the argument, and the mutants built on their own.
            _ = await Assert.That(probeAndRebuilt.Count()).IsGreaterThan(1);
        }
    }

    [Test]
    public async Task RunAsync_HostRejectsTheArgument_RunsAsWithoutItAndSaysSo()
    {
        var (output, runs) = await RunFailFastFixtureAsync(TUnitMarker, rejected: "--fail-fast").ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert
                .That(output)
                .Contains(
                    "Mutant runs do not stop at the first failing test: the test host does not pass with --fail-fast."
                );
            _ = await Assert.That(output).Contains(SwitchingScore);
            _ = await Assert.That(runs.Count(run => run.Arguments.Length != 0)).IsEqualTo(1);
        }
    }

    [Test]
    public async Task RunAsync_UnknownFramework_AddsNothingAndSaysSo()
    {
        var (output, runs) = await RunFailFastFixtureAsync(marker: null).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert
                .That(output)
                .Contains("Mutant runs do not stop at the first failing test: no known test framework");
            _ = await Assert.That(output).Contains(SwitchingScore);
            _ = await Assert.That(runs.Where(run => run.Arguments.Length != 0)).IsEmpty();
        }
    }

    [Test]
    [Arguments("xunit.v3.core.dll", "--stop-on-fail on")]
    [Arguments("xunit.v3.core.dll", "-stopOnFail")]
    [Arguments("MSTest.TestFramework.dll", "--maximum-failed-tests 1")]
    [Arguments("Microsoft.VisualStudio.TestPlatform.TestFramework.dll", "--maximum-failed-tests 1")]
    public async Task RunAsync_OtherFrameworks_UseTheArgumentTheHostAccepts(string marker, string expected)
    {
        // The host accepts only the expected arguments, as each runner rejects those of the others.
        var (output, runs) = await RunFailFastFixtureAsync(marker, accepted: expected).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).Contains($"Mutant runs stop at the first failing test: {expected}");
            _ = await Assert.That(output).Contains(SwitchingScore);
            _ = await Assert
                .That(
                    runs.Where(run => run.Active is not ("unset" or "0"))
                        .Select(run => run.Arguments)
                        .Distinct(StringComparer.Ordinal)
                )
                .IsEquivalentTo([expected]);
        }
    }

    [Test]
    public async Task RunAsync_NUnit_PassesRunSettingsThatStopOnError()
    {
        var (output, runs) = await RunFailFastFixtureAsync("NUnit3.TestAdapter.dll").ConfigureAwait(false);
        var switched = runs.Where(run => run.Active is not ("unset" or "0")).ToList();

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).Contains("Mutant runs stop at the first failing test: --settings");
            _ = await Assert.That(output).Contains(SwitchingScore);
            _ = await Assert.That(switched).IsNotEmpty();
            _ = await Assert
                .That(switched.Select(run => run.Settings).Distinct(StringComparer.Ordinal).Single())
                .Contains("StopOnError");
        }
    }

    [Test]
    [Arguments("TUnit.Engine.dll", "--fail-fast")]
    [Arguments("MSTest.TestFramework.dll", "--maximum-failed-tests=5")]
    [Arguments("NUnit3.TestAdapter.dll", "--settings")]
    public async Task RunAsync_UserPassesTheOptionAlready_AddsNothing(string marker, string argument)
    {
        var (output, runs) = await RunFailFastFixtureAsync(marker, extraArgs: ["--test-arg", argument])
            .ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert
                .That(output)
                .Contains($"frameshift adds no fail-fast argument: --test-arg already passes {argument}.");
            _ = await Assert
                .That(runs.Select(run => run.Arguments).Distinct(StringComparer.Ordinal))
                .IsEquivalentTo([argument]);
        }
    }

    // Runs the switching fixture with a host that records how it was started. A copy of an assembly of this test
    // run stands for the framework assembly frameshift looks for.
    private static async Task<(
        string Output,
        List<(string Active, string Arguments, string Settings)> Runs
    )> RunFailFastFixtureAsync(
        string? marker,
        string? rejected = null,
        string? accepted = null,
        string[]? extraArgs = null
    )
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-fail-fast-");

        try
        {
            var runs = directory.CreateSubdirectory("runs");
            var output = directory.CreateSubdirectory("output");
            var sourcePath = Path.Combine(directory.FullName, "Calculator.cs");
            await File.WriteAllTextAsync(sourcePath, SwitchingProductionSource).ConfigureAwait(false);

            var check =
                rejected is not null ? $$"""if (System.Array.IndexOf(args, "{{rejected}}") >= 0) return 5;"""
                : accepted is not null
                    ? $$"""if (args.Length != 0 && string.Join(" ", args) != "{{accepted}}") return 5;"""
                : string.Empty;
            var host = $$"""
                var settings = args.Length == 2 && args[0] == "--settings" ? System.IO.File.ReadAllText(args[1]) : "";
                System.IO.File.WriteAllLines(
                    System.IO.Path.Combine(@"{{runs.FullName}}", System.Guid.NewGuid().ToString("N")),
                    new[]
                    {
                        System.Environment.GetEnvironmentVariable("FRAMESHIFT_ACTIVE_MUTANT") ?? "unset",
                        string.Join(" ", args),
                        settings.ReplaceLineEndings(""),
                    });
                {{check}}
                return new Fixture.Calculator().Add(2, 3) == 5 ? 0 : 1;
                """;
            await PrepareTestOutputAsync(output.FullName, host, SwitchingProductionSource).ConfigureAwait(false);

            if (marker is not null)
            {
                File.Copy(
                    Path.Combine(AppContext.BaseDirectory, TUnitMarker),
                    Path.Combine(output.FullName, marker),
                    overwrite: true
                );
            }

            var (_, text) = await RunWithReportOptionsAsync(
                    output.FullName,
                    sourcePath,
                    ["--workers", "1", .. extraArgs ?? []]
                )
                .ConfigureAwait(false);

            var recorded = runs.GetFiles()
                .Select(file => File.ReadAllLines(file.FullName))
                .Select(lines => (lines[0], lines[1], lines.Length > 2 ? lines[2] : string.Empty))
                .ToList();

            return (text, recorded);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
