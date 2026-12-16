namespace SignalGrid.Ampelum.Agent.Yaml;

/// <summary>Writes a text file and keeps the one it replaces under a .history folder.</summary>
public static class VersionedFile
{
    internal const string HistoryFolder = ".history";

    /// <summary>
    /// Replaces <paramref name="path"/>; the old content becomes <c>.history/name-version.ext</c> beside it, and a repeated
    /// version overwrites that history file. The new content is written beside the file and moved into place, so a stopped
    /// process leaves the old file whole.
    /// </summary>
    /// <param name="path">The file to write. Its folder is created when missing.</param>
    /// <param name="content">The new text.</param>
    /// <param name="version">A label for the old content. It becomes part of a file name, so it holds no path separator.</param>
    /// <param name="ct">Checked before each step.</param>
    /// <exception cref="ArgumentException">The version holds a character that a file name cannot hold.</exception>
    public static async Task WriteAsync(string path, string content, string version, CancellationToken ct = default)
    {
        KeepOld(path, version, ct);
        await ReplaceAsync(path, content, ct).ConfigureAwait(false);
    }

    /// <summary>Copies the file, when it exists, to <c>.history/name-version.ext</c>. Copied, not moved, so the file always exists.</summary>
    internal static void KeepOld(string path, string version, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        if (version.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException($"The version '{version}' cannot be part of a file name.", nameof(version));
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path))
            return;
        var history = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, HistoryFolder);
        Directory.CreateDirectory(history);
        File.Copy(path, Path.Combine(history, $"{Path.GetFileNameWithoutExtension(path)}-{version}{Path.GetExtension(path)}"), overwrite: true);
    }

    /// <summary>Writes the text beside the file and moves it over the file, so a reader never sees half of it.</summary>
    internal static async Task ReplaceAsync(string path, string content, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, content, ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }
}
