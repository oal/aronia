using System.CommandLine;
using System.Text;

namespace Aronia.Cli.Skill;

/// <summary>
/// docs/reference/cli.md, generated from the command tree: every command with its arguments, description and options,
/// each option named next to its command (docs/spec/11-dx-testing.md#docs-as-tested-artifacts). A test keeps it current.
/// </summary>
internal static class CliReference
{
    public static string Generate(Command root)
    {
        var text = new StringBuilder("# aronia CLI reference\n\n");
        text.Append("Generated from the CLI's command tree; `ARONIA_UPDATE_SNAPSHOTS=1 dotnet test tests/Aronia.Cli.IntegrationTests` regenerates it, and a test fails while it is stale. ");
        text.Append("The output contract, exit codes and confirmation rules are in [08 Agents](../spec/08-agents.md#cli).\n\n");
        text.Append("Options on every command: ");
        text.Append(string.Join(", ", root.Options.Where(o => o.Recursive || o is System.CommandLine.Help.HelpOption || o is VersionOption).Select(o => $"`{o.Name}` ({EscapeText(Describe(o))})")));
        text.Append(".\n");
        foreach (var (path, command) in CommandTree.Walk(root))
        {
            var arguments = string.Concat(command.Arguments.Select(a => a.Arity.MaximumNumberOfValues > 1 ? $" [{a.Name}…]" : a.Arity.MinimumNumberOfValues == 0 ? $" [{a.Name}]" : $" <{a.Name}>"));
            text.Append($"\n## `{path}{arguments}`\n\n{EscapeText(command.Description ?? "")}\n");
            if (command.Subcommands.Count > 0)
            {
                text.Append($"\nSubcommands: {string.Join(", ", command.Subcommands.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => $"`{c.Name}`"))}.\n");
            }
            var options = command.Options.Where(o => !o.Recursive && o is not System.CommandLine.Help.HelpOption).ToList();
            if (options.Count > 0)
            {
                text.Append("\n| Option | Description |\n|---|---|\n");
                foreach (var option in options)
                {
                    var names = string.Join(", ", option.Aliases.Prepend(option.Name).Distinct(StringComparer.Ordinal).Select(n => $"`{n}`"));
                    var value = option.HelpName is { } help ? $" `<{help.Replace("|", "\\|", StringComparison.Ordinal)}>`" : "";
                    text.Append($"| {names}{value} | {EscapeCell(Describe(option))}{(option.Required ? " Required." : "")} |\n");
                }
            }
        }
        return text.ToString();
    }

    private static string Describe(Option option) => option.Description ?? (option is VersionOption ? "Show the version." : option is System.CommandLine.Help.HelpOption ? "Show help." : "");

    private static string EscapeText(string value) => value.Replace("<", "\\<", StringComparison.Ordinal);

    private static string EscapeCell(string value) => EscapeText(value).Replace("|", "\\|", StringComparison.Ordinal);
}
