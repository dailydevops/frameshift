namespace NetEvolve.FrameShift.Execution.Tests.Unit;

public partial class MutationExecutionCliTests
{
    private const string AllocatingSource = """
        namespace Fixture;

        public static class Filler
        {
            public static void Fill(int count, System.Collections.Generic.List<byte[]> sink, System.Action<int> added)
            {
                for (var i = 0; i < count; i++)
                {
                    sink.Add(new byte[1 << 20]);
                    added(sink.Count);
                }
            }
        }
        """;

    // The host bounds the runaway mutant itself: without a limit it survives at 256 MiB.
    private const string AllocatingHostSource = """
        var sink = new System.Collections.Generic.List<byte[]>();

        Fixture.Filler.Fill(3, sink, count => { if (count == 256) System.Environment.Exit(0); });

        return sink.Count == 3 ? 0 : 1;
        """;

    [Test]
    [Arguments("128", "'x++ => x--' -> Killed")]
    [Arguments("0", "'x++ => x--' -> Survived")]
    public async Task RunAsync_RunawayAllocatingMutant_EndsAtTheMemoryLimit(string megabytes, string expected)
    {
        var (_, output) = await RunAllocatingAsync(AllocatingHostSource, megabytes).ConfigureAwait(false);

        _ = await Assert.That(output).Contains(expected);
    }

    // The catch-all swallows the OutOfMemoryException of the runaway mutant, so that the host exits with 0.
    [Test]
    [Arguments("128", "'x++ => x--' -> Killed")]
    [Arguments("0", "'x++ => x--' -> Survived")]
    public async Task RunAsync_SwallowedOutOfMemory_IsNotASurvivor(string megabytes, string expected)
    {
        var (_, output) = await RunAllocatingAsync(
                """
                var sink = new System.Collections.Generic.List<byte[]>();

                try
                {
                    Fixture.Filler.Fill(3, sink, count => { if (count == 256) System.Environment.Exit(0); });
                }
                catch (System.Exception)
                {
                    return 0;
                }

                return sink.Count == 3 ? 0 : 1;
                """,
                megabytes
            )
            .ConfigureAwait(false);

        _ = await Assert.That(output).Contains(expected);
    }

    [Test]
    public async Task RunAsync_SuiteRaisingOutOfMemoryItself_IsNotEndedForIt()
    {
        var (_, output) = await RunAllocatingAsync(
                """
                try
                {
                    throw new System.OutOfMemoryException();
                }
                catch (System.OutOfMemoryException)
                {
                }

                return 0;
                """,
                "128"
            )
            .ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(output).Contains("-> Survived");
            _ = await Assert.That(output).DoesNotContain("-> Killed");
            _ = await Assert.That(output).Contains("raises an OutOfMemoryException without a mutant");
        }
    }

    [Test]
    public async Task RunAsync_BaselineAboveTheMemoryLimit_FailsAndNamesTheOption()
    {
        var (score, output) = await RunAllocatingAsync(
                """
                var sink = new System.Collections.Generic.List<byte[]>();

                Fixture.Filler.Fill(200, sink, count => { if (count == 256) System.Environment.Exit(0); });

                return 0;
                """,
                "64"
            )
            .ConfigureAwait(false);

        using (Assert.Multiple())
        {
            _ = await Assert.That(score).IsNull();
            _ = await Assert.That(output).Contains("64 MiB of managed heap");
            _ = await Assert.That(output).Contains("--max-host-memory-mb");
        }
    }

    private static async Task<(MutationScore? Score, string Output)> RunAllocatingAsync(
        string testHostSource,
        string megabytes
    )
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-cli-unit-memory-");

        try
        {
            var sourcePath = Path.Combine(directory.FullName, "Filler.cs");
            await File.WriteAllTextAsync(sourcePath, AllocatingSource).ConfigureAwait(false);

            await PrepareTestOutputAsync(directory.FullName, testHostSource, AllocatingSource).ConfigureAwait(false);

            return await RunWithReportOptionsAsync(directory.FullName, sourcePath, "--max-host-memory-mb", megabytes)
                .ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }
}
