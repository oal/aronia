using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Aronia.Cli.Host;

/// <summary>
/// The OS keychain, where the CLI keeps token secrets (docs/spec/08-agents.md#install-and-connect): the macOS keychain
/// (<c>security</c>), the Secret Service on Linux (libsecret's <c>secret-tool</c>, over the session's D-Bus) and the
/// Windows Credential Manager (<c>CredWriteW</c>/<c>CredReadW</c>/<c>CredDeleteW</c>). Each entry is a generic password
/// of the service <c>aronia</c> keyed by an account name (the host's URL and which token). Shelling out on macOS and
/// Linux keeps the CLI free of native dependencies and AOT-clean (no D-Bus or Security framework bindings), and secrets
/// go to the tools on stdin, never on a command line; on Windows a few blittable P/Invokes do it.
/// </summary>
internal interface ISecretVault
{
    /// <summary>What the vault is, for messages (<c>macOS keychain</c>).</summary>
    string Name { get; }

    /// <summary>The secret stored for an account, or null when there is none (or the vault can't be read now).</summary>
    string? Get(string account);

    /// <summary>Stores a secret for an account, replacing any; false when the vault refused (locked, no keyring).</summary>
    bool Set(string account, string secret);

    /// <summary>Removes an account's secret, if any.</summary>
    void Remove(string account);
}

internal static class SecretVaults
{
    public const string Service = "aronia";

    /// <summary>The platform's keychain when it is there: Windows always, macOS with <c>security</c>, Linux with <c>secret-tool</c> and a session bus.</summary>
    public static ISecretVault? ForPlatform(Func<string, string?> environment)
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsCredentialVault();
        }
        if (OperatingSystem.IsMacOS())
        {
            return File.Exists("/usr/bin/security") ? new MacKeychainVault() : null;
        }
        if (OperatingSystem.IsLinux() && environment("DBUS_SESSION_BUS_ADDRESS") is { Length: > 0 } && Find("secret-tool", environment) is { } secretTool)
        {
            return new SecretToolVault(secretTool);
        }
        return null;
    }

    private static string? Find(string tool, Func<string, string?> environment)
    {
        foreach (var directory in (environment("PATH") ?? "/usr/bin:/bin").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, tool);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>Runs a tool with arguments (never a secret) and optional standard input; its exit code and standard output.</summary>
    internal static (int Exit, string Output) Run(string tool, IEnumerable<string> arguments, string? input)
    {
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return (-1, "");
            }
            if (input is not null)
            {
                process.StandardInput.Write(input);
            }
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
            {
                process.Kill(entireProcessTree: true);
                return (-1, "");
            }
            return (process.ExitCode, output.GetAwaiter().GetResult());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return (-1, "");
        }
    }
}

/// <summary>The macOS keychain through <c>/usr/bin/security</c>: <c>-i</c> reads the command that carries the secret from stdin.</summary>
internal sealed class MacKeychainVault : ISecretVault
{
    private const string Tool = "/usr/bin/security";

    public string Name => "macOS keychain";

    public string? Get(string account)
    {
        var (exit, output) = SecretVaults.Run(Tool, ["find-generic-password", "-s", SecretVaults.Service, "-a", account, "-w"], null);
        return exit == 0 && output.TrimEnd('\n', '\r') is { Length: > 0 } secret ? secret : null;
    }

    public bool Set(string account, string secret)
    {
        // security's interactive mode splits on spaces and honours double quotes; tokens and host URLs need neither escaping.
        if (!Quotable(account) || !Quotable(secret))
        {
            return false;
        }
        var (exit, _) = SecretVaults.Run(Tool, ["-i"], $"add-generic-password -U -s \"{SecretVaults.Service}\" -a \"{account}\" -w \"{secret}\"\n");
        return exit == 0 && Get(account) == secret;
    }

    public void Remove(string account) => SecretVaults.Run(Tool, ["delete-generic-password", "-s", SecretVaults.Service, "-a", account], null);

    private static bool Quotable(string value) => value.Length > 0 && !value.Any(c => c is '"' or '\\' or '\n' or '\r' || char.IsControl(c));
}

/// <summary>The Secret Service (GNOME Keyring, KWallet) through libsecret's <c>secret-tool</c>; the secret goes on stdin.</summary>
internal sealed class SecretToolVault(string tool) : ISecretVault
{
    public string Name => "Secret Service (secret-tool)";

    public string? Get(string account)
    {
        var (exit, output) = SecretVaults.Run(tool, ["lookup", "service", SecretVaults.Service, "account", account], null);
        return exit == 0 && output.TrimEnd('\n', '\r') is { Length: > 0 } secret ? secret : null;
    }

    public bool Set(string account, string secret)
    {
        var (exit, _) = SecretVaults.Run(tool, ["store", "--label", $"aronia: {account}", "service", SecretVaults.Service, "account", account], secret);
        return exit == 0 && Get(account) == secret;
    }

    public void Remove(string account) => SecretVaults.Run(tool, ["clear", "service", SecretVaults.Service, "account", account], null);
}

/// <summary>The Windows Credential Manager: generic credentials named <c>aronia:{account}</c>, persisted for the local machine's user.</summary>
internal sealed class WindowsCredentialVault : ISecretVault
{
    private const uint Generic = 1;
    private const uint PersistLocalMachine = 2;

    public string Name => "Windows Credential Manager";

    private static string Target(string account) => $"{SecretVaults.Service}:{account}";

    public string? Get(string account)
    {
        var target = Marshal.StringToHGlobalUni(Target(account));
        try
        {
            if (CredRead(target, Generic, 0, out var credential) == 0)
            {
                return null;
            }
            try
            {
                // CREDENTIALW: CredentialBlobSize and CredentialBlob after Flags, Type, TargetName, Comment and LastWritten.
                var wide = IntPtr.Size == 8;
                var size = Marshal.ReadInt32(credential, wide ? 32 : 24);
                var blob = Marshal.ReadIntPtr(credential, wide ? 40 : 28);
                if (size <= 0 || blob == IntPtr.Zero)
                {
                    return null;
                }
                var bytes = new byte[size];
                Marshal.Copy(blob, bytes, 0, size);
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                CredFree(credential);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(target);
        }
    }

    public bool Set(string account, string secret)
    {
        var bytes = Encoding.UTF8.GetBytes(secret);
        var target = Marshal.StringToHGlobalUni(Target(account));
        var user = Marshal.StringToHGlobalUni(account);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = Generic,
                TargetName = target,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = PersistLocalMachine,
                UserName = user,
            };
            return CredWrite(ref credential, 0) != 0;
        }
        finally
        {
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
            Marshal.FreeHGlobal(user);
            Marshal.FreeHGlobal(target);
        }
    }

    public void Remove(string account)
    {
        var target = Marshal.StringToHGlobalUni(Target(account));
        try
        {
            _ = CredDelete(target, Generic, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(target);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public uint LastWrittenLow;
        public uint LastWrittenHigh;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    // Blittable signatures only (pointers, integers, a sequential struct by reference): no runtime marshalling, AOT-safe.
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true)]
    private static extern int CredRead(IntPtr target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    private static extern int CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true)]
    private static extern int CredDelete(IntPtr target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);
}
