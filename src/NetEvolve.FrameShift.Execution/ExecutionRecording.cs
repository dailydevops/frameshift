namespace NetEvolve.FrameShift.Execution;

using System.Globalization;

/// <summary>
/// The temporary directory the schemata assembly records into which mutants a run reaches, and with a negative
/// id which of them had a value that differed from the original's, see
/// <see cref="MutantSchemataBuilder.Build" />. Every process appends to a file of its own as soon as it first
/// reaches a mutant, so a process that is killed loses nothing. Disposing removes the directory, which ends the
/// recording: the assembly only records while it exists.
/// </summary>
internal sealed class ExecutionRecording : IDisposable
{
    /// <summary>
    /// The file a process deletes when it cannot write its record.
    /// </summary>
    public const string SentinelFileName = "intact";

    /// <summary>
    /// The pattern of the files the processes write.
    /// </summary>
    public const string FilePattern = "*.ids";

    private ExecutionRecording(string directory) => DirectoryPath = directory;

    /// <summary>
    /// Gets the directory the processes write into.
    /// </summary>
    public string DirectoryPath { get; }

    /// <summary>
    /// Creates an empty recording.
    /// </summary>
    public static ExecutionRecording Create()
    {
        var directory = Directory.CreateTempSubdirectory("frameshift-record-").FullName;
        File.WriteAllText(Path.Combine(directory, SentinelFileName), string.Empty);

        return new ExecutionRecording(directory);
    }

    /// <summary>
    /// Returns the ids of the mutants any process reached, or <see langword="null" /> when the record is missing
    /// or incomplete, so that nothing may be concluded from it.
    /// </summary>
    public HashSet<int>? Read()
    {
        if (!File.Exists(Path.Combine(DirectoryPath, SentinelFileName)))
        {
            return null;
        }

        var files = Directory.GetFiles(DirectoryPath, FilePattern);
        var ids = new HashSet<int>();

        foreach (var file in files)
        {
            var text = File.ReadAllText(file);

            // Every id ends its line; anything else is a write that did not finish.
            if (!text.EndsWith('\n'))
            {
                return null;
            }

            foreach (var line in text[..^1].Split('\n'))
            {
                if (!int.TryParse(line, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id))
                {
                    return null;
                }

                _ = ids.Add(id);
            }
        }

        return files.Length == 0 ? null : ids;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; the OS temp cleanup reclaims what is left.
        }
    }
}
