namespace NetEvolve.FrameShift.Tests.Infrastructure;

using System.Globalization;
using TUnit.Core;

/// <summary>
/// Proves that a failing snapshot is left for review: the accepted file stays as it is and the new output
/// is written next to it. The file is linked into every test project, so that each module initializer is
/// checked.
/// </summary>
public class VerifyMismatchTests
{
    /// <summary>
    /// A mismatch fails, keeps the <c>.verified.</c> file and writes a <c>.received.</c> file.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Test]
    public async Task Verify_Mismatch_KeepsVerifiedFileAndWritesReceivedFile()
    {
        const string fileName = "Mismatch";
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        var verified = Path.Combine(directory, fileName + ".verified.txt");
        _ = Directory.CreateDirectory(directory);

        try
        {
            await File.WriteAllTextAsync(verified, "accepted").ConfigureAwait(false);

            _ = await Assert
                .That(async () => await Verify("changed").UseDirectory(directory).UseFileName(fileName).DisableDiff())
                .Throws<Exception>();

            _ = await Assert.That(await File.ReadAllTextAsync(verified).ConfigureAwait(false)).IsEqualTo("accepted");
            // A multi-targeted project puts the runtime between the name and ".received.".
            _ = await Assert.That(Directory.GetFiles(directory, fileName + "*.received.txt")).IsNotEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
