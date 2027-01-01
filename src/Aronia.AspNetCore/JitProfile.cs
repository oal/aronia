using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Aronia.AspNetCore;

/// <summary>
/// Starts the runtime's multi-core JIT profile for the host: the methods the last start compiled are compiled on
/// background threads while this one runs, so a multi-core machine answers sooner
/// (docs/spec/02-architecture.md#multi-core-jit).
/// </summary>
internal static class JitProfile
{
    /// <summary>The setting that names the profile directory, or turns it off (<c>0</c>, <c>false</c>, <c>off</c>).</summary>
    internal const string Setting = "Aronia:JitProfile";

    /// <summary>The environment variable that overrides <see cref="Setting"/>, for a container with a mounted cache.</summary>
    internal const string Variable = "ARONIA_JIT_PROFILE";

    private static int _started;

    /// <summary>Whether this process has started a profile.</summary>
    internal static bool Started => Volatile.Read(ref _started) != 0;

    private static bool IsOneOf(string value, params string[] names) => names.Any(name => value.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static void Start(IConfiguration configuration, IHostEnvironment environment, bool schemaCheck = false)
    {
        if (Started)
        {
            return;
        }
        var entry = Assembly.GetEntryAssembly()?.GetName().Name;
        var root = Resolve(configuration, environment, entry, Environment.GetEnvironmentVariable(Variable),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), schemaCheck);
        if (root is null)
        {
            return;
        }
        var directory = Prepare(root);
        if (directory is null || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }
        try
        {
            ProfileOptimization.SetProfileRoot(directory);
            ProfileOptimization.StartProfile(entry!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException or ArgumentException)
        {
            // The profile only saves time; a start goes on without it.
        }
    }

    /// <summary>
    /// The profile directory to use, before it is made, or null when the profile is off: for a test host, a schema check,
    /// a native AOT build, a host that asked for none, or a machine with no local application data folder.
    /// </summary>
    internal static string? Resolve(IConfiguration configuration, IHostEnvironment environment, string? entry, string? fromEnvironment,
        string? localApplicationData, bool schemaCheck = false)
    {
        // Test hosts have no start to speed up, and many of them run at once in one process.
        if (schemaCheck || !RuntimeFeature.IsDynamicCodeSupported || environment.IsEnvironment("Testing") || entry is null or "testhost"
            || entry.EndsWith("Tests", StringComparison.Ordinal))
        {
            return null;
        }
        // An environment variable that is set, even empty, wins over configuration: empty means the default folder.
        var raw = fromEnvironment ?? configuration[Setting];
        var value = raw?.Trim();
        if (value is not null && IsOneOf(value, "0", "false", "off"))
        {
            return null;
        }
        if (value is null or "" || IsOneOf(value, "1", "true", "on"))
        {
            return localApplicationData is null or "" ? null : Path.Combine(localApplicationData, "aronia", "jit");
        }
        return value;
    }

    /// <summary>Makes the profile directory and returns its full path, or null when it can't be made.</summary>
    internal static string? Prepare(string root)
    {
        try
        {
            var directory = Path.GetFullPath(root);
            Directory.CreateDirectory(directory);
            return directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException or ArgumentException)
        {
            // The profile only saves time; a start goes on without it.
            return null;
        }
    }
}
