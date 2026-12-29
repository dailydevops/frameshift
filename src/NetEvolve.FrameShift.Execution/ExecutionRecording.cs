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
    /// The pattern of the files holding the mutants the processes reached.
    /// </summary>
    public const string FilePattern = "*.ids";

    /// <summary>
    /// The pattern of the files holding the mutants a recording run of one test reached outside of it, see
    /// <see cref="MutantSchemataBuilder.TestMethodVariableName" />.
    /// </summary>
    public const string OutsideFilePattern = "*.outside";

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
    public HashSet<int>? Read() =>
        Directory.GetFiles(DirectoryPath, FilePattern).Length == 0 ? null : Read(FilePattern);

    /// <summary>
    /// Returns the ids in the files matching <paramref name="pattern" />, which may be none, or
    /// <see langword="null" /> when the record is incomplete.
    /// </summary>
    public HashSet<int>? Read(string pattern)
    {
        if (!File.Exists(Path.Combine(DirectoryPath, SentinelFileName)))
        {
            return null;
        }

        var ids = new HashSet<int>();

        foreach (var file in Directory.GetFiles(DirectoryPath, pattern))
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

        return ids;
    }

    /// <summary>
    /// Removes everything recorded so far.
    /// </summary>
    public void Clear()
    {
        foreach (var file in Directory.GetFiles(DirectoryPath, FilePattern))
        {
            File.Delete(file);
        }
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
