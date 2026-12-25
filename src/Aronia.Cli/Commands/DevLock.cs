using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Aronia.Cli.Commands;

/// <summary>
/// The lock a project's <c>aronia dev</c> holds while it runs: an exclusively opened file outside the project, named
/// from the project's real path, so the system releases it however the process ends and a file left behind never
/// blocks a new run. A second dev for the same project is refused before it resets, starts or stops anything.
/// </summary>
internal sealed class DevProjectLock : IDisposable
{
    private static readonly Lock Gate = new();
    private static readonly HashSet<string> Held = new(StringComparer.Ordinal);

    private readonly string _path;
    private readonly FileStream _file;
    private bool _disposed;

    private DevProjectLock(string path, FileStream file)
    {
        _path = path;
        _file = file;
    }

    public static DevProjectLock Acquire(string projectDirectory)
    {
        var project = ResolveProjectPath(projectDirectory);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(project)))[..32];
        var path = Path.Combine(Path.GetTempPath(), $"aronia-dev-{hash}.lock");
        lock (Gate)
        {
            if (Held.Contains(path))
            {
                throw AlreadyRunning(projectDirectory);
            }
            FileStream file;
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                file = new FileStream(path, options);
            }
            catch (IOException)
            {
                throw AlreadyRunning(projectDirectory);
            }
            Held.Add(path);
            return new DevProjectLock(path, file);
        }
    }

    private static CliProblemException AlreadyRunning(string projectDirectory) =>
        new(new CliProblem("conflict", "devAlreadyRunning",
            $"aronia dev is already running for this project ({projectDirectory}). Stop it first, then run aronia dev again.",
            Hint: $"Stop the other {Invocation.Prefix} dev (Ctrl+C) and wait for it to exit, then run this command again."));

    private static string ResolveProjectPath(string path)
    {
        try
        {
            path = RealPath.Of(path);
        }
        catch (IOException)
        {
            path = Path.GetFullPath(path);
        }
        path = Path.TrimEndingDirectorySeparator(path);
        return OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            try
            {
                _file.Dispose();
            }
            finally
            {
                Held.Remove(_path);
            }
        }
    }
}

/// <summary>
/// Whether a SQLite database file is held by another process. The host locks a small database beside it
/// (<c>{file}-lock</c>) with a write transaction, so its lock is a byte-range lock the OS keeps: this reads that lock
/// with the same native call SQLite uses (POSIX <c>fcntl</c> locks on Unix, <c>LockFileEx</c> on Windows). It opens
/// the lock file itself, never the database, and takes no lock that outlives the check.
/// </summary>
internal static class DevSqliteLock
{
    // SQLite's lock bytes (os_unix.c and os_win.c): PENDING_BYTE = 0x40000000, RESERVED_BYTE = +1, SHARED_FIRST = +2.
    private const long SharedFirstByte = 0x40000002;

    public static void EnsureNotInUse(string databaseFile)
    {
        var lockFile = LockFileFor(databaseFile);
        if (!IsHeld(lockFile))
        {
            return;
        }
        throw new CliProblemException(new CliProblem("conflict", "databaseInUse",
            $"The SQLite database {databaseFile} is in use by another process (its lock file {lockFile} is held).",
            Hint: $"Stop the host or program using it, then run {Invocation.Prefix} dev again."));
    }

    internal static string LockFileFor(string databaseFile)
    {
        var resolved = databaseFile;
        try
        {
            if (File.Exists(databaseFile))
            {
                resolved = File.ResolveLinkTarget(databaseFile, returnFinalTarget: true)?.FullName ?? databaseFile;
            }
        }
        catch (IOException)
        {
            // Keep the name as given; the host's lock is beside the file SQLite opens.
        }
        return resolved + "-lock";
    }

    internal static bool IsHeld(string lockFile)
    {
        if (!File.Exists(lockFile))
        {
            return false;
        }
        try
        {
            using var file = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            if (OperatingSystem.IsWindows())
            {
                return HeldOnWindows(file.SafeFileHandle);
            }
            if (OperatingSystem.IsMacOS())
            {
                return HeldOnMac(file.SafeFileHandle);
            }
            return HeldOnLinux(file.SafeFileHandle);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Another program has the lock file open in a way that won't share it: it is in use.
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxFlock
    {
        public short l_type;
        public short l_whence;
        public long l_start;
        public long l_len;
        public int l_pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacFlock
    {
        public long l_start;
        public long l_len;
        public int l_pid;
        public short l_type;
        public short l_whence;
    }

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FcntlLinux(int fd, int cmd, ref LinuxFlock flock);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FcntlMac(int fd, int cmd, ref MacFlock flock);

    private static bool HeldOnLinux(SafeFileHandle handle)
    {
        const int setLk = 6, writeLock = 1, unlock = 2;
        var fd = (int)handle.DangerousGetHandle();
        var probe = new LinuxFlock { l_type = writeLock, l_whence = 0, l_start = SharedFirstByte, l_len = 1 };
        if (FcntlLinux(fd, setLk, ref probe) != 0)
        {
            // EAGAIN or EACCES: another process holds a lock on SQLite's SHARED range.
            var error = Marshal.GetLastPInvokeError();
            return error is 11 or 13;
        }
        var release = new LinuxFlock { l_type = unlock, l_whence = 0, l_start = SharedFirstByte, l_len = 1 };
        _ = FcntlLinux(fd, setLk, ref release);
        return false;
    }

    private static bool HeldOnMac(SafeFileHandle handle)
    {
        const int setLk = 8, writeLock = 3, unlock = 2;
        var fd = (int)handle.DangerousGetHandle();
        var probe = new MacFlock { l_type = writeLock, l_whence = 0, l_start = SharedFirstByte, l_len = 1 };
        if (FcntlMac(fd, setLk, ref probe) != 0)
        {
            // EAGAIN or EACCES: another process holds a lock on SQLite's SHARED range.
            var error = Marshal.GetLastPInvokeError();
            return error is 35 or 13;
        }
        var release = new MacFlock { l_type = unlock, l_whence = 0, l_start = SharedFirstByte, l_len = 1 };
        _ = FcntlMac(fd, setLk, ref release);
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr hEvent;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(SafeFileHandle hFile, uint dwFlags, uint dwReserved,
        uint nNumberOfBytesToLockLow, uint nNumberOfBytesToLockHigh, ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnlockFileEx(SafeFileHandle hFile, uint dwReserved,
        uint nNumberOfBytesToUnlockLow, uint nNumberOfBytesToUnlockHigh, ref NativeOverlapped lpOverlapped);

    private static bool HeldOnWindows(SafeFileHandle handle)
    {
        const uint failImmediately = 0x1, exclusive = 0x2;
        var overlapped = new NativeOverlapped { Offset = (uint)SharedFirstByte, OffsetHigh = (uint)(SharedFirstByte >> 32) };
        if (LockFileEx(handle, failImmediately | exclusive, 0, 1, 0, ref overlapped))
        {
            _ = UnlockFileEx(handle, 0, 1, 0, ref overlapped);
            return false;
        }
        var error = Marshal.GetLastPInvokeError();
        return error is 32 or 33;
    }
}
