using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary><c>aronia cs …</c>: changesets (docs/spec/08-agents.md#commands-outline), each a thin layer over a changeset operation.</summary>
internal static class ChangesetCommands
{
    public static Command Create(CliContext context, Func<CliOutput> output)
    {
        var cs = new Command("cs", "Changesets: planned, reviewable changes published together.");

        var title = new Argument<string>("title") { Description = "What the changes are for." };
        var description = new Option<string?>("--description") { Description = "A longer description.", HelpName = "text" };
        var use = new Option<bool>("--use") { Description = "Make it this project's write target (as cs use does)." };
        var create = new Command("new", "Create a changeset (changesets.create).") { title, description, use };
        var createWrite = Common.WriteOptions.Add(create);
        Verb.Connected(create, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["title"] = parse.GetValue(title) };
            ContentCommands.Put(input, "description", parse.GetValue(description));
            var result = await Exec.RunAsync(connection, "changesets.create", input, createWrite.From(parse), ct).ConfigureAwait(false);
            if (parse.GetValue(use) && !result.DryRun && (string?)result.Data?["id"] is { } id)
            {
                SetTarget(connection, id);
            }
            return Exec.Print(output(), result.Data, text: $"{result.Data?["id"]}  {Render.ChangesetName(result.Data)}  [{result.Data?["state"]}]");
        });
        cs.Subcommands.Add(create);

        var state = new Option<string?>("--state") { Description = "Only changesets in this state (open, in_review, approved, scheduled, publishing, published, failed, abandoned).", HelpName = "state" };
        var every = new Option<bool>("--all") { Description = "Every changeset, published and abandoned ones too." };
        var limit = new Option<int?>("--limit") { Description = "How many.", HelpName = "n" };
        var inSite = new Option<string?>("--site") { Description = "Only changesets that touch an entry of this site (shared entries belong to none).", HelpName = "site" };
        var list = new Command("ls", "List the changesets still under way (changesets.list with finished=false): not published or abandoned, most recently updated first. --all lists every one, --state one state, --site those touching one site.")
        {
            state, every, limit, inSite,
        };
        list.Aliases.Add("list");
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            var all = parse.GetValue(every);
            if (parse.GetValue(state) is { } only)
            {
                input["state"] = only;
            }
            else if (!all)
            {
                input["finished"] = false;
            }
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            if (parse.GetValue(inSite) is { } siteId)
            {
                input["site"] = siteId;
            }
            var result = await Exec.RunAsync(connection, "changesets.list", input, new ExecOptions(), ct).ConfigureAwait(false);
            var current = connection.Target;
            var text = new StringBuilder();
            foreach (var item in result.Data?["items"]?.AsArray() ?? [])
            {
                text.Append($"{((string?)item!["id"] == current ? "*" : " ")} {item["id"]}  {item["kind"],-8} {item["state"],-10} {Render.ChangesetName(item)}\n");
            }
            return Exec.Print(output(), result.Data, text: text.Length > 0 ? text.ToString().TrimEnd()
                : input.ContainsKey("finished") ? "(no changesets under way; --all lists published and abandoned ones too)" : "(no changesets)");
        });
        cs.Subcommands.Add(list);

        cs.Subcommands.Add(Simple(context, output, "show", "Show a changeset (changesets.get): its state, entries and structural changes.", "changesets.get"));
        cs.Subcommands.Add(Diff(context, output));
        cs.Subcommands.Add(Validate(context, output));
        cs.Subcommands.Add(Simple(context, output, "publish", "Publish a changeset (changesets.publish): every change in one transaction. Confirmed first; clears the write target when it was this changeset.", "changesets.publish", write: true));
        cs.Subcommands.Add(Simple(context, output, "abandon", "Abandon a changeset (changesets.abandon): its drafts are discarded and the entries created in it removed, for good. Confirmed first; clears the write target when it was this changeset.", "changesets.abandon", write: true));
        cs.Subcommands.Add(Simple(context, output, "unschedule", "Take a scheduled changeset off the schedule (changesets.unschedule).", "changesets.unschedule", write: true));

        var target = new Argument<string>("changeset") { Description = "A changeset id, shared for the shared draft, or none for no target (a person's writes then go to the shared draft, an agent's to its own changeset)." };
        var useCommand = new Command("use", "Set this project's write target in the environment: a changeset, shared, or none. Remembered per project and environment, outside the repository.") { target };
        Verb.Connected(useCommand, context, output, async (parse, connection, ct) =>
        {
            var value = parse.GetValue(target)!;
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new CliProblemException(new CliProblem("usage", "noChangeset", "Name the changeset, shared or none.", Hint: $"List them with {Invocation.Prefix} cs ls.", Fix: Invocation.Fix("cs ls")));
            }
            if (value == "none")
            {
                var none = await DefaultTargetAsync(connection, ct).ConfigureAwait(false);
                SetTarget(connection, null);
                return Exec.Print(output(), new JsonObject { ["target"] = null }, text: $"No write target: writes go to {none}.");
            }
            if (value != "shared")
            {
                var result = await Exec.RunAsync(connection, "changesets.get", new JsonObject { ["changeset"] = value }, new ExecOptions(), ct).ConfigureAwait(false);
                value = (string?)result.Data?["id"] ?? value;
            }
            else
            {
                await connection.MetaAsync(ct).ConfigureAwait(false);
            }
            SetTarget(connection, value);
            output().Changeset = value == "shared" ? null : value;
            return Exec.Print(output(), new JsonObject { ["target"] = value }, text: value == "shared" ? "Writes go to the shared draft." : $"Writes go to changeset {value}.");
        });
        cs.Subcommands.Add(useCommand);

        var changesetArg = new Argument<string?>("changeset") { Description = "The changeset (default: the current target; for an agent, its own changeset).", Arity = ArgumentArity.ZeroOrOne };
        var reference = new Argument<string>("ref") { Description = "The entry's id." };
        var from = new Option<string?>("--from") { Description = "Fork from shared (the shared draft, the default) or published.", HelpName = "shared|published" };
        var add = new Command("add", "Add an entry to a changeset (changesets.addEntry): its parts are forked into it.") { reference, changesetArg, from };
        var addWrite = Common.WriteOptions.Add(add);
        Verb.Connected(add, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["changeset"] = await ChangesetAsync(connection, parse.GetValue(changesetArg), ct).ConfigureAwait(false), ["entry"] = parse.GetValue(reference) };
            ContentCommands.Put(input, "from", parse.GetValue(from));
            var result = await Exec.RunAsync(connection, "changesets.addEntry", input, addWrite.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data);
        });
        cs.Subcommands.Add(add);

        var at = new Option<string>("--at") { Description = "When to publish it: an ISO 8601 time, such as 2027-03-01T09:00:00Z (without an offset, your local time).", HelpName = "time", Required = true };
        var schedule = new Command("schedule", "Schedule a changeset to publish at a time (changesets.schedule). Confirmed first.") { changesetArg, at };
        var scheduleWrite = Common.WriteOptions.Add(schedule);
        Verb.Connected(schedule, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["changeset"] = await ChangesetAsync(connection, parse.GetValue(changesetArg), ct).ConfigureAwait(false), ["publishAt"] = parse.GetValue(at) };
            var result = await Exec.RunAsync(connection, "changesets.schedule", input, scheduleWrite.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data);
        });
        cs.Subcommands.Add(schedule);

        var comment = new Option<string?>("--comment") { Description = "A note for the reviewer.", HelpName = "text" };
        var review = new Command("review", "Ask for a review (changesets.requestReview): validated, a checkpoint kept of each draft, then in_review; prints the approval page a person approves on.")
        {
            changesetArg, comment,
        };
        var reviewWrite = Common.WriteOptions.Add(review);
        Verb.Connected(review, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["changeset"] = await ChangesetAsync(connection, parse.GetValue(changesetArg), ct).ConfigureAwait(false) };
            ContentCommands.Put(input, "comment", parse.GetValue(comment));
            var result = await Exec.RunAsync(connection, "changesets.requestReview", input, reviewWrite.From(parse), ct).ConfigureAwait(false);
            var url = ApprovalUrl(connection, result.Data);
            if (result.Data is JsonObject data && url is not null)
            {
                data["approvalUrl"] = url;
            }
            return Exec.Print(output(), result.Data, text: $"{result.Data?["id"]}  [{result.Data?["state"]}]{(url is null ? "" : $"\nA person approves it at {url}")}");
        });
        cs.Subcommands.Add(review);

        var noBrowser = new Option<bool>("--no-browser") { Description = "Print the approval page's address instead of opening it." };
        var approve = new Command("approve",
            "Open a changeset's approval page in the browser, where a person approves it with their passkey. The CLI itself can't approve: approving needs a person's step-up in a browser session.")
        {
            changesetArg, noBrowser,
        };
        Verb.Connected(approve, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, "changesets.get", new JsonObject { ["changeset"] = await ChangesetAsync(connection, parse.GetValue(changesetArg), ct).ConfigureAwait(false) }, new ExecOptions(), ct)
                .ConfigureAwait(false);
            var url = ApprovalUrl(connection, result.Data) ?? throw HostAddresses.Elsewhere(connection.BaseUrl, "an approval page");
            var opened = !parse.GetValue(noBrowser) && context.OpenBrowser(url);
            var data = new JsonObject
            {
                ["changeset"] = result.Data?["id"]?.DeepClone(),
                ["state"] = result.Data?["state"]?.DeepClone(),
                ["contentHash"] = result.Data?["contentHash"]?.DeepClone(),
                ["approvalUrl"] = url,
                ["opened"] = opened,
            };
            return Exec.Print(output(), data, text: opened ? $"Opened {url}: approve it there with your passkey." : $"Approve it in a browser: {url}");
        });
        cs.Subcommands.Add(approve);

        var reason = new Option<string>("--comment") { Description = "Why: what to change.", HelpName = "text", Required = true };
        var reject = new Command("reject", "Send a changeset under review back to open with a comment (changesets.reject).") { changesetArg, reason };
        var rejectWrite = Common.WriteOptions.Add(reject);
        Verb.Connected(reject, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["changeset"] = await ChangesetAsync(connection, parse.GetValue(changesetArg), ct).ConfigureAwait(false), ["comment"] = parse.GetValue(reason) };
            var result = await Exec.RunAsync(connection, "changesets.reject", input, rejectWrite.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data);
        });
        cs.Subcommands.Add(reject);

        cs.Subcommands.Add(Preview(context, output));
        return cs;
    }

    /// <summary>The approval page of a changeset on the host (its review's approvalPath, served by the admin); null when the host names one elsewhere.</summary>
    private static string? ApprovalUrl(Connection connection, JsonNode? changeset) =>
        HostAddresses.Page(connection.BaseUrl, (string?)changeset?["review"]?["approvalPath"]
            ?? ((string?)changeset?["id"] is { } id ? "admin/changesets/" + Uri.EscapeDataString(id) : null));

    /// <summary>A preview of changesets over the shared drafts (preview.createToken): the token, and the link the host builds from the site's preview address.</summary>
    public static Command Preview(CliContext context, Func<CliOutput> output)
    {
        var changesets = new Argument<string[]>("changeset") { Description = "The changesets to preview, lowest layer first (default: the current target; for an agent, its own changeset).", Arity = ArgumentArity.ZeroOrMore };
        var site = new Option<string?>("--site") { Description = "The site (default: the only one).", HelpName = "site" };
        var noShared = new Option<bool>("--no-shared") { Description = "Leave the shared drafts out (preview the changesets over published content only)." };
        var command = new Command("preview", "A preview link for changesets (preview.createToken): a preview token, and the link to open when the site has a preview address on the host (Aronia:Sites:{site}:PreviewUrl, else its origin).")
        {
            changesets, site, noShared,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var ids = parse.GetValue(changesets) is { Length: > 0 } given ? given
                : connection.Target is { } t && t != "shared" ? [t]
                : await OwnAgentChangesetAsync(connection, ct).ConfigureAwait(false) is { } own ? [own] : [];
            var data = await PreviewLinkAsync(connection, ids, parse.GetValue(site), !parse.GetValue(noShared), ct).ConfigureAwait(false);
            return Exec.Print(output(), data, text: (string?)data["url"] ?? $"preview token: {data["token"]}\n(the site has no preview address on the host: set Aronia:Sites:{data["site"]}:PreviewUrl, or its Origin, for a link)");
        });
        return command;
    }

    public static async Task<JsonObject> PreviewLinkAsync(Connection connection, IReadOnlyList<string> changesets, string? site, bool shared, CancellationToken ct)
    {
        var schema = await FieldValues.SchemaAsync(connection, ct).ConfigureAwait(false);
        if (site is null)
        {
            // The sites the host serves (sites.list), not the model's: a host may serve one of several declared sites.
            var sites = await Exec.RunAsync(connection, "sites.list", [], new ExecOptions(), ct).ConfigureAwait(false);
            var served = (sites.Data?["items"]?.AsArray() ?? []).Select(s => (string?)s!["id"]).OfType<string>().ToList();
            site = served.Count == 1 ? served[0]
                : throw new CliProblemException(new CliProblem("usage", "badInput", "Pick a site with --site.", Hint: $"The sites are: {string.Join(", ", served)}."));
        }
        // A site with a host per locale: its paths name no locale, so the root's query names the default one.
        var declared = schema.Sites.FirstOrDefault(s => s.Id == site);
        var locale = declared?.UrlStrategy == "hostPerLocale" ? declared.DefaultLocale ?? declared.Locales.FirstOrDefault() : null;
        var input = new JsonObject { ["site"] = site, ["shared"] = shared, ["changesets"] = new JsonArray([.. changesets.Select(c => (JsonNode)c)]) };
        var result = await Exec.RunAsync(connection, "preview.createToken", input, new ExecOptions(), ct).ConfigureAwait(false);
        var secret = (string?)result.Data?["secret"];
        // The host builds the link from the site's preview address; a site it renders on its own address previews there.
        var url = HostAddresses.Link(connection.BaseUrl, (string?)result.Data?["url"]);
        return new JsonObject
        {
            ["token"] = secret,
            ["url"] = url,
            ["expiresAt"] = result.Data?["token"]?["expiresAt"]?.DeepClone(),
            ["site"] = site,
            ["changesets"] = input["changesets"]!.DeepClone(),
            ["query"] = new Uri(connection.BaseUrl, $"api/query/v1/sites/{site}/resolve?path=/" + (locale is null ? "" : $"&locale={Uri.EscapeDataString(locale)}")).ToString(),
        };
    }

    /// <summary><c>aronia cs diff</c>: a page of the diff (the first by default), or every page with <c>--all</c> as one result.</summary>
    private static Command Diff(CliContext context, Func<CliOutput> output)
    {
        var changeset = new Argument<string?>("changeset") { Description = "The changeset (default: the current target; for an agent, its own changeset).", Arity = ArgumentArity.ZeroOrOne };
        var limit = new Option<int?>("--limit") { Description = "How many entries per page (1 to 500; the server's default is 50).", HelpName = "n" };
        var cursor = new Option<string?>("--cursor") { Description = "The next page: the next of the page before.", HelpName = "cursor" };
        var all = new Option<bool>("--all") { Description = "Read every page and print them as one result." };
        var command = new Command("diff", "What publishing a changeset would change, per field and component (changesets.diff): the first page of entries, or every page with --all. As text, each changed field as before → after per locale, references by title.")
        {
            changeset, limit, cursor, all,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["changeset"] = await ChangesetAsync(connection, parse.GetValue(changeset), ct).ConfigureAwait(false) };
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            ContentCommands.Put(input, "cursor", parse.GetValue(cursor));
            var result = await Exec.RunAsync(connection, "changesets.diff", input, new ExecOptions(), ct).ConfigureAwait(false);
            var data = result.Data as JsonObject;
            if (parse.GetValue(all) && data is not null)
            {
                var entries = data["entries"] as JsonArray ?? [];
                data["entries"] = entries;
                while ((string?)data["next"] is { } next)
                {
                    input["cursor"] = next;
                    var page = (await Exec.RunAsync(connection, "changesets.diff", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
                    if ((string?)page?["contentHash"] != (string?)data["contentHash"])
                    {
                        throw new CliProblemException(new CliProblem("conflict", "contentChanged", "The changeset changed while its diff was read page by page.",
                            Hint: "Run it again."));
                    }
                    foreach (var entry in page?["entries"]?.AsArray() ?? [])
                    {
                        entries.Add(entry?.DeepClone());
                    }
                    data["next"] = page?["next"]?.DeepClone();
                }
                output().Next = null;
            }
            // Text names the entries a change references (more reads), so it is built only for text output.
            var text = output().IsJson || data is null ? "" : await DiffText.RenderAsync(connection, data, ct).ConfigureAwait(false);
            if (!output().IsJson && (string?)data?["next"] is { } more)
            {
                text += $"\n(more: {data!["entries"]?.AsArray().Count} of {data["total"]} entries; --cursor {more}, or --all)";
            }
            return Exec.Print(output(), data, text: text);
        });
        return command;
    }

    /// <summary><c>cs validate</c>: every problem publishing the changeset would raise, one line each when it asks for text.</summary>
    private static Command Validate(CliContext context, Func<CliOutput> output)
    {
        var changeset = new Argument<string?>("changeset") { Description = "The changeset (default: the current target; for an agent, its own changeset).", Arity = ArgumentArity.ZeroOrOne };
        var command = new Command("validate", "Validate a changeset as publishing it would (changesets.validate), without publishing: lists every problem publishing would raise.");
        command.Arguments.Add(changeset);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var id = await ChangesetAsync(connection, parse.GetValue(changeset), ct).ConfigureAwait(false);
            var result = await Exec.RunAsync(connection, "changesets.validate", new JsonObject { ["changeset"] = id }, new ExecOptions(), ct).ConfigureAwait(false);
            var text = output().IsJson ? null : await ValidateTextAsync(connection, id, result.Data, ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: text);
        });
        return command;
    }

    /// <summary>One line per problem, with its entry's id and type; the full count when the first 100 stop short.</summary>
    private static async ValueTask<string> ValidateTextAsync(Connection connection, string changeset, JsonNode? data, CancellationToken ct)
    {
        if ((bool?)data?["valid"] == true)
        {
            return "valid";
        }
        var problems = data?["problems"]?.AsArray();
        if (problems is null && data?["problem"] is JsonObject single)
        {
            problems = new JsonArray(new JsonObject { ["entry"] = single["errors"]?.AsArray().FirstOrDefault()?["entry"]?.DeepClone(), ["problem"] = single.DeepClone() });
        }
        if (problems is null || problems.Count == 0)
        {
            return (string?)data?["problem"]?["detail"] ?? (string?)data?["problem"]?["title"] ?? "invalid";
        }
        // Entry types by id, from the changeset's own view (changesets.validate names entries by id).
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var view = await Exec.RunAsync(connection, "changesets.get", new JsonObject { ["changeset"] = changeset }, new ExecOptions(), ct).ConfigureAwait(false);
            foreach (var entry in view.Data?["entries"]?.AsArray() ?? [])
            {
                if ((string?)entry?["id"] is { } entryId && (string?)entry["type"] is { } type)
                {
                    types[entryId] = type;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Optional: the changeset's view only adds types to the output. Any other failure still prints the problems,
            // by entry id; cancellation is not swallowed.
        }
        var text = new StringBuilder();
        foreach (var item in problems)
        {
            if (item is not JsonObject problem)
            {
                continue;
            }
            var entry = (string?)problem["entry"];
            var message = (string?)problem["problem"]?["detail"] ?? (string?)problem["problem"]?["title"] ?? "";
            if (text.Length > 0)
            {
                text.Append('\n');
            }
            if (entry is not null)
            {
                text.Append(entry);
                if (types.TryGetValue(entry, out var type))
                {
                    text.Append(" (").Append(type).Append(')');
                }
                text.Append(": ");
            }
            text.Append(message);
        }
        var count = (int?)data?["problemCount"] ?? problems.Count;
        if (count > problems.Count)
        {
            text.Append("\n").Append(count.ToString(CultureInfo.InvariantCulture)).Append(" problems in all; showing the first ")
                .Append(problems.Count.ToString(CultureInfo.InvariantCulture)).Append('.');
        }
        return text.ToString();
    }

    private static Command Simple(CliContext context, Func<CliOutput> output, string name, string description, string operation, bool write = false)
    {
        var changeset = new Argument<string?>("changeset") { Description = "The changeset (default: the current target; for an agent, its own changeset).", Arity = ArgumentArity.ZeroOrOne };
        var command = new Command(name, description) { changeset };
        var options = write ? Common.WriteOptions.Add(command) : null;
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, operation, new JsonObject { ["changeset"] = await ChangesetAsync(connection, parse.GetValue(changeset), ct).ConfigureAwait(false) },
                options?.From(parse) ?? new ExecOptions(), ct).ConfigureAwait(false);
            // Publishing answers with the changeset in `changeset`, abandoning with the changeset itself. Showing a finished
            // target changes nothing: the next write is still refused, instead of going to the shared draft.
            var finished = name switch { "publish" => result.Data?["changeset"], "abandon" => result.Data, _ => null };
            string? cleared = null;
            if (!result.DryRun && (string?)finished?["state"] is "published" or "abandoned" && connection.Target is { } current && current == (string?)finished?["id"])
            {
                var then = await DefaultTargetAsync(connection, ct).ConfigureAwait(false);
                SetTarget(connection, null);
                cleared = $"{current} was the write target, so it is cleared: writes go to {then}.";
                if (output().IsJson)
                {
                    output().Warnings.Add(cleared);
                }
            }
            return Exec.Print(output(), result.Data, text: cleared is null || output().IsJson ? null : $"{Render.Text(result.Data)}\n{cleared}");
        });
        return command;
    }

    /// <summary>Where writes go with no write target: the shared draft, or, for an agent (by the host's actor), its own changeset.</summary>
    internal static async Task<string> DefaultTargetAsync(Connection connection, CancellationToken ct) =>
        (await connection.MetaAsync(ct).ConfigureAwait(false)).Actor.Agent ? "your own changeset" : "the shared draft";

    /// <summary>The changeset named, else the write target, else (for an agent) its own agent changeset, where its writes go.</summary>
    internal static async Task<string> ChangesetAsync(Connection connection, string? given, CancellationToken ct)
    {
        if (given is not null)
        {
            return given;
        }
        if (connection.Target is { } target && target != "shared")
        {
            return target;
        }
        if (await OwnAgentChangesetAsync(connection, ct).ConfigureAwait(false) is { } own)
        {
            return own;
        }
        var agent = (await connection.MetaAsync(ct).ConfigureAwait(false)).Actor.Agent;
        throw new CliProblemException(new CliProblem("usage", "noChangeset",
            agent ? "Name the changeset: you have no open agent changeset (your writes create one), and no write target is set." : "Name the changeset, or make one the write target first.",
            Hint: $"List them with {Invocation.Prefix} cs ls.", Fix: Invocation.Fix("cs ls")));
    }

    /// <summary>
    /// The signed-in agent's own open changeset, or null. Whether the caller is an agent comes from the host's actor
    /// (the token), never from the environment's agent marker.
    /// </summary>
    internal static async Task<string?> OwnAgentChangesetAsync(Connection connection, CancellationToken ct) =>
        (await connection.MetaAsync(ct).ConfigureAwait(false)).Actor.Agent
            ? await AgentChangesetAsync(connection, ct).ConfigureAwait(false)
            : null;

    /// <summary>
    /// The signed-in agent's own changeset, while it is still open (or in review): the one its writes go to. Only agent
    /// changesets under way are read, so finished ones (any agent's) can't push it off the page.
    /// </summary>
    private static async Task<string?> AgentChangesetAsync(Connection connection, CancellationToken ct)
    {
        var actor = (await connection.MetaAsync(ct).ConfigureAwait(false)).Actor;
        var result = await Exec.RunAsync(connection, "changesets.list", new JsonObject { ["kind"] = "agent", ["finished"] = false, ["limit"] = 100 }, new ExecOptions(), ct).ConfigureAwait(false);
        return result.Data?["items"]?.AsArray()
            .Where(c => (string?)c!["owner"]?["id"] == actor.Id && (string?)c["owner"]?["client"] == actor.Client
                        && (string?)c["state"] is "open" or "in_review" or "approved")
            .Select(c => (string?)c!["id"]).FirstOrDefault();
    }

    private static void SetTarget(Connection connection, string? target)
    {
        if (connection.Config is null)
        {
            throw new CliProblemException(new CliProblem("usage", "noConfig", "The write target is remembered per project, and there is no aronia.json here or above.",
                Hint: "Run it in the project, or pass --changeset to each command."));
        }
        connection.Credentials.SetTarget(connection.Config.Path, connection.BaseUrl, target);
    }
}
