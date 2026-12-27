using System.Text;

namespace Aronia.Cli.Plans;

/// <summary>
/// Files an export writes: downloaded files, the plan and its text files. Each is written beside its final path first and
/// moved there only when the whole export has succeeded, so a failure leaves the folder as it was: no new file, and no file
/// that was there changed. Removes the temporary files and the folders it made when it is not committed.
/// </summary>
internal sealed class FileBatch : IDisposable
{
    private readonly List<(string Final, string Temporary)> _staged = [];
    private readonly List<string> _madeDirectories = [];
    private bool _committed;

    /// <summary>A temporary path beside <paramref name="final"/> to write before <see cref="Commit"/>; null while <paramref name="path"/> already exists.</summary>
    public string StagePath(string final)
    {
        if (File.Exists(final) && (File.GetAttributes(final) & FileAttributes.ReadOnly) != 0)
        {
            throw new UnauthorizedAccessException($"Access to the path '{final}' is denied.");
        }
        var directory = Path.GetDirectoryName(final)!;
        EnsureDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(final)}.{Guid.NewGuid():N}.partial");
        _staged.Add((final, temporary));
        return temporary;
    }

    /// <summary>Writes a text file for <see cref="Commit"/>.</summary>
    public async Task WriteTextAsync(string final, string text, CancellationToken ct)
    {
        var temporary = StagePath(final);
        await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), ct).ConfigureAwait(false);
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
                var (final, temporary) = _staged[index];
                string? backup = null;
                if (File.Exists(final))
                {
                    backup = Path.Combine(Path.GetDirectoryName(final)!, $".{Path.GetFileName(final)}.{Guid.NewGuid():N}.backup");
                    File.Move(final, backup);
                    moved.Add((final, backup, Replaced: false));
                }
                File.Move(temporary, final);
                if (backup is not null)
                {
                    var at = moved.FindIndex(m => string.Equals(m.Final, final, StringComparison.Ordinal));
                    moved[at] = (final, backup, Replaced: true);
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
        var full = Path.GetFullPath(path);
        foreach (var (final, temporary) in _staged)
        {
            if (string.Equals(Path.GetFullPath(final), full, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return temporary;
            }
        }
        return path;
    }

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
        foreach (var (_, temporary) in _staged)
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
