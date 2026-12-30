using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>An entry's history (docs/spec/08-agents.md#commands-outline): list and read versions, save a checkpoint, restore a version into a draft.</summary>
internal static class HistoryCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return History(context, output);
        yield return Checkpoint(context, output);
        yield return RestoreVersion(context, output);
    }

    private static Command History(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref("The entry's id.");
        var version = new Argument<string?>("version") { Description = "Read this version (published or a checkpoint) with its fields (entries.getVersion).", Arity = ArgumentArity.ZeroOrOne };
        var locale = new Option<string?>("--locale", "-l") { Description = "Only one part's versions: invariant, or a locale.", HelpName = "locale" };
        var kind = new Option<string?>("--kind") { Description = "published or checkpoint (both when left out).", HelpName = "kind" };
        var changeset = new Option<string?>("--changeset", "-c") { Description = "Only the checkpoints of this changeset's drafts.", HelpName = "id" };
        var shared = new Option<bool>("--shared") { Description = "Don't look in the current target or an agent's own changeset for an entry that exists only there." };
        var limit = new Option<int?>("--limit") { Description = "How many per page (1 to 100, default 20).", HelpName = "n" };
        var cursor = new Option<string?>("--cursor") { Description = "The next page: meta.next of the previous one.", HelpName = "cursor" };
        var command = new Command("history", "An entry's history (entries.versions), newest first: published versions and draft checkpoints (saves, the autosave history) with who and when. With a version, read that one (entries.getVersion). An entry that exists only in the current target's changeset, or an agent's own, is found there.")
        {
            reference, version, locale, kind, changeset, shared, limit, cursor,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var entry = parse.GetValue(reference)!;
            if (parse.GetValue(version) is { } id)
            {
                var read = await Exec.RunAsync(connection, "entries.getVersion", new JsonObject { ["entry"] = entry, ["version"] = id }, new ExecOptions(), ct).ConfigureAwait(false);
                return Exec.Print(output(), read.Data);
            }
            var input = new JsonObject { ["entry"] = entry };
            ContentCommands.Put(input, "locale", parse.GetValue(locale));
            ContentCommands.Put(input, "kind", parse.GetValue(kind));
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            ContentCommands.Put(input, "cursor", parse.GetValue(cursor));
            var explicitChangeset = parse.GetValue(changeset);
            var readShared = parse.GetValue(shared);
            string? changesetUsed = null;
            CallResult result;
            if (explicitChangeset is not null || readShared)
            {
                changesetUsed = await ContentCommands.ChangesetForReadAsync(connection, explicitChangeset, readShared, ct).ConfigureAwait(false);
                ContentCommands.Put(input, "changeset", changesetUsed);
                result = await Exec.RunAsync(connection, "entries.versions", input, new ExecOptions(), ct).ConfigureAwait(false);
            }
            else
            {
                var target = await ContentCommands.ChangesetForReadAsync(connection, null, false, ct).ConfigureAwait(false);
                try
                {
                    // Asking by id keeps published and shared versions (and checkpoints of every layer); a
                    // changeset filter returns only that changeset's checkpoints.
                    result = await Exec.RunAsync(connection, "entries.versions", input, new ExecOptions(), ct).ConfigureAwait(false);
                }
                catch (CliProblemException e) when (target is not null && e.Problem.Code == "not_found" && e.Problem.Reason == "entry")
                {
                    // An entry created in the agent's (or current target's) changeset exists only there.
                    changesetUsed = target;
                    input["changeset"] = target;
                    result = await Exec.RunAsync(connection, "entries.versions", input, new ExecOptions(), ct).ConfigureAwait(false);
                }
            }
            if (changesetUsed is not null)
            {
                output().Changeset = changesetUsed;
            }
            var text = new StringBuilder();
            foreach (var item in result.Data?["items"]?.AsArray() ?? [])
            {
                var what = (string?)item!["kind"] == "published" ? "published" : $"{item["reason"]}";
                var part = (string?)item["locale"] ?? "invariant";
                var layer = item["changeset"] is { } cs ? $"  changeset {cs}" : "";
                var current = (bool?)item["current"] == true ? "  (current)" : "";
                var note = item["note"] is { } n2 ? $"  \"{n2}\"" : "";
                text.Append($"{item["id"]}  #{item["number"]} {part}  {what}{current}  {item["createdAt"]}  {item["actor"]?["id"]}{layer}{note}\n");
            }
            if (result.Data?["next"] is { } next)
            {
                text.Append($"(more: --cursor {next})\n");
            }
            return Exec.Print(output(), result.Data, text: text.Length == 0 ? "(no versions)" : text.ToString().TrimEnd());
        });
        return command;
    }

    private static Command Checkpoint(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref("The entry's id.");
        var note = new Option<string?>("--note", "-m") { Description = "A note for the history.", HelpName = "text" };
        var locale = Common.Locale();
        var changeset = Common.Changeset();
        var shared = Common.Shared();
        var command = new Command("checkpoint", "Save a checkpoint of an entry's draft in the current write target (drafts.checkpoint): a copy in its history that restore-version can bring back.")
        {
            reference, note, locale, changeset, shared,
        };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["entry"] = parse.GetValue(reference) };
            ContentCommands.Put(input, "note", parse.GetValue(note));
            ContentCommands.Put(input, "locale", parse.GetValue(locale));
            Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
            var result = await Exec.RunAsync(connection, "drafts.checkpoint", input, write.From(parse), ct).ConfigureAwait(false);
            var text = new StringBuilder();
            foreach (var item in result.Data?["versions"]?.AsArray() ?? [])
            {
                text.Append($"{item!["id"]}  #{item["number"]} {(string?)item["locale"] ?? "invariant"}  saved\n");
            }
            return Exec.Print(output(), result.Data, text: text.ToString().TrimEnd());
        });
        return command;
    }

    private static Command RestoreVersion(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref("The entry's id.");
        var version = new Argument<string>("version") { Description = "The version to restore (from aronia history)." };
        var with = new Option<string?>("--with") { Description = "The version of the entry's other part (a language's beside the shared fields') to restore in the same write.", HelpName = "version" };
        var fields = new Option<string[]>("--field", "-f") { Description = "Only these fields (repeat it for several).", HelpName = "field", AllowMultipleArgumentsPerToken = true };
        var changeset = Common.Changeset();
        var shared = Common.Shared();
        var command = new Command("restore-version", "Write an earlier version's values into a draft in the current write target (entries.restoreVersion). Nothing is published or changed in place.")
        {
            reference, version, with, fields, changeset, shared,
        };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["entry"] = parse.GetValue(reference), ["version"] = parse.GetValue(version) };
            ContentCommands.Put(input, "with", parse.GetValue(with));
            if (parse.GetValue(fields) is { Length: > 0 } list)
            {
                input["fields"] = new JsonArray([.. list.Select(f => (JsonNode)f)]);
            }
            Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
            var result = await Exec.RunAsync(connection, "entries.restoreVersion", input, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: ContentCommands.WriteText(result.Data));
        });
        return command;
    }
}
