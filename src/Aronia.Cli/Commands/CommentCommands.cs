using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary><c>aronia comments …</c>: comments on content (docs/spec/15-comments.md), each a thin layer over a comment operation.</summary>
internal static class CommentCommands
{
    public static Command Create(CliContext context, Func<CliOutput> output) =>
        new("comments", "Comments people left on entries: read them, answer them, and mark them fixed in the changeset that holds the change.")
        {
            List(context, output),
            Add(context, output),
            Reply(context, output),
            Fixed(context, output),
            One(context, output, "resolve", "Resolve a comment (comments.resolve): nothing more is to be done. For people, not agents.", "comments.resolve"),
            One(context, output, "reopen", "Open a resolved comment again, or take away the mark that it is fixed (comments.reopen). For people, not agents.", "comments.reopen"),
            Delete(context, output),
        };

    private static Argument<string> Id() => new("comment") { Description = "The comment's id." };

    private static Command List(CliContext context, Func<CliOutput> output)
    {
        var ids = new Argument<string[]>("ids") { Description = "Only these comments.", Arity = ArgumentArity.ZeroOrMore };
        var site = new Option<string?>("--site") { Description = "Only comments on this site's entries, and on shared ones.", HelpName = "site" };
        var entries = new Option<string[]>("--entry") { Description = "Only comments on this entry (repeat it for several, at most 200).", HelpName = "id" };
        var state = new Option<string?>("--state") { Description = "open (the default), resolved or all.", HelpName = "state" };
        var fixedIn = new Option<string?>("--fixed-in") { Description = "Only comments marked as fixed in this changeset.", HelpName = "id" };
        var changeset = new Option<string?>("--changeset", "-c") { Description = "Compare the text with this changeset's drafts, and take in the entries that exist only in it.", HelpName = "id" };
        var limit = new Option<int?>("--limit") { Description = "How many per page (1 to 100, default 50).", HelpName = "n" };
        var cursor = new Option<string?>("--cursor") { Description = "The next page: next of the previous one.", HelpName = "cursor" };
        var command = new Command("list", "List comments (comments.list), open ones unless --state says otherwise, each with its entry, field, quoted words and replies.")
        {
            ids, site, entries, state, fixedIn, changeset, limit, cursor,
        };
        command.Aliases.Add("ls");
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            if (parse.GetValue(ids) is { Length: > 0 } some)
            {
                input["ids"] = new JsonArray([.. some.Select(id => (JsonNode)id)]);
            }
            ContentCommands.Put(input, "site", parse.GetValue(site));
            if (parse.GetValue(entries) is { Length: > 0 } on)
            {
                input["entries"] = new JsonArray([.. on.Select(id => (JsonNode)id)]);
            }
            ContentCommands.Put(input, "state", parse.GetValue(state));
            ContentCommands.Put(input, "fixedIn", parse.GetValue(fixedIn));
            ContentCommands.Put(input, "changeset", parse.GetValue(changeset));
            ContentCommands.Put(input, "cursor", parse.GetValue(cursor));
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            var result = await Exec.RunAsync(connection, "comments.list", input, new ExecOptions(), ct).ConfigureAwait(false);
            var text = new StringBuilder();
            foreach (var item in result.Data?["items"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                text.Append(Text(item)).Append('\n');
            }
            if (result.Data?["next"] is { } next)
            {
                text.Append($"({result.Data["total"]} in all; more: --cursor {next})\n");
            }
            return Exec.Print(output(), result.Data, text: text.Length == 0 ? "(no comments)" : text.ToString().TrimEnd());
        });
        return command;
    }

    private static Command Add(CliContext context, Func<CliOutput> output)
    {
        var entry = new Argument<string>("entry") { Description = "The entry's id." };
        var body = new Argument<string>("text") { Description = "What is wrong, or wanted." };
        var locale = new Option<string?>("--locale", "-l") { Description = "The language it is about.", HelpName = "locale" };
        var path = new Option<string?>("--path") { Description = "The field it is about, components by key: sections[k:7Hq2].headline.", HelpName = "path" };
        var quote = new Option<string?>("--quote") { Description = "The words in the field it is about.", HelpName = "text" };
        var before = new Option<string?>("--before") { Description = "A little of the text right before the quote, to tell equal quotes apart.", HelpName = "text" };
        var after = new Option<string?>("--after") { Description = "A little of the text right after the quote.", HelpName = "text" };
        var changeset = new Option<string?>("--changeset", "-c") { Description = "The changeset to read the entry in, which one that exists only there needs.", HelpName = "id" };
        var command = new Command("add", "Comment on an entry, a field of it, or words in a field (comments.create). It changes nothing in the entry.")
        {
            entry, body, locale, path, quote, before, after, changeset,
        };
        return Write(command, context, output, "comments.create", (parse, connection, ct) =>
        {
            var input = new JsonObject { ["entry"] = parse.GetValue(entry), ["body"] = parse.GetValue(body) };
            foreach (var option in (Option<string?>[])[locale, path, quote, before, after, changeset])
            {
                ContentCommands.Put(input, option.Name.TrimStart('-'), parse.GetValue(option));
            }
            return Task.FromResult(input);
        });
    }

    private static Command Reply(CliContext context, Func<CliOutput> output)
    {
        var comment = Id();
        var body = new Argument<string>("text") { Description = "The answer." };
        return Write(new Command("reply", "Answer a comment (comments.reply), which stays open or resolved as it is.") { comment, body }, context, output, "comments.reply",
            (parse, connection, ct) => Task.FromResult(new JsonObject { ["comment"] = parse.GetValue(comment), ["body"] = parse.GetValue(body) }));
    }

    private static Command Fixed(CliContext context, Func<CliOutput> output)
    {
        var comment = Id();
        var changeset = new Option<string?>("--changeset", "-c") { Description = "The changeset that holds the fix (default: the current target; for an agent, its own changeset).", HelpName = "id" };
        var reply = new Option<string?>("--reply", "-m") { Description = "An answer to write with it.", HelpName = "text" };
        return Write(new Command("fixed", "Mark a comment as fixed in a changeset (comments.markFixed). Publishing the changeset resolves it.") { comment, changeset, reply }, context, output,
            "comments.markFixed", async (parse, connection, ct) =>
            {
                var input = new JsonObject
                {
                    ["comment"] = parse.GetValue(comment),
                    ["changeset"] = await ChangesetCommands.ChangesetAsync(connection, parse.GetValue(changeset), ct).ConfigureAwait(false),
                };
                ContentCommands.Put(input, "reply", parse.GetValue(reply));
                return input;
            });
    }

    private static Command One(CliContext context, Func<CliOutput> output, string name, string description, string operation)
    {
        var comment = Id();
        return Write(new Command(name, description) { comment }, context, output, operation, (parse, connection, ct) => Task.FromResult(new JsonObject { ["comment"] = parse.GetValue(comment) }));
    }

    private static Command Delete(CliContext context, Func<CliOutput> output)
    {
        var comment = Id();
        var reply = new Option<string?>("--reply") { Description = "Delete only this reply of it.", HelpName = "id" };
        return Write(new Command("delete", "Delete a comment with its replies, or one reply (comments.delete): yours, or anyone's with users.manage. An agent confirms it first.") { comment, reply }, context, output,
            "comments.delete", (parse, connection, ct) =>
            {
                var input = new JsonObject { ["comment"] = parse.GetValue(comment) };
                ContentCommands.Put(input, "reply", parse.GetValue(reply));
                return Task.FromResult(input);
            });
    }

    private static Command Write(Command command, CliContext context, Func<CliOutput> output, string operation, Func<ParseResult, Connection, CancellationToken, Task<JsonObject>> input)
    {
        var options = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, operation, await input(parse, connection, ct).ConfigureAwait(false), options.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: result.Data is JsonObject { } comment && comment.ContainsKey("body") ? Text(comment) : null);
        });
        return command;
    }

    private static string Text(JsonObject comment)
    {
        var (entry, anchor) = (comment["entry"], comment["anchor"]);
        var text = new StringBuilder($"{comment["id"]}  {comment["state"]}{(comment["fixedIn"] is { } fix ? $", fixed in {fix["changeset"] ?? "a changeset"}" : "")}{((bool?)comment["textChanged"] == true ? "  (the text has changed)" : "")}\n");
        text.Append($"  {entry?["id"]}  {entry?["type"]}  {entry?["title"]}{(entry?["address"] is { } address ? $"  {address}" : "")}\n");
        if (anchor?["path"] is not null || anchor?["locale"] is not null)
        {
            text.Append($"  {anchor["path"]}{(anchor["locale"] is { } locale ? $" ({locale})" : "")}{(anchor["quote"] is { } quote ? $": \"{quote}\"" : "")}\n");
        }
        text.Append($"  {Who(comment)}: {comment["body"]}");
        foreach (var reply in comment["replies"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            text.Append($"\n    {reply["id"]}  {Who(reply)}: {reply["body"]}");
        }
        return text.ToString();
    }

    private static string Who(JsonObject written) => $"{written["author"]?["name"] ?? written["author"]?["id"]}{((bool?)written["agent"] == true ? " (agent)" : "")}";
}
