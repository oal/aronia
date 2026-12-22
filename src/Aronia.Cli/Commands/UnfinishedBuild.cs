namespace Aronia.Cli.Commands;

/// <summary>
/// What a build stopped in the middle (Ctrl+C, a killed terminal, a restart by <c>aronia dev</c>) leaves of the host. Some of its
/// files are taken as up to date because they are newer than what they are made from, however little is in them: with an empty
/// apphost, <c>.deps.json</c>, <c>.runtimeconfig.json</c> or static web assets cache, no later build makes the host start.
/// Assemblies aren't among them: a build stopped while it writes one compiles or copies it again.
/// </summary>
internal static class UnfinishedBuild
{
    /// <summary>
    /// Deletes such files from the host project's own <c>obj</c> and <c>bin</c>, so the next build makes them again, and returns
    /// them. Nothing else is looked in: not the projects it references, nor an output folder moved elsewhere.
    /// </summary>
    public static IReadOnlyList<string> RemoveFiles(string project)
    {
        var removed = new List<string>();
        // {configuration}/{framework}/, and one more for a runtime identifier.
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
        FileInfo[] FilesIn(string folder)
        {
            var directory = new DirectoryInfo(Path.Combine(project, folder));
            return directory.Exists ? directory.GetFiles("*", options) : [];
        }
        try
        {
            var obj = FilesIn("obj");
            var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
            // The apphost, and its copy in bin, which has the name of the host's assembly.
            var appHosts = obj.Where(file => file.Extension == ".dll").Select(file => Path.GetFileNameWithoutExtension(file.Name) + suffix)
                .Append("apphost" + suffix).ToHashSet(StringComparer.Ordinal);
            foreach (var file in obj.Concat(FilesIn("bin")))
            {
                var appHost = appHosts.Contains(file.Name);
                // An apphost is written first and made executable afterwards.
                if (file.Length == 0 ? appHost || file.Extension == ".json"
                    : appHost && !OperatingSystem.IsWindows() && (file.UnixFileMode & UnixFileMode.UserExecute) == 0)
                {
                    file.Delete();
                    removed.Add(file.FullName);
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
