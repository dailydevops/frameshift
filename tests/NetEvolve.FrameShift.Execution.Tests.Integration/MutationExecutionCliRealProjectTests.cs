namespace NetEvolve.FrameShift.Execution.Tests.Integration;

using System.Diagnostics;
using NetEvolve.FrameShift.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnit.Core.Enums;

/// <summary>
/// Drives the execution CLI against a real, SDK-built project pair - not a hand-emitted fixture - because
/// that is the one thing the other tests in this project cannot exercise: a real <c>*.deps.json</c>.
/// </summary>
/// <remarks>
/// This is the regression test for a real defect the CLI hit the first time it ran against an actual
/// `dotnet build` output: Roslyn defaults a compilation without an explicit
/// <c>[assembly: AssemblyVersion]</c> to <c>0.0.0.0</c>, while the .NET SDK's own build defaults to
/// <c>1.0.0.0</c>. A recompiled mutant assembly at the wrong version does not fail to compile or to emit
/// - it fails to <em>load</em>, because the test host's own <c>*.deps.json</c> pins the production
/// assembly's expected version and rejects a same-named file that does not match, which one of Roslyn's
/// unversioned compilations always would. Every mutant in the fixture below is real, and every one of
/// them would have reported a false "Killed" verdict - masked as an unhandled
/// <see cref="System.IO.FileNotFoundException" /> inside the test host - if that version were not
/// restored on the recompiled assembly.
/// </remarks>
public partial class MutationExecutionCliRealProjectTests
{
    private const string ProductionSource = """
        namespace Fixture;

        public sealed class Calculator
        {
            public int Add(int left, int right) => System.Linq.Enumerable.Sum(new int[] { left }) + right;

            public int AlwaysZero() => 0;
        }
        """;

    private const string TestHostSource = """
        var calculator = new Fixture.Calculator();

        return calculator.Add(2, 3) == 5 ? 0 : 1;
        """;

    private const string AspNetCoreSource = """
        namespace Fixture;

        using Microsoft.AspNetCore.Http;

        public sealed class Calculator
        {
            public int Add(int left, int right) => StatusCodes.Status200OK - 200 + left + right;
        }
        """;

    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MutantTimeout = TimeSpan.FromSeconds(30);

    // Linq lives outside System.Private.CoreLib, so the host of an older runtime binds its version.
    [Test]
    [Arguments("net8.0")]
    [Arguments("net10.0")]
    public async Task RunAsync_RealSdkBuiltProject_MatchesTheExpectedScore(string targetFramework)
    {
        var projectDirectory = Directory.CreateTempSubdirectory("frameshift-cli-real-project-").FullName;

        try
        {
            var (productionSourcePath, testOutputDirectory) = await CreateAndBuildProjectAsync(
                    projectDirectory,
                    targetFramework
                )
                .ConfigureAwait(false);

            var parsed = ExecutionCliOptions.TryParse(
                [
                    "--test-output",
                    testOutputDirectory,
                    "--production-dll",
                    "Production.dll",
                    "--test-dll",
                    "TestHost.dll",
                    "--source",
                    productionSourcePath,
                    "--timeout-seconds",
                    ((int)MutantTimeout.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ],
                out var options,
                out var error
            );

            _ = await Assert.That(parsed).IsTrue();
            _ = await Assert.That(error).IsNull();

            using var output = new StringWriter();
            var score = (await MutationExecutionCli.RunAsync(options!, output).ConfigureAwait(false))!;

            using (Assert.Multiple())
            {
                _ = await Assert.That(score.BuildFailed).IsEqualTo(0);
                _ = await Assert.That(score.Killed).IsEqualTo(5);
                _ = await Assert.That(score.Survived).IsEqualTo(1);
            }
        }
        finally
        {
            Directory.Delete(projectDirectory, recursive: true);
        }
    }

    // The test project gets Microsoft.AspNetCore.App from its reference to the production project.
    [Test]
    [Arguments("net8.0")]
    [Arguments("net10.0")]
    public async Task RunAsync_ProductionUsingAspNetCore_PassesTheBaseline(string targetFramework)
    {
        var projectDirectory = Directory.CreateTempSubdirectory("frameshift-cli-real-project-").FullName;

        try
        {
            var (productionSourcePath, testOutputDirectory) = await CreateAndBuildProjectAsync(
                    projectDirectory,
                    targetFramework,
                    AspNetCoreSource,
                    """<ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>"""
                )
                .ConfigureAwait(false);
            _ = ExecutionCliOptions.TryParse(
                [
                    "--test-output",
                    testOutputDirectory,
                    "--production-dll",
                    "Production.dll",
                    "--test-dll",
                    "TestHost.dll",
                    "--source",
                    productionSourcePath,
                ],
                out var options,
                out _
            );
            using var output = new StringWriter();

            var score = await MutationExecutionCli.RunAsync(options!, output).ConfigureAwait(false);

            using (Assert.Multiple())
            {
                _ = await Assert.That(output.ToString()).DoesNotContain("Baseline failed");
                _ = await Assert.That(score?.BuildFailed).IsEqualTo(0);
                _ = await Assert.That(score?.Killed ?? 0).IsGreaterThan(0);
                // The survivor is "200 % 200", which is 0 just as "200 - 200".
                _ = await Assert.That(score?.Survived).IsEqualTo(1);
            }
        }
        finally
        {
            Directory.Delete(projectDirectory, recursive: true);
        }
    }

    // The runtime reports its own location with the links resolved, the trusted platform assemblies keep them.
    [Test]
    [ExcludeOn(OS.Windows)] // Creating a symbolic link needs a privilege there.
    public async Task RunAsync_WithASymlinkedRuntimeDirectory_PassesTheBaseline()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-symlink-").FullName;

        try
        {
            var (productionSourcePath, testOutputDirectory) = await CreateAndBuildProjectAsync(directory)
                .ConfigureAwait(false);
            var root = CreateDotnetRootWithLinkedRuntime(Path.Combine(directory, "dotnet"));
            var startInfo = new ProcessStartInfo(
                Path.Combine(root, "dotnet"),
                [
                    typeof(MutationExecutionCli).Assembly.Location,
                    "--test-output",
                    testOutputDirectory,
                    "--production-dll",
                    "Production.dll",
                    "--test-dll",
                    "TestHost.dll",
                    "--source",
                    productionSourcePath,
                ]
            )
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            startInfo.Environment["DOTNET_ROOT"] = root;
            startInfo.Environment["PATH"] = root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

            using var process = Process.Start(startInfo)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);

            using (Assert.Multiple())
            {
                _ = await Assert.That(output + await error).DoesNotContain("Baseline failed");
                _ = await Assert.That(output).Contains("Mutation score:");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // The muxer is copied, as a linked one would find the installation it points to.
    private static string CreateDotnetRootWithLinkedRuntime(string root)
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var installation = Path.GetFullPath(Path.Combine(runtime, "..", "..", ".."));
        var frameworks = Path.Combine(root, "shared", "Microsoft.NETCore.App");

        _ = Directory.CreateDirectory(frameworks);
        File.Copy(Path.Combine(installation, "dotnet"), Path.Combine(root, "dotnet"));
        _ = Directory.CreateSymbolicLink(Path.Combine(root, "host"), Path.Combine(installation, "host"));
        _ = Directory.CreateSymbolicLink(Path.Combine(frameworks, Path.GetFileName(runtime)), runtime);

        return root;
    }

    private static async Task<(string ProductionSourcePath, string TestOutputDirectory)> CreateAndBuildProjectAsync(
        string projectDirectory,
        string targetFramework = "net10.0",
        string productionSource = ProductionSource,
        string productionItems = ""
    )
    {
        var productionDirectory = Path.Combine(projectDirectory, "Production");
        var testHostDirectory = Path.Combine(projectDirectory, "TestHost");
        _ = Directory.CreateDirectory(productionDirectory);
        _ = Directory.CreateDirectory(testHostDirectory);

        var productionSourcePath = Path.Combine(productionDirectory, "Calculator.cs");
        await File.WriteAllTextAsync(productionSourcePath, productionSource).ConfigureAwait(false);
        await File.WriteAllTextAsync(
                Path.Combine(productionDirectory, "Production.csproj"),
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{targetFramework}</TargetFramework>
                  </PropertyGroup>
                  {productionItems}
                </Project>
                """
            )
            .ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(testHostDirectory, "Program.cs"), TestHostSource)
            .ConfigureAwait(false);
        var testHostProjectPath = Path.Combine(testHostDirectory, "TestHost.csproj");
        await File.WriteAllTextAsync(
                testHostProjectPath,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>{targetFramework}</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Production/Production.csproj" />
                  </ItemGroup>
                </Project>
                """
            )
            .ConfigureAwait(false);

        await RunDotnetBuildAsync(testHostProjectPath).ConfigureAwait(false);

        var testOutputDirectory = Path.Combine(testHostDirectory, "bin", "Debug", targetFramework);

        return (productionSourcePath, testOutputDirectory);
    }

    private static async Task RunDotnetBuildAsync(string projectPath)
    {
        // Resolved through PATH deliberately, see ProcessTestHostRunner's identical justification.
#pragma warning disable S4036 // Use an absolute path for this command
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
#pragma warning restore S4036
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(projectPath);
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("quiet");

        using var process = new Process { StartInfo = startInfo };
        _ = process.Start();

        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();

        using var timeoutSource = new CancellationTokenSource(BuildTimeout);
        await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            var standardOutput = await standardOutputTask.ConfigureAwait(false);
            var standardError = await standardErrorTask.ConfigureAwait(false);

            throw new InvalidOperationException(
                $"'dotnet build {projectPath}' failed with exit code {process.ExitCode}.{Environment.NewLine}"
                    + $"{standardOutput}{Environment.NewLine}{standardError}"
            );
        }
    }
}
