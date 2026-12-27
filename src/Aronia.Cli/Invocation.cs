using System.Text.Json.Nodes;

namespace Aronia.Cli;

/// <summary>
/// How this CLI was started, which every command it prints for someone to run begins with (a problem's <c>fix</c>, the
/// confirm flow's command line, hints, doctor's fixes), so a printed command runs as it is
/// (docs/spec/08-agents.md#output-contract): <c>dotnet aronia</c> when the <c>dotnet</c> host runs it (a local .NET
/// tool, as in a <c>dotnet new aronia</c> project, where <c>aronia</c> isn't on the PATH), <c>npx aronia-cms</c> from the
/// npm wrapper (which says so in <c>ARONIA_COMMAND</c>), and <c>aronia</c> otherwise (the native binary, or a global
/// tool's shim). <c>ARONIA_COMMAND</c> overrides it.
/// </summary>
/// <remarks>
/// <see cref="AroniaCli.RunAsync"/> sets it for the command it runs, from that run's <see cref="CliContext"/>, so tests
/// running the CLI in parallel each see their own. Outside a run (a generator called directly) it is <c>aronia</c>.
/// </remarks>
internal static class Invocation
{
    private const string Plain = "aronia";

    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>The command that starts the CLI: <c>aronia</c>, <c>dotnet aronia</c>, <c>npx aronia-cms</c> or <c>ARONIA_COMMAND</c>.</summary>
    public static string Prefix => Current.Value ?? Plain;

    /// <summary>A command line to print: the prefix, then the arguments (<c>login --env local</c>).</summary>
    public static string Command(string arguments) => arguments.Length == 0 ? Prefix : $"{Prefix} {arguments}";

    /// <summary>A problem's or finding's <c>fix</c>: <c>{ "command": "… arguments" }</c>.</summary>
    public static JsonObject Fix(string arguments) => CliProblem.Command(Command(arguments));

    /// <summary>
    /// The command that updates this CLI, fitting how it was started: the project's local tool
    /// (<c>dotnet aronia</c>), a global tool (<c>aronia</c>) or the npm package (<c>npx aronia-cms</c>), with a version
    /// to install when given. Without one, a prerelease of the CLI (<paramref name="current"/>, else this one) asks for
    /// prereleases too, which <c>dotnet tool</c> otherwise doesn't find. A custom <c>ARONIA_COMMAND</c> gets prose to
    /// update the CLI, whose install is unknown.
    /// </summary>
    public static string UpdateCommand(string? version = null, string? current = null) => Prefix switch
    {
        "dotnet aronia" => version is null ? "dotnet tool update --local aronia.cli" + Prerelease(current) : $"dotnet tool update --local aronia.cli --version {version}",
        Plain => version is null ? "dotnet tool update -g Aronia.Cli" + Prerelease(current) : $"dotnet tool update -g Aronia.Cli --version {version}",
        "npx aronia-cms" => version is null ? "npm install --save-exact aronia-cms" : $"npm install --save-exact aronia-cms@{version}",
        _ => version is null ? "update the CLI" : $"update the CLI to Aronia {version}",
    };

    private static string Prerelease(string? current) =>
        (current ?? Output.CliOutput.Version).Split('+')[0].Contains('-', StringComparison.Ordinal) ? " --prerelease" : "";

    /// <summary>Makes <see cref="Prefix"/> the given run's, for the rest of the run.</summary>
    internal static void Use(CliContext context) => Current.Value = Detect(context.GetEnvironmentVariable, context.ProcessPath);

    /// <summary>
    /// <c>ARONIA_COMMAND</c> when set; else <c>dotnet aronia</c> when the process is the <c>dotnet</c> host (a .NET tool
    /// run with <c>dotnet aronia</c>: a global tool's shim and the native binary are processes of their own); else
    /// <c>aronia</c>.
    /// </summary>
    internal static string Detect(Func<string, string?> getEnvironmentVariable, string? processPath)
    {
        if (getEnvironmentVariable("ARONIA_COMMAND")?.Trim() is { Length: > 0 } configured)
        {
            return configured;
        }
        var process = processPath is null ? null : Path.GetFileNameWithoutExtension(processPath.Replace('\\', '/').Split('/')[^1]);
        return string.Equals(process, "dotnet", StringComparison.OrdinalIgnoreCase) ? "dotnet aronia" : Plain;
    }
}
