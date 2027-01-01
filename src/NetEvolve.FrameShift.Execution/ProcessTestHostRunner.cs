namespace NetEvolve.FrameShift.Execution;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

/// <summary>
/// Runs an already-built, framework-dependent test assembly as a real subprocess through
/// <c>dotnet exec</c>, the same mechanism every mainstream .NET test runner ultimately uses to isolate a
/// test run from the process driving it.
/// </summary>
/// <remarks>
/// The verdict this runner reports is nothing but the process exit code: <c>0</c> for every test
/// framework in this repository's support matrix (TUnit, xUnit, NUnit, MSTest, whether hosted by
/// <c>VSTest</c> or by <c>Microsoft.Testing.Platform</c>) means every test passed, and anything else
/// means at least one did not. That convention is what lets this runner stay completely test-framework
/// agnostic: it never has to parse a TRX file or any other framework-specific result format to answer
/// "did a test notice this mutant".
/// </remarks>
internal static class ProcessTestHostRunner
{
    private const string DotnetExecutable = "dotnet";
    private const string ExecCommand = "exec";

    /// <summary>
    /// Runs <paramref name="assemblyPath" /> with <c>dotnet exec</c>.
    /// </summary>
    /// <param name="assemblyPath">
    /// The path of the test assembly to run. Its directory must also contain a matching
    /// <c>*.runtimeconfig.json</c>, exactly as a normal build output directory does.
    /// </param>
    /// <param name="timeout">
    /// The time to wait before the process is killed and the run is reported as timed out.
    /// </param>
    /// <param name="arguments">Arguments appended unchanged after the assembly path.</param>
    /// <param name="activeMutant">
    /// The id of the mutant a schemata assembly activates in this process, see
    /// <see cref="MutantSchemataBuilder.EnvironmentVariableName" />; <see langword="null" /> leaves the
    /// environment as inherited.
    /// </param>
    /// <param name="cancellationToken">A token observed while waiting for the process to exit.</param>
    /// <returns>The outcome of the run.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="assemblyPath" /> is <see langword="null" />.</exception>
    public static async Task<TestHostRunResult> RunAsync(
        string assemblyPath,
        TimeSpan timeout,
        ImmutableArray<string> arguments = default,
        int? activeMutant = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(assemblyPath);

        var startInfo = CreateStartInfo(assemblyPath, arguments, activeMutant);

        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) => AppendLine(standardOutput, args.Data);
        process.ErrorDataReceived += (_, args) => AppendLine(standardError, args.Data);

        _ = process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token
        );

        try
        {
            await process.WaitForExitAsync(linkedSource.Token).ConfigureAwait(false);

            return new TestHostRunResult(
                process.ExitCode,
                timedOut: false,
                standardOutput.ToString(),
                standardError.ToString()
            );
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            // A cancelled run must not leave the host running, nor its workspace still locked.
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            return new TestHostRunResult(
                exitCode: null,
                timedOut: true,
                standardOutput.ToString(),
                standardError.ToString()
            );
        }
    }

    /// <summary>
    /// Returns whether the entry point of <paramref name="assemblyPath" /> is the empty <c>Main</c> that
    /// <c>Microsoft.NET.Test.Sdk</c> generates for a test project without a runner of its own, as with xUnit v2.
    /// Run with <c>dotnet exec</c>, it exits with <c>0</c> without executing a test.
    /// </summary>
    /// <param name="assemblyPath">The path of the test assembly.</param>
    /// <returns>
    /// <see langword="false" /> for any other assembly and for a file that cannot be read as one, which the
    /// baseline run reports.
    /// </returns>
    public static bool HasGeneratedEmptyEntryPoint(string assemblyPath)
    {
        if (!File.Exists(assemblyPath))
        {
            return false;
        }

        using var stream = File.OpenRead(assemblyPath);
        using var image = new PEReader(stream);

        try
        {
            var token = image.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;

            if (token == 0)
            {
                return false;
            }

            var reader = image.GetMetadataReader();
            var method = reader.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.Handle(token));
            var type = reader.GetTypeDefinition(method.GetDeclaringType());

            return reader.StringComparer.Equals(type.Name, "AutoGeneratedProgram");
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(
        string assemblyPath,
        ImmutableArray<string> arguments,
        int? activeMutant
    )
    {
        // Resolving "dotnet" through PATH, rather than an absolute path, is deliberate: it is the exact
        // same executable this process itself was very likely started with, and there is no single
        // correct absolute path for it across the machines a build or CI runner executes on.
#pragma warning disable S4036 // Use an absolute path for this command
        var startInfo = new ProcessStartInfo(DotnetExecutable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(assemblyPath),
        };
#pragma warning restore S4036
        HostMemoryLimit.AddTo(startInfo.Environment);
        startInfo.ArgumentList.Add(ExecCommand);
        startInfo.ArgumentList.Add(assemblyPath);

        foreach (var argument in arguments.IsDefault ? [] : arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (activeMutant is { } id)
        {
            startInfo.Environment[MutantSchemataBuilder.EnvironmentVariableName] = id.ToString(
                CultureInfo.InvariantCulture
            );
        }

        return startInfo;
    }

    private static void AppendLine(StringBuilder builder, string? line)
    {
        if (line is not null)
        {
            _ = builder.AppendLine(line);
        }
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process had already exited between the timeout firing and the kill request, which is
            // exactly the outcome being asked for; nothing left to do.
        }
    }
}
