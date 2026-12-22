namespace Aronia.Cli.Commands;

/// <summary>
/// What a build stopped in the middle (Ctrl+C, a killed terminal, a restart by <c>aronia dev</c>) leaves of the host. Some of its
/// files are taken as up to date because they are newer than what they are made from, however little is in them: with an empty
/// apphost, <c>.deps.json</c>, <c>.runtimeconfig.json</c> or static web assets cache, no later build makes the host start.
/// Assemblies aren't among them. An empty one in <c>obj</c> would not be compiled again either, but a stopped build doesn't leave
/// that: the compiler writes the one in <c>refint</c> last, and until it is there the next build compiles again.
/// </summary>
internal static class UnfinishedBuild
{
    private static readonly string Executable = OperatingSystem.IsWindows() ? ".exe" : "";

    /// <summary>
    /// Deletes such files from the host project's own <c>obj</c> and <c>bin</c>, so the next build makes them again, and returns
    /// them. In <c>bin</c>, where a project's own files are copied too, only what is named after an assembly in the same folder of
    /// <c>obj</c> counts. Nothing else is looked in: not the projects it references, nor what a link leads to.
    /// </summary>
    public static IReadOnlyList<string> RemoveFiles(string project)
    {
        var removed = new List<string>();
        // {configuration}/{framework}/, and one more for a runtime identifier.
        foreach (var file in FilesIn(project, "obj", depth: 3))
        {
            RemoveUnfinished(file, appHost: file.Name == "apphost" + Executable, json: file.Extension == ".json", removed);
            if (file.Extension == ".dll")
            {
                var name = Path.GetFileNameWithoutExtension(file.Name);
                var output = Path.Combine("bin", Path.GetRelativePath(Path.Combine(project, "obj"), file.DirectoryName!));
                foreach (var made in FilesIn(project, output, depth: 0))
                {
                    RemoveUnfinished(made, appHost: made.Name == name + Executable, json: IsJsonOf(name, made.Name), removed);
                }
            }
        }
        return removed;
    }

    private static bool IsJsonOf(string assembly, string file) =>
        file == assembly + ".deps.json" || file == assembly + ".runtimeconfig.json"
        || (file.StartsWith(assembly + ".staticwebassets.", StringComparison.Ordinal) && file.EndsWith(".json", StringComparison.Ordinal));

    private static void RemoveUnfinished(FileInfo file, bool appHost, bool json, List<string> removed)
    {
        try
        {
            // An apphost is written first and made executable afterwards.
            if (((appHost || json) && file.Length == 0)
                || (appHost && !OperatingSystem.IsWindows() && (file.UnixFileMode & UnixFileMode.UserExecute) == 0))
            {
                file.Delete();
                removed.Add(file.FullName);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another build has it, or removed it. The host's own build says what is wrong, if anything is.
        }
    }

    /// <summary>The files in a folder of the project; none when it, or a folder on the way to it, is missing or a link.</summary>
    private static FileInfo[] FilesIn(string project, string folder, int depth)
    {
        try
        {
            var directory = new DirectoryInfo(project);
            foreach (var name in folder.Split(Path.DirectorySeparatorChar))
            {
                directory = new DirectoryInfo(Path.Combine(directory.FullName, name));
                if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return [];
                }
            }
            return directory.GetFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = depth > 0,
                MaxRecursionDepth = depth,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
