namespace Aronia.Cli.Commands;

/// <summary>
/// The host's build under <c>dotnet watch</c>, for <c>aronia dev</c>. A build stopped in the middle can leave files that the
/// next one takes as up to date because they are newer than what they are made from: an empty apphost above all, with which
/// every later build succeeds and the host never starts.
/// </summary>
internal sealed class HostBuild
{
    private readonly object _gate = new();
    private TaskCompletionSource? _running;

    /// <summary>Follows the build in a line of <c>dotnet watch</c>'s output. Its own messages aren't translated.</summary>
    public void Read(string line)
    {
        if (!line.StartsWith("dotnet watch", StringComparison.Ordinal))
        {
            // The host's own output, or the compiler's.
            return;
        }
        lock (_gate)
        {
            if (line.Contains(" Building ", StringComparison.Ordinal))
            {
                _running ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else if (line.Contains(" Build succeeded", StringComparison.Ordinal) || line.Contains(" Build failed", StringComparison.Ordinal))
            {
                _running?.SetResult();
                _running = null;
            }
        }
    }

    /// <summary>Completes when no build is running: at once, or when the one that is ends.</summary>
    public Task EndAsync()
    {
        lock (_gate)
        {
            return _running?.Task ?? Task.CompletedTask;
        }
    }

    /// <summary>
    /// Deletes an apphost that a build didn't get to finish (Ctrl+C in the middle, a killed terminal) from the project's
    /// <c>obj</c>, so the next build makes it again, and the copy in <c>bin</c> from it. It is written in two steps, the file and then the
    /// right to run it. Returns the files it deleted.
    /// </summary>
    public static IReadOnlyList<string> RemoveUnfinishedAppHosts(string project)
    {
        var removed = new List<string>();
        var obj = Path.Combine(project, "obj");
        if (!Directory.Exists(obj))
        {
            return removed;
        }
        // obj/{configuration}/{framework}/, and one more for a runtime identifier.
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
        try
        {
            foreach (var path in Directory.GetFiles(obj, OperatingSystem.IsWindows() ? "apphost.exe" : "apphost", options))
            {
                if (new FileInfo(path).Length == 0 || (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & UnixFileMode.UserExecute) == 0))
                {
                    File.Delete(path);
                    removed.Add(path);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another build has it. The host's own build says what is wrong, if anything is.
        }
        return removed;
    }
}
