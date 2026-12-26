using System.Runtime.InteropServices;

namespace Aronia.Media;

/// <summary>
/// Folders and files that only the user the host runs as may read: staged uploads and stored blobs hold what isn't
/// published. A folder that is there keeps the access whoever made it gave it.
/// </summary>
internal static class PrivateFiles
{
    private const UnixFileMode Folder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Makes a folder that only this user may enter, unless it is there. Missing ones above it get the usual access.</summary>
    public static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, Folder);
        }
    }

    /// <summary>Makes a new folder in <paramref name="parent"/> with a name nobody can know beforehand, for this user only.</summary>
    public static string CreateRandomFolder(string parent, string prefix)
    {
        var path = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"));
        CreateFolder(path);
        return path;
    }

    /// <summary>
    /// Whether a folder at <paramref name="path"/> could be made by this user, without writing: the nearest folder above it exists and this
    /// user may write in and enter it, and no existing file is in its way. True where the system doesn't say.
    /// </summary>
    public static bool CouldCreateFolder(string path)
    {
        var at = Path.GetFullPath(path);
        while (!Directory.Exists(at))
        {
            if (File.Exists(at))
            {
                return false;
            }
            var parent = Path.GetDirectoryName(at);
            if (parent is null || parent == at)
            {
                return false;
            }
            at = parent;
        }
        if (OperatingSystem.IsWindows())
        {
            return true;
        }
        try
        {
            // W_OK | X_OK: make an entry under it and open what is made.
            return access(at, 2 | 1) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return true;
        }
    }

    /// <summary>Makes a new file that only this user may read, open for writing.</summary>
    public static FileStream Create(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 81920, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        return new FileStream(path, options);
    }

    /// <summary>
    /// Makes sure a folder in a place every user of the machine may write to (the system's temp folder) is a real folder of
    /// this user's that nobody else may enter; false when it is someone else's, or a link.
    /// </summary>
    public static bool Claim(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // The temp folder is the user's own there.
            return true;
        }
        try
        {
            // Only a folder's owner (or root, who becomes it) may do this, and a link itself is changed, never what it leads to.
            // Once it is this user's, nobody else can replace it: the temp folder is sticky.
            if (lchown(path, geteuid(), uint.MaxValue) != 0 || new DirectoryInfo(path) is not { Exists: true, LinkTarget: null })
            {
                return false;
            }
            File.SetUnixFileMode(path, Folder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern uint geteuid();

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int lchown([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint owner, uint group);

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
}
