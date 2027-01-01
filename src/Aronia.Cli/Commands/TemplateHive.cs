using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>
/// The private <c>dotnet new</c> template hive for this CLI's version, under <see cref="CliContext.ConfigDirectory"/>:
/// <c>templates/&lt;version&gt;</c>. The user's own template hive is never touched. A marker written only after
/// <c>dotnet new install</c> succeeded says the install completed: a hive without it (an interrupted install) is
/// replaced. One lock serializes installs, so two runs at once wait for the first and reuse its completed hive.
/// </summary>
/// <remarks>
/// The hive is installed in place rather than moved into place: <c>packages.json</c> records the package's absolute
/// path inside the hive, so a renamed hive can't find its template.</remarks>
internal static class TemplateHive
{
    internal const string PackageId = "Aronia.Templates";

    /// <summary>Environment variable naming a local folder (or package file) as the template source, for tests and development builds.</summary>
    internal const string LocalSourceVariable = "ARONIA_TEMPLATE_SOURCE";

    /// <summary>Written inside a completed hive: the version and the package source it was installed from.</summary>
    internal const string MarkerFileName = ".aronia-template.json";

    private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(5);

    /// <summary>A package source: NuGet at the CLI's version, or a local package file.</summary>
    internal sealed record TemplateSource(string InstallSpec, string Marker, string Display, long? Size, long? WriteTimeUtcTicks)
    {
        public bool IsLocal => Size is not null;
    }

    /// <summary>
    /// The hive for this CLI's version, installed if it isn't complete yet. <paramref name="output"/> gets a progress
    /// note when an install runs.
    /// </summary>
    public static async Task<string> EnsureAsync(CliContext context, CliOutput output, TemplateSource source, string workingDirectory, CancellationToken cancellationToken)
    {
        var version = CliOutput.Version;
        var root = context.EnsureConfigDirectory("templates");
        var hive = Path.Combine(root, SafeName(version));
        using var held = await AcquireLockAsync(Path.Combine(root, ".install.lock"), cancellationToken).ConfigureAwait(false);
        if (IsComplete(hive, version, source))
        {
            return hive;
        }
        if (Directory.Exists(hive))
        {
            // An incomplete or stale hive of our own (never the user's): replaced whole.
            Directory.Delete(hive, recursive: true);
        }
        Directory.CreateDirectory(hive);
        try
        {
            output.Note($"Installing the Aronia project template ({source.Display})...");
            var command = new ProcessCommand("dotnet", ["new", "install", source.InstallSpec, "--debug:custom-hive", hive], workingDirectory);
            var result = await RunAsync(context, command, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new CliProblemException(new CliProblem("unavailable", "templateInstallFailed",
                    $"Couldn't install the Aronia project template ({source.Display}).",
                    Hint: source.IsLocal
                        ? $"Check that {LocalSourceVariable} names the packed {PackageId} package."
                        : $"Check your network connection, or install it yourself with: dotnet new install {PackageId}@{version}",
                    Details: Details(command, result)));
            }
            var marker = new JsonObject
            {
                ["version"] = version,
                ["source"] = source.Marker,
                ["size"] = source.Size,
                ["writeTimeUtcTicks"] = source.WriteTimeUtcTicks,
            };
            File.WriteAllText(Path.Combine(hive, MarkerFileName), marker.ToJsonString());
            return hive;
        }
        catch
        {
            // A failed install leaves no hive to be mistaken for a good one; the next run installs again.
            TryDelete(hive);
            throw;
        }
    }

    /// <summary>
    /// Removes the completion marker, so the next run installs the template again. The folder itself stays: another
    /// run may be using it now.
    /// </summary>
    internal static void Invalidate(string hive)
    {
        try
        {
            File.Delete(Path.Combine(hive, MarkerFileName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next run's install still replaces the hive.
        }
    }

    /// <summary>The hive folder for a version under a config folder (for tests and diagnostics).</summary>
    internal static string HivePath(string configDirectory, string version) => Path.Combine(configDirectory, "templates", SafeName(version));

    internal static TemplateSource ResolveSource(CliContext context, string version)
    {
        if (context.GetEnvironmentVariable(LocalSourceVariable) is { Length: > 0 } configured)
        {
            var path = context.ResolvePath(configured);
            if (Directory.Exists(path))
            {
                var exact = Path.Combine(path, $"{PackageId}.{version}.nupkg");
                if (File.Exists(exact))
                {
                    return LocalSource(exact);
                }
                var candidates = Directory.GetFiles(path, $"{PackageId}.*.nupkg")
                    .OrderBy(f => f, StringComparer.Ordinal)
                    .ToList();
                if (candidates.Count == 1)
                {
                    return LocalSource(candidates[0]);
                }
                throw candidates.Count == 0
                    ? new CliProblemException(new CliProblem("usage", "templateSourceNotFound",
                        $"{LocalSourceVariable} names {configured}, which has no {PackageId}.{version}.nupkg.",
                        Hint: $"Point {LocalSourceVariable} at the folder with the packed template ({PackageId}.{version}.nupkg), or unset it."))
                    : new CliProblemException(new CliProblem("usage", "templateSourceAmbiguous",
                        $"{LocalSourceVariable} names {configured}, which has several {PackageId} packages and no {PackageId}.{version}.nupkg.",
                        Hint: $"Keep only {PackageId}.{version}.nupkg there, or unset {LocalSourceVariable}."));
            }
            if (File.Exists(path) && path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
            {
                return LocalSource(path);
            }
            throw new CliProblemException(new CliProblem("usage", "templateSourceNotFound",
                $"{LocalSourceVariable} names {configured}, which doesn't exist.",
                Hint: $"Point {LocalSourceVariable} at the folder with the packed template ({PackageId}.{version}.nupkg), or unset it."));
        }
        return new TemplateSource($"{PackageId}@{version}", $"nuget:{version}", $"{PackageId}@{version}", null, null);
    }

    private static TemplateSource LocalSource(string path)
    {
        var file = new FileInfo(path);
        return new TemplateSource(file.FullName, $"file:{file.FullName}", file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
    }

    internal static bool IsComplete(string hive, string version, TemplateSource source)
    {
        var markerPath = Path.Combine(hive, MarkerFileName);
        // dotnet new rewrites its package list on a run too, and leaves it empty when it is killed meanwhile.
        if (!File.Exists(markerPath) || new FileInfo(Path.Combine(hive, "packages.json")) is { Exists: true, Length: 0 })
        {
            return false;
        }
        try
        {
            return JsonNode.Parse(File.ReadAllText(markerPath)) is JsonObject marker
                && (string?)marker["version"] == version
                && (string?)marker["source"] == source.Marker
                && (long?)marker["size"] == source.Size
                && (long?)marker["writeTimeUtcTicks"] == source.WriteTimeUtcTicks;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// An exclusively opened lock file (<see cref="FileShare.None"/>: an advisory lock between processes and threads),
    /// waited for until the deadline. The file stays; deleting it would let two processes lock different files.
    /// </summary>
    private static async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                return new FileStream(path, options);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(Random.Shared.Next(50, 150), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException e)
            {
                throw new CliProblemException(new CliProblem("unavailable", "templateInstallLocked",
                    $"Another aronia process kept the template folder locked for {LockTimeout.TotalMinutes:0} minutes ({e.Message}).",
                    Hint: "Wait for the other aronia command to finish, then run this command again."));
            }
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Its own temporary folder; a leftover is ignored by the marker check.
        }
    }

    internal static string SafeName(string value) =>
        string.Concat(value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));

    internal static async Task<ProcessResult> RunAsync(CliContext context, ProcessCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await context.RunProcess(command, cancellationToken).ConfigureAwait(false);
        if (ChildProcess.IsInterrupted(result.ExitCode))
        {
            throw new OperationCanceledException($"The command was interrupted (exit code {result.ExitCode}).", cancellationToken);
        }
        return result;
    }

    internal static JsonObject Details(ProcessCommand command, ProcessResult result) => new()
    {
        ["command"] = ProcessText.Display(command),
        ["exitCode"] = result.ExitCode,
        ["output"] = result.Output.Trim(),
    };
}

/// <summary>A command or its arguments for messages and the template E2E's logs, quoted so a line could be pasted into a shell.</summary>
internal static class ProcessText
{
    public static string Display(ProcessCommand command) =>
        string.Join(' ', new[] { command.FileName }.Concat(command.Arguments).Select(ShellText.QuoteWords));
}
