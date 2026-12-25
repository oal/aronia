using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Aronia.Cli.Output;
using Microsoft.Win32.SafeHandles;

namespace Aronia.Cli.Commands;

/// <summary>
/// Where the locks of <c>aronia dev</c> live: the user's local application data, under <c>aronia/dev</c>. The
/// environment variable <c>ARONIA_DEV_LOCK_DIR</c> puts them somewhere else (tests, scripts).
/// </summary>
internal static class DevLockDirectory
{
    public const string Variable = "ARONIA_DEV_LOCK_DIR";

    public static string For(CliContext context) =>
        context.GetEnvironmentVariable(Variable) is { Length: > 0 } configured ? configured : Default();

    public static string Default()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return string.IsNullOrEmpty(root) ? "" : Path.Combine(root, "aronia", "dev");
    }
}

/// <summary>
/// The lock a project's <c>aronia dev</c> holds while it runs: an exclusively opened file outside the project, named
/// from the project's real path, so the system releases it however the process ends and a file left behind never
/// blocks a new run. A second dev for the same project is refused before it resets, starts or stops anything. On
/// Postgres a second lock is held on the container's name, since two projects with the same folder name share one.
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

    /// <summary>The project's lock in the user's local application data (or <c>ARONIA_DEV_LOCK_DIR</c>).</summary>
    public static DevProjectLock? Acquire(string projectDirectory) =>
        Acquire(projectDirectory, DevLockDirectory.Default(), null);

    public static DevProjectLock? Acquire(string projectDirectory, string lockDirectory, CliOutput? log)
    {
        var project = ResolveProjectPath(projectDirectory);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("project\n" + project)))[..32];
        return Take(lockDirectory, $"aronia-dev-{hash}.lock", () => AlreadyRunning(projectDirectory), log);
    }

    public static DevProjectLock? AcquireContainer(string containerName, string lockDirectory, CliOutput? log)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("container\n" + containerName)))[..32];
        return Take(lockDirectory, $"aronia-dev-container-{hash}.lock", () => ContainerAlreadyRunning(containerName), log);
    }

    private static DevProjectLock? Take(string lockDirectory, string fileName, Func<CliProblemException> conflict, CliOutput? log)
    {
        if (string.IsNullOrWhiteSpace(lockDirectory))
        {
            Warn(log, fileName, "there is no local application data folder");
            return null;
        }
        string path;
        try
        {
            path = Path.Combine(Path.GetFullPath(lockDirectory), fileName);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            Warn(log, lockDirectory, exception.Message);
            return null;
        }
        lock (Gate)
        {
            if (Held.Contains(path))
            {
                throw conflict();
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                Warn(log, lockDirectory, exception.Message);
                return null;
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
            catch (IOException exception) when (IsSharingViolation(exception))
            {
                throw conflict();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Warn(log, path, exception.Message);
                return null;
            }
            Held.Add(path);
            return new DevProjectLock(path, file);
        }
    }

    /// <summary>
    /// Whether opening a lock file failed because another process holds it: POSIX <c>flock</c> reports
    /// <c>EWOULDBLOCK</c>/<c>EAGAIN</c> (11 on Linux, 35 on macOS), Windows <c>ERROR_SHARING_VIOLATION</c> (32) or
    /// <c>ERROR_LOCK_VIOLATION</c> (33), directly or as an <c>HRESULT</c>.
    /// </summary>
    private static bool IsSharingViolation(IOException exception) =>
        exception.HResult is 11 or 32 or 33 or 35
        || exception.HResult == unchecked((int)0x80070020)
        || exception.HResult == unchecked((int)0x80070021);

    private static void Warn(CliOutput? log, string location, string message) =>
        log?.Note($"Warning: couldn't use the dev lock {location} ({message}); continuing without the lock and relying on the port check.");

    private static CliProblemException AlreadyRunning(string projectDirectory) =>
        new(new CliProblem("conflict", "devAlreadyRunning",
            $"{Invocation.Prefix} dev is already running for this project ({projectDirectory}). Stop it first, then run {Invocation.Prefix} dev again.",
            Hint: $"Stop the other {Invocation.Prefix} dev (Ctrl+C) and wait for it to exit, then run this command again."));

    private static CliProblemException ContainerAlreadyRunning(string containerName) =>
        new(new CliProblem("conflict", "devAlreadyRunning",
            $"Another {Invocation.Prefix} dev is already running with the Postgres container {containerName}, which is named after the project folder. Stop it first, then run {Invocation.Prefix} dev again.",
            Hint: $"Stop the other {Invocation.Prefix} dev (Ctrl+C) and wait for it to exit. There is no setting for the container's name: rename this project's folder to give it a container of its own."));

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
/// with the same native call SQLite uses (POSIX <c>fcntl</c> locks on Unix, <c>LockFileEx</c> on Windows). On Unix it
/// opens the lock file with <c>open</c> (no create) rather than a <c>FileStream</c>, which would take an <c>flock</c>
/// that conflicts with the probe's own <c>fcntl</c> lock on macOS; it takes no lock that outlives the check.
/// </summary>
internal static partial class DevSqliteLock
{
    // SQLite's lock bytes (os_unix.c and os_win.c): PENDING_BYTE = 0x40000000, RESERVED_BYTE = +1, SHARED_FIRST = +2.
    private const long SharedFirstByte = 0x40000002;

    // O_RDWR and ENOENT have the same values on Linux (all libcs) and macOS.
    private const int OpenReadWrite = 2;
    private const int NoSuchFile = 2;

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
        if (OperatingSystem.IsWindows())
        {
            return HeldOnWindowsFile(lockFile);
        }
        var fd = Open(lockFile, OpenReadWrite);
        if (fd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            return error != NoSuchFile;
        }
        try
        {
            return OperatingSystem.IsMacOS() ? HeldOnMac(fd) : HeldOnLinux(fd);
        }
        finally
        {
            _ = Close(fd);
        }
    }

    // Linux struct flock (bits/fcntl.h on glibc, bits/fcntl.h on musl), identical on x64 and arm64:
    //   short l_type; short l_whence; off_t l_start; off_t l_len; pid_t l_pid;
    // off_t and pid_t are 64-bit and 32-bit, so the struct is 32 bytes with the padding after l_whence and l_pid.
    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxFlock
    {
        public short l_type;
        public short l_whence;
        public long l_start;
        public long l_len;
        public int l_pid;
    }

    // Darwin struct flock (sys/_types/_flock.h): off_t l_start; off_t l_len; pid_t l_pid; short l_type; short l_whence;
    // 24 bytes on 64-bit.
    [StructLayout(LayoutKind.Sequential)]
    private struct MacFlock
    {
        public long l_start;
        public long l_len;
        public int l_pid;
        public short l_type;
        public short l_whence;
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlLinux(int fd, int cmd, ref LinuxFlock flock);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlMac(int fd, int cmd, ref MacFlock flock);

    /// <summary>
    /// The macOS arm64 call to the variadic <c>fcntl</c>: Apple's arm64 ABI passes variadic arguments on the stack,
    /// so six unused arguments fill the remaining argument registers (x2 to x7) and put the pointer after them.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int FcntlMacArm64(int fd, int cmd, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7, ref MacFlock flock);

    private static bool HeldOnLinux(int fd)
    {
        // Linux fcntl.h: F_SETLK = 6, F_WRLCK = 1, F_UNLCK = 2; EAGAIN = 11, EACCES = 13.
        const int setLk = 6, writeLock = 1, unlock = 2;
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

    private static bool HeldOnMac(int fd)
    {
        // Darwin fcntl.h: F_SETLK = 8, F_WRLCK = 3, F_UNLCK = 2; EAGAIN = 35, EACCES = 13.
        const int setLk = 8, writeLock = 3, unlock = 2;
        var probe = new MacFlock { l_type = writeLock, l_whence = 0, l_start = SharedFirstByte, l_len = 1 };
        var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? FcntlMacArm64(fd, setLk, 0, 0, 0, 0, 0, 0, ref probe)
            : FcntlMac(fd, setLk, ref probe);
        if (result != 0)
        {
            // EAGAIN or EACCES: another process holds a lock on SQLite's SHARED range.
            var error = Marshal.GetLastPInvokeError();
            return error is 35 or 13;
        }
        var release = new MacFlock { l_type = unlock, l_whence = 0, l_start = SharedFirstByte, l_len = 1 };
        var releaseResult = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? FcntlMacArm64(fd, setLk, 0, 0, 0, 0, 0, 0, ref release)
            : FcntlMac(fd, setLk, ref release);
        _ = releaseResult;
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

    private static bool HeldOnWindowsFile(string lockFile)
    {
        try
        {
            using var file = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            return HeldOnWindows(file.SafeFileHandle);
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
