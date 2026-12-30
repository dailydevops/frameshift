namespace NetEvolve.FrameShift.Execution.Tests.Unit;

using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetEvolve.FrameShift.Execution;
using NetEvolve.FrameShift.Mutations;

/// <summary>
/// Verifies when an <see cref="ExecutionRecording" /> may be trusted.
/// </summary>
public class ExecutionRecordingTests
{
    [Test]
    public async Task Read_CompleteFiles_ReturnsTheIdsOfAllOfThem()
    {
        using var recording = ExecutionRecording.Create();
        await WriteAsync(recording, "1.ids", "1\n2\n").ConfigureAwait(false);
        await WriteAsync(recording, "2.ids", "2\n3\n").ConfigureAwait(false);

        _ = await Assert.That(recording.Read()!).IsEquivalentTo([1, 2, 3]);
    }

    [Test]
    public async Task Read_NoProcessWroteAFile_ReturnsNull()
    {
        using var recording = ExecutionRecording.Create();

        _ = await Assert.That(recording.Read()).IsNull();
    }

    [Test]
    [Arguments("")]
    [Arguments("1\n2")]
    [Arguments("1\nx\n")]
    public async Task Read_OneUnfinishedFile_ReturnsNull(string content)
    {
        using var recording = ExecutionRecording.Create();
        await WriteAsync(recording, "1.ids", "1\n").ConfigureAwait(false);
        await WriteAsync(recording, "2.ids", content).ConfigureAwait(false);

        _ = await Assert.That(recording.Read()).IsNull();
    }

    [Test]
    public async Task Read_AProcessCouldNotWrite_ReturnsNull()
    {
        using var recording = ExecutionRecording.Create();
        var context = new AssemblyLoadContext("recording", isCollectible: true);

        try
        {
            using var stream = new MemoryStream(BuildSchemata(recording.DirectoryPath));
            var subject = context.LoadFromStream(stream).GetType("Subject", throwOnError: true)!;
            _ = subject.GetMethod("First")!.Invoke(null, [1]);
            var file = Directory.GetFiles(recording.DirectoryPath, ExecutionRecording.FilePattern).Single();

            // A directory in place of the file makes the next write fail.
            File.Delete(file);
            _ = Directory.CreateDirectory(file);
            _ = subject.GetMethod("Second")!.Invoke(null, [1]);
            Directory.Delete(file);
            await WriteAsync(recording, "other.ids", "1\n").ConfigureAwait(false);

            _ = await Assert.That(recording.Read()).IsNull();
        }
        finally
        {
            context.Unload();
        }
    }

    private static Task WriteAsync(ExecutionRecording recording, string name, string content) =>
        File.WriteAllTextAsync(Path.Combine(recording.DirectoryPath, name), content);

    private static byte[] BuildSchemata(string recordDirectory)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int First(int a) => a + 1; "
                + "public static int Second(int a) => a - 1; }"
        );
        var compilation = CSharpCompilation.Create(
            "Recorded",
            [tree],
            RuntimeReferences.Default,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var mutations = MutantGenerator
            .CreateMutations(tree.GetRoot(), compilation.GetSemanticModel(tree), CancellationToken.None)
            .Select(mutation => (Mutation: mutation, Tree: (SyntaxTree)tree));

        return MutantSchemataBuilder.Build(compilation, mutations, recordDirectory).AssemblyBytes!;
    }
}
