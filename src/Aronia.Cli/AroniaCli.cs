using System.CommandLine;
using System.CommandLine.Help;
using System.Text.Json.Nodes;
using Aronia.Cli.Codegen;
using Aronia.Cli.Output;

namespace Aronia.Cli;

/// <summary>The <c>aronia</c> command tree and its entry point.</summary>
internal static class AroniaCli
{
    /// <summary>
    /// Parsing rules for every entry point: response files are off, so an argument that starts with <c>@</c> reaches
    /// Aronia's own <c>@file</c> reading instead of being replaced with a file's words.
    /// </summary>
    internal static readonly ParserConfiguration Parser = new() { ResponseFileTokenReplacer = null };

    private const string Description = """
        aronia: the Aronia CLI, for people and coding agents.

        Output: readable text on a terminal; one line of JSON when piped, or with --json / --jsonl.
          {"ok":true,"data":{…},"meta":{…}}  or  {"ok":false,"error":{"code","reason","message","hint","fix","details"},"meta":{…}}
        Exit codes: 0 ok, 1 usage or internal, 2 not found, 3 refused, 4 unreachable, 5 conflict or validation,
          6 needs confirmation, 8 unauthenticated, 130 cancelled.
        Configuration: aronia.json at the project root (environments by URL, the model project, the codegen output,
          the seed plan, the preview URL). Sign in with aronia login; --env picks the environment.
        Refs: entries by id (a UUID); id@version reads a published version, id:locale a locale. Components by key.
        Writes: drafts in the current target (aronia cs use), --changeset or --shared; an agent's go to its
          per-client changeset. Every write result says where it went (meta.changeset).
        Safety: publishing and destructive commands show their dry run and ask on a terminal; elsewhere they fail
          with exit code 6 and a fix carrying --confirm <token>. Agents show the user the dry run and confirm only
          after they agree. A refusal (exit code 3) is final: report its reason and hint, never work around it.
        Everything else: aronia ops lists every operation; aronia op <name> --input '{…}' runs one.
        """;

    public static async Task<int> RunAsync(string[] args, CliContext context, CancellationToken cancellationToken = default)
    {
        Invocation.Use(context);
        var json = new Option<bool>("--json") { Description = "Write one line of JSON (the default when stdout isn't a terminal).", Recursive = true };
        var jsonl = new Option<bool>("--jsonl") { Description = "Write one line of JSON per result.", Recursive = true };
        var text = new Option<bool>("--text") { Description = "Write readable text, even when piped.", Recursive = true };

        CliOutput? output = null;
        CliOutput Output() => output!;

        var root = Build(context, Output, json, jsonl, text);

        var parse = root.Parse(args.Length == 0 ? ["--help"] : args, Parser);
        output = new CliOutput(context, CliOutput.Choose(parse.GetValue(json), parse.GetValue(jsonl), parse.GetValue(text), context.IsTerminal))
        {
            CommandLine = string.Join(' ', args.Select(ShellText.QuoteWords)),
            ExplicitFormat = parse.GetValue(json) || parse.GetValue(jsonl) || parse.GetValue(text),
        };

        var formats = new[] { parse.GetValue(json), parse.GetValue(jsonl), parse.GetValue(text) }.Count(f => f);
        if (formats > 1)
        {
            var problem = new CliProblem("usage", "conflictingOptions", "Pass at most one of --json, --jsonl and --text.",
                Hint: "Without any of them, the output is text on a terminal and JSON when piped.");
            output.Problem(problem);
            return problem.ExitCode;
        }
        if (parse.Errors.Count > 0)
        {
            var problem = UsageProblem(parse);
            output.Problem(problem);
            return problem.ExitCode;
        }
        var configuration = new InvocationConfiguration { Output = context.Out, Error = context.Error };
        if (parse.CommandResult.Command is { Name: "dev" } command && command.Parents.Contains(root))
        {
            // Dev's cleanup can take longer than System.CommandLine's two-second termination timeout: wait for it,
            // print how to end it at once, and end it at once on a second signal.
            configuration.ProcessTerminationTimeout = null;
            return await Commands.DevTermination.RunAsync(parse, configuration, context, cancellationToken).ConfigureAwait(false);
        }
        if (parse.CommandResult.Command is { Name: "new" } newCommand && newCommand.Parents.Contains(root))
        {
            // `new` waits for an `aronia dev` it started: System.CommandLine's two-second termination timeout would
            // return the shell first. Infinite still cancels the setup steps (install, create, restore) on Ctrl+C.
            configuration.ProcessTerminationTimeout = Timeout.InfiniteTimeSpan;
        }
        return await parse.InvokeAsync(configuration, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The command tree. The docs tests, the skill and the CLI reference walk it too.</summary>
    internal static Command Build(CliContext context, Func<CliOutput> output, Option<bool>? json = null, Option<bool>? jsonl = null, Option<bool>? text = null)
    {
        json ??= new Option<bool>("--json") { Description = "Write one line of JSON (the default when stdout isn't a terminal).", Recursive = true };
        jsonl ??= new Option<bool>("--jsonl") { Description = "Write one line of JSON per result.", Recursive = true };
        text ??= new Option<bool>("--text") { Description = "Write readable text, even when piped.", Recursive = true };
        // A plain command named "aronia" rather than a RootCommand, whose name comes from the process (testhost,
        // dotnet): help and usage lines always say aronia.
        var root = new Command("aronia", Description) { json, jsonl, text, Commands.Common.Env, new HelpOption(), new VersionOption() };
        Command Root() => root;
        root.Subcommands.Add(CodegenCommand.Create(context, output));
        root.Subcommands.Add(Commands.NewCommand.Create(context, output));
        foreach (var command in Commands.AccessCommands.Create(context, output)
            .Concat(Commands.ContentCommands.Create(context, output))
            .Concat(Commands.HistoryCommands.Create(context, output))
            .Concat(Commands.OpCommands.Create(context, output))
            .Concat(Commands.PlanCommands.Create(context, output))
            .Concat(Commands.PlatformCommands.Create(context, output))
            .Concat(Commands.GraphQLCommands.Create(context, output))
            .Concat(Commands.SyncCommands.Create(context, output)))
        {
            root.Subcommands.Add(command);
        }
        root.Subcommands.Add(Commands.ChangesetCommands.Create(context, output));
        root.Subcommands.Add(Commands.CommentCommands.Create(context, output));
        root.Subcommands.Add(Commands.SchemaCommands.Create(context, output));
        root.Subcommands.Add(Commands.DoctorCommand.Create(context, output, Root));
        root.Subcommands.Add(Commands.DocsCommands.Create(context, output));
        root.Subcommands.Add(Commands.DevCommand.Create(context, output, Root));
        root.Subcommands.Add(Skill.SkillCommands.Create(context, output, Root));
        root.Subcommands.Add(Mcp.McpCommand.Create(context, Root));
        return root;
    }

    /// <summary>A parse error as a usage problem, with "did you mean" for an unknown command or option.</summary>
    private static CliProblem UsageProblem(ParseResult parse)
    {
        var command = parse.CommandResult.Command;
        var candidates = command.Subcommands.Select(c => c.Name)
            .Concat(AllOptions(parse.CommandResult).SelectMany(o => o.Aliases.Prepend(o.Name)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var unmatched = parse.UnmatchedTokens.FirstOrDefault();
        var suggestion = unmatched is null ? null : Suggestions.Closest(unmatched, candidates);
        var path = string.Join(" ", CommandPath(parse.CommandResult));
        var message = unmatched is null
            ? string.Join(" ", parse.Errors.Select(e => e.Message))
            : unmatched.StartsWith('-') ? $"Unknown option '{unmatched}'." : $"Unknown command or argument '{unmatched}'.";
        var details = new JsonObject
        {
            ["errors"] = new JsonArray([.. parse.Errors.Select(e => (JsonNode)e.Message)]),
            ["suggestions"] = new JsonArray(suggestion is null ? [] : [(JsonNode)suggestion]),
        };
        return new CliProblem(
            "usage",
            unmatched is null ? "badInput" : unmatched.StartsWith('-') ? "unknownOption" : "unknownCommand",
            message,
            Hint: suggestion is not null ? $"Did you mean '{suggestion}'? See {path} --help." : $"See {path} --help.",
            Fix: suggestion is not null && unmatched is not null && !unmatched.StartsWith('-') ? CliProblem.Command($"{path} {suggestion}") : null,
            Details: details);
    }

    private static IEnumerable<Option> AllOptions(System.CommandLine.Parsing.CommandResult result)
    {
        for (System.CommandLine.Parsing.SymbolResult? current = result; current is not null; current = current.Parent)
        {
            if (current is System.CommandLine.Parsing.CommandResult commandResult)
            {
                foreach (var option in commandResult.Command.Options)
                {
                    yield return option;
                }
            }
        }
    }

    private static IEnumerable<string> CommandPath(System.CommandLine.Parsing.CommandResult result)
    {
        var names = new Stack<string>();
        for (System.CommandLine.Parsing.SymbolResult? current = result; current is not null; current = current.Parent)
        {
            if (current is System.CommandLine.Parsing.CommandResult commandResult)
            {
                names.Push(commandResult.Parent is null ? Invocation.Prefix : commandResult.Command.Name);
            }
        }
        return names;
    }
}
