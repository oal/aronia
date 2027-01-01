using System.Text;

namespace Aronia.Cli.Plans;

/// <summary>
/// Files an export writes: downloaded files, the plan and its text files. Each is written beside its final path first and
/// moved there only when the whole export has succeeded, so a failure leaves the folder as it was: no new file, and no file
/// that was there changed. Removes the temporary files and the folders it made when it is not committed.
/// </summary>
internal sealed class FileBatch : IDisposable
{
    private readonly List<(string Final, string Temporary, UnixFileMode? Mode)> _staged = [];
    private readonly List<string> _madeDirectories = [];
    private bool _committed;

    /// <summary>
    /// A temporary path beside <paramref name="final"/> to write before <see cref="Commit"/>. A symbolic link is written
    /// through to its resolved target, so the link stays and its target gets the content; the temporary file sits in the
    /// target's folder under a short name of its own, and an existing file keeps its Unix mode. A path is staged once:
    /// staging it again replaces what was staged for it, and the replaced temporary file is deleted.
    /// </summary>
    public string StagePath(string final)
    {
        var full = FinalPath(final);
        if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReadOnly) != 0)
        {
            throw new UnauthorizedAccessException($"Access to the path '{final}' is denied.");
        }
        UnixFileMode? mode = !OperatingSystem.IsWindows() && File.Exists(full) ? File.GetUnixFileMode(full) : null;
        var directory = Path.GetDirectoryName(full)!;
        EnsureDirectory(directory);
        var temporary = Path.Combine(directory, $".aronia-{Guid.NewGuid():N}.partial");
        var replaced = _staged.FindIndex(s => SamePath(s.Final, full));
        if (replaced >= 0)
        {
            var replacedTemporary = _staged[replaced].Temporary;
            _staged.RemoveAt(replaced);
            File.Delete(replacedTemporary);
        }
        _staged.Add((full, temporary, mode));
        return temporary;
    }

    /// <summary>The file a path names, following symbolic links to the file they lead to.</summary>
    private static string FinalPath(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            if (new FileInfo(full).LinkTarget is not null)
            {
                var resolved = File.ResolveLinkTarget(full, returnFinalTarget: true);
                if (resolved is not null)
                {
                    return Path.GetFullPath(resolved.FullName);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return full;
    }

    private static void KeepMode(string temporary, UnixFileMode? mode)
    {
        if (mode is { } value && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, value);
        }
    }

    /// <summary>Writes a text file for <see cref="Commit"/>.</summary>
    public async Task WriteTextAsync(string final, string text, CancellationToken ct)
    {
        var temporary = StagePath(final);
        await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    /// <summary>As <see cref="WriteTextAsync"/>, the text written as it is made, which a large one is never held whole for.</summary>
    public void WriteText(string final, Action<TextWriter> write)
    {
        using var file = new StreamWriter(StagePath(final), append: false, new UTF8Encoding(false), bufferSize: 64 * 1024);
        write(file);
    }

    /// <summary>
    /// Moves every staged file to its final path. A failure puts every file that was there before back and removes the
    /// files this run put there. Once every move has succeeded the batch is committed, even if a backup cannot be deleted.
    /// </summary>
    /// <param name="ct">Checked before each move; a cancellation rolls back the moves already made.</param>
    /// <param name="afterMove">Called after each move succeeds; tests use it to cancel or interfere between moves.</param>
    public void Commit(CancellationToken ct = default, Action<int>? afterMove = null)
    {
        var moved = new List<(string Final, string? Backup, bool Replaced)>();
        try
        {
            for (var index = 0; index < _staged.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var (final, temporary, mode) = _staged[index];
                string? backup = null;
                if (File.Exists(final))
                {
                    backup = Path.Combine(Path.GetDirectoryName(final)!, $".aronia-{Guid.NewGuid():N}.backup");
                    File.Move(final, backup);
                    moved.Add((final, backup, Replaced: false));
                }
                KeepMode(temporary, mode);
                File.Move(temporary, final);
                if (backup is not null)
                {
                    moved[^1] = (final, backup, Replaced: true);
                }
                else
                {
                    moved.Add((final, null, Replaced: true));
                }
                afterMove?.Invoke(index);
            }
            _committed = true;
        }
        catch
        {
            // Restore each file on its own: one failed rollback must not stop the others, and the error the move reports
            // stays the one that is thrown.
            foreach (var (final, backup, replaced) in Enumerable.Reverse(moved))
            {
                try
                {
                    if (replaced)
                    {
                        File.Delete(final);
                    }
                    if (backup is not null)
                    {
                        File.Move(backup, final);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
            throw;
        }
        // The export has succeeded: a backup that can't be removed is not a reason to roll back what was moved.
        foreach (var (_, backup, _) in moved)
        {
            if (backup is null)
            {
                continue;
            }
            try
            {
                File.Delete(backup);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>The temporary file <paramref name="path"/> is staged at while this batch is open, else <paramref name="path"/> itself.</summary>
    public string StagedPath(string path)
    {
        var full = FinalPath(path);
        foreach (var (final, temporary, _) in _staged)
        {
            if (SamePath(final, full))
            {
                return temporary;
            }
        }
        return path;
    }

    private static bool SamePath(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private void EnsureDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            return;
        }
        var missing = new List<string>();
        for (var current = directory; !string.IsNullOrEmpty(current) && !Directory.Exists(current); current = Path.GetDirectoryName(current))
        {
            missing.Add(current);
        }
        Directory.CreateDirectory(directory);
        for (var i = missing.Count - 1; i >= 0; i--)
        {
            _madeDirectories.Add(missing[i]);
        }
    }

    public void Dispose()
    {
        if (_committed)
        {
            return;
        }
        foreach (var (_, temporary, _) in _staged)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        for (var i = _madeDirectories.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(_madeDirectories[i]) && !Directory.EnumerateFileSystemEntries(_madeDirectories[i]).Any())
                {
                    Directory.Delete(_madeDirectories[i]);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
