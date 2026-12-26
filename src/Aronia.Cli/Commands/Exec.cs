using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>Options most commands that talk to a host share.</summary>
internal static class Common
{
    /// <summary>The environment from aronia.json (or a host URL). Recursive, so it goes anywhere on the line.</summary>
    public static readonly Option<string?> Env = new("--env", "-e")
    {
        Description = "The environment from aronia.json to talk to (or a host URL). Default: ARONIA_ENV, else local, else the only one.",
        HelpName = "name|url",
        Recursive = true,
    };

    public static Option<bool> DryRun() => new("--dry-run") { Description = "Run it and roll it back: show what would happen, keep nothing, and get a confirm token." };

    public static Option<string?> Confirm() => new("--confirm") { Description = "The confirm token from a --dry-run of the same command (publishing and destructive commands need one when not asked on a terminal).", HelpName = "token" };

    public static Option<string?> IdempotencyKey() => new("--idempotency-key") { Description = "Repeating the call with the same key returns the first result instead of acting twice.", HelpName = "key" };

    public static Option<bool> NoWait() => new("--no-wait") { Description = "Return the run (202) instead of following it to its end." };

    public static Option<bool> Full() => new("--full") { Description = "Return long rich-text fields whole in JSON output (they are shortened to a preview otherwise)." };

    public static Option<string?> Changeset() => new("--changeset", "-c") { Description = "Write to (or read through) this changeset instead of the current target.", HelpName = "id" };

    public static Option<bool> Shared() => new("--shared") { Description = "Write to the shared draft, even when the current target is a changeset or an agent runs the CLI." };

    public static Option<string?> Locale() => new("--locale", "-l") { Description = "The locale to read or write.", HelpName = "locale" };

    /// <summary>The call options from the parsed write options of a command.</summary>
    public sealed record WriteOptions(Option<bool> DryRun, Option<string?> Confirm, Option<string?> IdempotencyKey)
    {
        public static WriteOptions Add(Command command)
        {
            var options = new WriteOptions(Common.DryRun(), Common.Confirm(), Common.IdempotencyKey());
            command.Options.Add(options.DryRun);
            command.Options.Add(options.Confirm);
            command.Options.Add(options.IdempotencyKey);
            return options;
        }

        public ExecOptions From(ParseResult parse) => new(parse.GetValue(DryRun), parse.GetValue(Confirm), parse.GetValue(IdempotencyKey));
    }
}

/// <summary>How a command runs an operation: a dry run, a confirm token, an idempotency key, following runs.</summary>
internal sealed record ExecOptions(bool DryRun = false, string? Confirm = null, string? IdempotencyKey = null, bool Wait = true)
{
    /// <summary>Confirm before running, whatever the operation's metadata says (a plan that publishes).</summary>
    public bool ForceConfirmation { get; init; }

    /// <summary>
    /// Whether a dry run's result says the call would change nothing (a plan whose every step is unchanged): then there is
    /// nothing to ask about or run again, and the dry run's result is the answer.
    /// </summary>
    public Func<JsonNode?, bool>? ChangesNothing { get; init; }

    /// <summary>Cancelling ends the wait for the answer to the confirmation (<c>aronia dev</c>'s seed).</summary>
    public bool InterruptiblePrompt { get; init; }
}

/// <summary>
/// Runs operations for commands with the confirmation rules of docs/spec/08-agents.md#confirmations-versus-boundaries:
/// on a terminal, a publishing or destructive operation shows its dry run and asks; elsewhere it needs
/// <c>--confirm &lt;token&gt;</c> from a prior <c>--dry-run</c>, and the CLI runs that dry run itself so the problem it
/// returns carries the token, the dry run's result and the command to repeat.
/// </summary>
internal static class Exec
{
    /// <summary>What stands for a secret in a repeated call's answer: the host never keeps one to give again.</summary>
    public const string SecretShown = "(the secret was shown when the first call with this idempotency key made it, and isn't kept)";

    /// <summary>The secret a create answered with, or null where a repeated call's answer has none.</summary>
    public static string? Secret(JsonNode? data) => (string?)data?["secret"];

    /// <summary>Signs in, binds the operation from the catalog and runs it. Writes the result's meta (dry run, confirm token, write target) to the envelope.</summary>
    public static async Task<CallResult> RunAsync(Connection connection, string operationName, JsonObject input, ExecOptions options, CancellationToken cancellationToken)
    {
        try
        {
            return await CallAsync(connection, operationName, input, options, cancellationToken).ConfigureAwait(false);
        }
        catch (CliProblemException e) when (e.Problem.Reason == "changesetNotOpen" && connection.Target is { } target && target != "shared" && Names(input, target))
        {
            if (await LeaveTargetAsync(connection, e.Problem, target, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                throw new CliProblemException(problem);
            }
            throw;
        }
    }

    private static bool Names(JsonObject input, string changeset) =>
        input["changeset"] is JsonValue id && (string?)id == changeset
        || input["changeset"] is JsonObject plan && (string?)plan["id"] == changeset
        || input["changesets"] is JsonArray layers && layers.Any(l => (string?)l == changeset);

    /// <summary>
    /// The refusal with how to leave the write target, when the target is published or abandoned: it takes no write again.
    /// Null otherwise (a scheduled one can be unscheduled: the host's own advice holds).
    /// </summary>
    private static async Task<CliProblem?> LeaveTargetAsync(Connection connection, CliProblem refused, string target, CancellationToken cancellationToken)
    {
        string? state;
        string then;
        try
        {
            var read = await CallAsync(connection, "changesets.get", new JsonObject { ["changeset"] = target }, new ExecOptions(), cancellationToken).ConfigureAwait(false);
            state = (string?)read.Data?["state"];
            then = await ChangesetCommands.DefaultTargetAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (CliProblemException)
        {
            return null;
        }
        return state is "published" or "abandoned"
            ? refused with
            {
                Hint = $"It is this project's write target ({Invocation.Prefix} cs use), and a {state} changeset takes no more writes. Clear the target, then run the command again: writes go to {then}.",
                Fix = Invocation.Fix($"cs use none --env {connection.Name}"),
            }
            : null;
    }

    private static async Task<CallResult> CallAsync(Connection connection, string operationName, JsonObject input, ExecOptions options, CancellationToken cancellationToken)
    {
        await connection.SignInAsync(cancellationToken).ConfigureAwait(false);
        var catalog = await connection.CatalogAsync(cancellationToken).ConfigureAwait(false);
        var operation = catalog.Get(operationName);
        var output = connection.Output;
        var context = connection.Context;
        var call = new CallOptions
        {
            IdempotencyKey = options.IdempotencyKey,
            Wait = options.Wait,
            Progress = output.IsJson ? null : run => output.Note($"run {(string?)run["id"]}: {(string?)run["state"]} {(int?)run["progress"]?["done"] ?? 0}/{(int?)run["progress"]?["total"] ?? 0}"),
        };

        CallResult result;
        if (options.DryRun || operation.IsRead)
        {
            result = await OperationCaller.CallAsync(connection, operation, input, call with { DryRun = options.DryRun && !operation.IsRead }, cancellationToken).ConfigureAwait(false);
        }
        else if (options.Confirm is { } token)
        {
            result = await OperationCaller.CallAsync(connection, operation, input, call with { ConfirmToken = token }, cancellationToken).ConfigureAwait(false);
        }
        else if (operation.NeedsConfirmation || (options.ForceConfirmation && context.IsInteractive && !context.IsAgent && !output.IsJson))
        {
            result = await ConfirmThenRunAsync(connection, operation, input, call, options, cancellationToken, forced: !operation.NeedsConfirmation).ConfigureAwait(false);
        }
        else
        {
            try
            {
                result = await OperationCaller.CallAsync(connection, operation, input, call, cancellationToken).ConfigureAwait(false);
            }
            catch (CliProblemException e) when (e.Problem.Code == "needs_confirmation")
            {
                // The server asked for confirmation (an agent changing published content, say): the same flow.
                result = await ConfirmThenRunAsync(connection, operation, input, call, options, cancellationToken).ConfigureAwait(false);
            }
        }
        output.DryRun = result.DryRun;
        output.ConfirmToken = result.ConfirmToken;
        if (result.Data?["target"]?["changeset"]?["id"] is JsonValue changeset)
        {
            output.Changeset = (string?)changeset;
        }
        if (result.Data?["warnings"] is JsonArray warnings)
        {
            foreach (var warning in warnings)
            {
                output.Warnings.Add(warning!.DeepClone());
            }
        }
        if (result.Data?["next"] is JsonValue next)
        {
            output.Next = (string?)next;
        }
        return result;
    }

    /// <param name="forced">The command asks a person on a terminal even without a token (a plan that publishes); otherwise a dry run that issues no token means there is nothing to confirm.</param>
    private static async Task<CallResult> ConfirmThenRunAsync(Connection connection, CatalogOperation operation, JsonObject input, CallOptions call, ExecOptions options,
        CancellationToken cancellationToken, bool forced = false)
    {
        var context = connection.Context;
        var output = connection.Output;
        CallResult dry;
        try
        {
            dry = await OperationCaller.CallAsync(connection, operation, input, call with { DryRun = true, Wait = true }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliProblemException e) when (e.Problem.Reason == "notSupported" && context.IsInteractive && !context.IsAgent && !output.IsJson)
        {
            // Too large to dry-run (a plan applied in chunks): ask without a preview.
            dry = new CallResult(new JsonObject { ["preview"] = e.Problem.Message }, true, null, 200);
        }
        if (options.ChangesNothing?.Invoke(dry.Data) == true)
        {
            // The real call would do what the dry run did, which is nothing: don't ask, and don't run it again.
            output.Note($"{operation.Name}: nothing to change.");
            if (dry.Data is JsonObject data && data.ContainsKey("dryRun"))
            {
                data["dryRun"] = false;
            }
            return dry with { DryRun = false, ConfirmToken = null };
        }
        if (dry.ConfirmToken is null && !forced)
        {
            // Nothing to confirm (a move or unpublish recorded in a changeset publishes nothing): run it.
            return await OperationCaller.CallAsync(connection, operation, input, call, cancellationToken).ConfigureAwait(false);
        }
        if (context.IsInteractive && !context.IsAgent && !output.IsJson)
        {
            context.Say($"{operation.Name} would do this ({connection.Name}{(output.Environment?.Kind is { } kind ? ", " + kind : "")}):");
            context.Say(Render.Text(dry.Data, indent: "  "));
            context.Error.Write("Go ahead? [y/N] ");
            var answer = (options.InterruptiblePrompt
                ? await context.ReadAnswerAsync(cancellationToken).ConfigureAwait(false)
                : await context.In.ReadLineAsync(cancellationToken).ConfigureAwait(false))?.Trim().ToLowerInvariant();
            if (answer is not ("y" or "yes"))
            {
                throw new CliProblemException(new CliProblem("cancelled", "notConfirmed", "Not confirmed; nothing changed."));
            }
            return await OperationCaller.CallAsync(connection, operation, input, call with { ConfirmToken = dry.ConfirmToken }, cancellationToken).ConfigureAwait(false);
        }
        if (dry.ConfirmToken is null)
        {
            // Nothing to confirm here (the server issues no token for it): run it.
            return await OperationCaller.CallAsync(connection, operation, input, call, cancellationToken).ConfigureAwait(false);
        }
        // What the dry run warned about (a plan too large to dry-run, say) is the user's to see before confirming, in
        // meta.warnings and as warning lines, not only inside details.dryRun.
        foreach (var warning in dry.Data?["warnings"]?.AsArray() ?? [])
        {
            output.Warnings.Add(warning!.DeepClone());
        }
        var commandLine = Invocation.Command(output.CommandLine);
        throw new CliProblemException(new CliProblem("needs_confirmation", "confirmTokenRequired",
            $"{operation.Name} changes published content or removes data, so it needs confirming. Nothing changed yet.",
            Hint: context.IsAgent
                ? "Show the user details.dryRun and ask. Only if they agree, run the fix command (the token is single use and lasts 10 minutes)."
                : "Review details.dryRun, then repeat the command with --confirm and the token.",
            Fix: CliProblem.Command($"{commandLine} --confirm {dry.ConfirmToken}"),
            Details: new JsonObject { ["confirmToken"] = dry.ConfirmToken, ["dryRun"] = dry.Data?.DeepClone() }));
    }

    /// <summary>Prints a result: the envelope in JSON (long rich text shortened unless <paramref name="full"/>), readable text otherwise.</summary>
    public static int Print(CliOutput output, JsonNode? data, bool full = false, string? text = null)
    {
        output.Result(output.IsJson && !full ? Render.Truncate(data) : data, text ?? Render.Text(data));
        return ExitCodes.Ok;
    }

    /// <summary>Reads an argument that may name a file (<c>@file</c>) or stdin (<c>-</c>).</summary>
    public static string ReadValue(CliContext context, string value)
    {
        if (value == "-")
        {
            return context.In.ReadToEnd();
        }
        if (value.StartsWith('@'))
        {
            var path = context.ResolvePath(value[1..]);
            if (!File.Exists(path))
            {
                throw new CliProblemException(new CliProblem("usage", "fileNotFound", $"There is no file '{value[1..]}'.", Hint: "Paths are relative to the working directory."));
            }
            return File.ReadAllText(path, Encoding.UTF8);
        }
        return value;
    }

    public static JsonObject ParseObject(string text, string what)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? throw new System.Text.Json.JsonException("not an object");
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new CliProblemException(new CliProblem("usage", "badInput", $"{what} must be a JSON object: {e.Message}",
                Hint: "Pass JSON inline ('{\"entry\": \"…\"}'), from a file (@input.json) or from stdin (-)."));
        }
    }
}

/// <summary>Wires a command's action: the output contract around it, and a connection to the environment it names.</summary>
internal static class Verb
{
    public static void Connected(Command command, CliContext context, Func<CliOutput> output, Func<ParseResult, Connection, CancellationToken, Task<int>> body, bool? agent = null) =>
        command.SetAction((parse, cancellationToken) => CliRunner.RunAsync(output(), async () =>
        {
            using var connection = Connection.Open(context, output(), parse.GetValue(Common.Env), agent);
            return await body(parse, connection, cancellationToken).ConfigureAwait(false);
        }, cancellationToken));

    public static void Local(Command command, Func<CliOutput> output, Func<ParseResult, CancellationToken, Task<int>> body) =>
        command.SetAction((parse, cancellationToken) => CliRunner.RunAsync(output(), () => body(parse, cancellationToken), cancellationToken));

    public static Argument<string> Ref(string description = "The entry: its id (a UUID; id@version reads a version, id:locale a locale), or the path or URL of a published page (/docs/routes).") =>
        new("ref") { Description = description };

    /// <summary>Where a write goes: --changeset, else --shared, else the project's current target (aronia cs use), else the server's choice (the shared draft for a person, the per-client changeset for an agent).</summary>
    public static void Target(JsonObject input, Connection connection, string? changeset, bool shared)
    {
        var target = changeset ?? (shared ? "shared" : connection.Target);
        if (target == "shared")
        {
            input["target"] = "shared";
        }
        else if (target is not null)
        {
            input["changeset"] = target;
        }
    }
}
