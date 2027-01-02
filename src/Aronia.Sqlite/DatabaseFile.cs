using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Aronia.Hosting;

namespace Aronia.Sqlite;

/// <summary>The database file before SQLite opens it: where it is, who may read it, and what an earlier process left beside it.</summary>
internal static class DatabaseFile
{
    /// <summary>The file itself, behind any symbolic link: the lock and the log lie beside that one, whatever name a process uses.</summary>
    public static string Resolve(string path)
    {
        var full = Path.GetFullPath(path);
        return File.Exists(full) ? File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName ?? full : full;
    }

    /// <summary>Makes an empty file that only this user may read: it will hold password hashes, tokens and drafts.</summary>
    public static void CreatePrivate(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        new FileStream(path, options).Dispose();
    }

    /// <summary>
    /// Takes everyone else's access away from a database that was there (a copy put back gets the usual one) and the files SQLite
    /// keeps beside it, as <see cref="CreatePrivate"/> makes a new one. A file another user owns keeps its access: only its owner may change it.
    /// </summary>
    private static void MakePrivate(string path) => MakePrivate([path, path + "-wal", path + "-shm"]);

    /// <summary>
    /// Takes everyone else's access away from the write-ahead log and shared memory beside the database, also when SQLite makes
    /// them again after the file was opened (with the umask or the database's mode, whichever its platform gives them).
    /// </summary>
    public static void MakeSidecarsPrivate(string path) => MakePrivate([path + "-wal", path + "-shm"]);

    private static void MakePrivate(string[] files)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        foreach (var file in files)
        {
            try
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not there, or not this user's.
            }
        }
    }

    public static AroniaStartupException NotWritable(string path, string why) => new(
        $"Aronia: can't write '{path}' ({why.TrimEnd('.')}). SQLite storage changes its file and makes others beside it: check who owns the folder and its files, and that it isn't mounted read-only.");

    public static AroniaStartupException Full(string path) => new(
        $"Aronia: the disk with '{path}' is full, so the host can't start. Free some space there and start it again: the database is as it was after its last commit.");

    /// <summary>Makes a folder that only this user may enter, unless it is there.</summary>
    public static void CreatePrivateFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// What has to be right before this process opens the file for the first time, with the lock on it taken. It reads the file itself, which
    /// must not happen while SQLite has it open: closing it would drop the process's locks on it (a rule of POSIX).
    /// </summary>
    public static void Prepare(string path)
    {
        if (!File.Exists(path))
        {
            CreatePrivate(path);
            SetAsideLog(path);
            return;
        }
        var header = ReadHeader(path, writable: true);
        MakePrivate(path);
        if (header.ReplacedLog)
        {
            SetAsideLog(path);
        }
    }

    /// <summary>What the header says of the file's journal mode: a copy this provider made starts with rollback journal mode (1), so a write-ahead log beside it belongs to another database.</summary>
    public readonly record struct DatabaseHeader(bool HasContent, bool ReplacedLog);

    /// <summary>
    /// Reads the first bytes of the database file with the rule <see cref="Prepare"/> and the pre-deploy check both go by: a file whose
    /// beginning isn't SQLite's is refused, and one with 1 in byte 18 is a copy that keeps its own rollback journal, not a write-ahead log beside it.
    /// </summary>
    public static DatabaseHeader ReadHeader(string path, bool writable)
    {
        Span<byte> header = stackalloc byte[20];
        int read;
        try
        {
            using var file = File.Open(path, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read, FileShare.ReadWrite);
            read = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        }
        catch (UnauthorizedAccessException ex) when (writable)
        {
            throw NotWritable(path, ex.Message);
        }
        if (read > 0 && (read < header.Length || !header.StartsWith("SQLite format 3\0"u8)))
        {
            throw new AroniaStartupException($"Aronia: '{path}' isn't a SQLite database, or its beginning is damaged. Put back a backup, or give SQLite storage a file of its own.");
        }
        // A file that was in use says 2 for write-ahead logging; the copies this provider makes say 1. SQLite would replay a log
        // left beside such a copy into it, and ruin it.
        return new DatabaseHeader(read > 0, read > 0 && header[18] == 1);
    }

    /// <summary>The log that was found beside a copy put back, which isn't its own.</summary>
    public static string ReplacedLog(string path) => path + "-wal-replaced";

    /// <summary>
    /// Moves a log that belongs to another database out of the way, rather than deleting what might be wanted. A rollback journal (<c>-journal</c>) left by another database
    /// can't be told from the file's own, which SQLite needs: this provider leaves none behind, and the instructions for putting back a copy name it.
    /// </summary>
    private static void SetAsideLog(string path)
    {
        File.Delete(path + "-shm");
        if (File.Exists(path + "-wal"))
        {
            File.Move(path + "-wal", ReplacedLog(path), overwrite: true);
            // From when it is kept (StorageBackupJob), not from when it was last written.
            File.SetLastWriteTimeUtc(ReplacedLog(path), DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Puts a folder's names on the disk, where the system has a way to: a file that was renamed may otherwise have its old name, or none, after a power cut.
    /// </summary>
    public static void Flush(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            if (open(folder, 0) is >= 0 and var handle)
            {
                // Some file systems refuse it, and need it as little.
                _ = fsync(handle);
                _ = close(handle);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Nothing to ask.
        }
    }

    // .NET opens no folders.
    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int fsync(int handle);

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int close(int handle);

    /// <summary>
    /// Refuses a file mounted by itself into a container: SQLite keeps what was committed last in a file beside it, which would
    /// stay in the container and go with it.
    /// </summary>
    public static void RefuseMountedFile(string path)
    {
        if (!OperatingSystem.IsWindows() && Array.Exists(Mounts(), m => m == path))
        {
            throw new AroniaStartupException($"Aronia: '{path}' is a mount of one file. Mount its folder instead: SQLite keeps the newest commits in a file beside the database ('{Path.GetFileName(path)}-wal'), which would be lost with the container.");
        }
    }

    private static string[] Mounts()
    {
        try
        {
            return [.. DriveInfo.GetDrives().Select(d => d.Name)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Whether the file is on a network file system, as far as the system says.</summary>
    public static bool IsOnNetwork(string path) => Drive(path) is { } drive ? drive.DriveType == DriveType.Network : path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>The bytes this user can still write where the path is; null where the system doesn't say.</summary>
    public static long? FreeSpace(string path)
    {
        try
        {
            return Drive(path)?.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static DriveInfo? Drive(string path)
    {
        try
        {
            return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(path)! : Path.GetDirectoryName(path)!);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static string ConnectionString(string path, bool readOnly = false, bool immutable = false)
    {
        var source = path;
        if (immutable)
        {
            // SQLite's immutable URI reads without locks, -shm or -wal (which would miss what a log holds, so only without one).
            // Its path is a URI, so a percent, question mark or hash in a file name must be escaped or SQLite opens another path.
            var full = Path.GetFullPath(path);
            var parts = full.Replace('\\', '/').Split('/');
            if (OperatingSystem.IsWindows())
            {
                // C:/… keeps its drive letter and colon; every later part is a name.
                parts = [.. parts.Select((part, i) => i == 0 && part.Length == 2 && part[1] == ':' ? Uri.EscapeDataString(part[..1]) + ":" : Uri.EscapeDataString(part))];
                source = "file:///" + string.Join('/', parts);
            }
            else
            {
                source = "file://" + string.Join('/', parts.Select(Uri.EscapeDataString));
            }
            source += "?immutable=1";
        }
        return new SqliteConnectionStringBuilder
        {
            DataSource = source, Pooling = false, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite, DefaultTimeout = SqliteDb.BusySeconds,
        }.ConnectionString;
    }
}
