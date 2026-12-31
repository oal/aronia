using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>The read and write verbs (docs/spec/08-agents.md#commands-outline), each a thin layer over one operation.</summary>
internal static class ContentCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return Get(context, output);
        yield return Find(context, output);
        yield return Search(context, output);
        yield return Tree(context, output);
        yield return Refs(context, output);
        yield return Redirects(context, output);
        yield return Types(context, output);
        yield return TypeCommand(context, output);
        yield return CreateEntry(context, output);
        yield return Set(context, output);
        yield return Move(context, output);
        yield return Duplicate(context, output);
        yield return Discard(context, output);
        yield return LocaleCommand(context, output);
        foreach (var command in Lifecycle(context, output))
        {
            yield return command;
        }
    }

    private static Command Get(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref();
        var locale = Common.Locale();
        var version = new Option<string?>("--version") { Description = "Read a published version (the same as ref@version).", HelpName = "id" };
        var changeset = Common.Changeset();
        var shared = new Option<bool>("--shared") { Description = "Read the shared draft's view, even when the current target is a changeset or an agent runs the CLI." };
        var path = new Option<string?>("--path") { Description = "Return one field's value only (a field, or a path such as seo.title).", HelpName = "field" };
        var full = Common.Full();
        var select = new Option<string?>("--select", "-s") { Description = "Only these fields (comma-separated), returned whole, to keep the response small.", HelpName = "fields" };
        var command = new Command("get", "Read an entry as the Authoring API sees it (entries.get): the shared draft over what is published, or the view of a changeset that changes the entry (--changeset, else the current target, else an agent's own changeset). A path or URL finds published pages only.")
        {
            reference, locale, version, changeset, shared, path, select, full,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var entry = parse.GetValue(reference)!;
            var requestedVersion = parse.GetValue(version);
            if (requestedVersion is { } v)
            {
                entry = $"{entry}@{v}";
            }
            var localeValue = parse.GetValue(locale);
            var explicitChangeset = parse.GetValue(changeset);
            var readShared = parse.GetValue(shared);
            string? changesetUsed = null;
            JsonNode? data;
            if (IsVersionReference(entry, requestedVersion))
            {
                // A version is read as published. An explicit --changeset is still passed, as before; the
                // current target or an agent's own changeset is not.
                changesetUsed = explicitChangeset;
                data = (await ReadEntryAsync(connection, entry, localeValue, changesetUsed, ct).ConfigureAwait(false)).Data;
            }
            else if (explicitChangeset is not null || readShared)
            {
                changesetUsed = await ChangesetForReadAsync(connection, explicitChangeset, readShared, ct).ConfigureAwait(false);
                data = (await ReadEntryAsync(connection, entry, localeValue, changesetUsed, ct).ConfigureAwait(false)).Data;
            }
            else
            {
                var target = await ChangesetForReadAsync(connection, null, false, ct).ConfigureAwait(false);
                if (target is null)
                {
                    data = (await ReadEntryAsync(connection, entry, localeValue, null, ct).ConfigureAwait(false)).Data;
                }
                else
                {
                    try
                    {
                        var sharedResult = await ReadEntryAsync(connection, entry, localeValue, null, ct).ConfigureAwait(false);
                        var id = (string?)sharedResult.Data?["id"];
                        if (id is not null && await ChangesetTouchesEntryAsync(connection, target, id, ct).ConfigureAwait(false))
                        {
                            changesetUsed = target;
                            data = (await ReadEntryAsync(connection, entry, localeValue, target, ct).ConfigureAwait(false)).Data;
                        }
                        else
                        {
                            data = sharedResult.Data;
                        }
                    }
                    catch (CliProblemException e) when (e.Problem.Code == "not_found" && e.Problem.Reason == "entry")
                    {
                        changesetUsed = target;
                        data = (await ReadEntryAsync(connection, entry, localeValue, target, ct).ConfigureAwait(false)).Data;
                    }
                }
            }
            if (changesetUsed is not null)
            {
                output().Changeset = changesetUsed;
            }
            if (parse.GetValue(path) is { } field)
            {
                data = field.Split('.').Aggregate(data?["fields"], (node, key) => node?[key])?.DeepClone();
                return Exec.Print(output(), data, full: true);
            }
            if (parse.GetValue(select) is { } fields && data?["fields"] is JsonObject all)
            {
                data = data.DeepClone();
                data["fields"] = Select(all, fields);
                return Exec.Print(output(), data, full: true);
            }
            return Exec.Print(output(), data, parse.GetValue(full));
        });
        return command;
    }

    /// <summary>The fields a <c>--select</c> names, in its order; unknown names are left out.</summary>
    public static JsonObject Select(JsonObject fields, string select)
    {
        var selected = new JsonObject();
        foreach (var name in select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (fields.TryGetPropertyValue(name, out var value))
            {
                selected[name] = value?.DeepClone();
            }
        }
        return selected;
    }

    private static Command Find(CliContext context, Func<CliOutput> output)
    {
        var type = new Argument<string?>("type") { Description = "The content type (leave out for every type).", Arity = ArgumentArity.ZeroOrOne };
        var q = new Option<string?>("--q", "-q") { Description = "Words to find: all of them in the title, in any order and as parts of words, or in the searchable text as aronia search finds them.", HelpName = "text" };
        var site = new Option<string?>("--site") { Description = "Only entries of this site.", HelpName = "site" };
        var parent = new Option<string?>("--parent") { Description = "Only the pages right under this page (its id), published or not.", HelpName = "id" };
        var locale = new Option<string?>("--locale", "-l") { Description = "Only entries in this locale, each summarized in it.", HelpName = "locale" };
        var changeset = Common.Changeset();
        var deleted = new Option<bool>("--deleted") { Description = "Find deleted entries (to restore one)." };
        var status = new Option<string?>("--status") { Description = "Only entries with this status (in --locale when given): draft, published, changed, scheduled or deleted.", HelpName = "status" };
        var editedBy = new Option<string?>("--edited-by") { Description = "Only entries a part of which this actor last wrote: me, or an actor's id.", HelpName = "actor" };
        var mediaType = new Option<string?>("--media-type") { Description = "Only assets whose file has this media type (image/png, or image/* for any image).", HelpName = "type" };
        var sort = new Option<string?>("--sort") { Description = "createdAt, updatedAt (the last edit) or title (in the language's alphabet); a leading - for descending (default -createdAt).", HelpName = "key" };
        var limit = new Option<int?>("--limit") { Description = "How many per page (1 to 100, default 20).", HelpName = "n" };
        var cursor = new Option<string?>("--cursor") { Description = "The next page: meta.next of the previous one.", HelpName = "cursor" };
        var select = new Option<string?>("--select", "-s") { Description = "Only these fields in each summary (comma-separated), or * for all, as entries.get returns them.", HelpName = "fields" };
        var full = Common.Full();
        var command = new Command("find", "Find entries (entries.find): by type, site, parent page, words, status, locale, editor and media type, newest first or sorted, a page at a time (meta.next).")
        {
            type, q, site, parent, locale, changeset, deleted, status, editedBy, mediaType, sort, limit, cursor, select, full,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            if (parse.GetValue(type) is { } t)
            {
                input["type"] = new JsonArray(t);
            }
            Put(input, "q", parse.GetValue(q));
            Put(input, "site", parse.GetValue(site));
            Put(input, "parent", parse.GetValue(parent));
            Put(input, "locale", parse.GetValue(locale));
            Put(input, "changeset", parse.GetValue(changeset));
            if (parse.GetValue(deleted))
            {
                input["deleted"] = true;
            }
            Put(input, "status", parse.GetValue(status));
            Put(input, "editedBy", parse.GetValue(editedBy));
            Put(input, "mediaType", parse.GetValue(mediaType));
            Put(input, "sort", parse.GetValue(sort));
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            Put(input, "cursor", parse.GetValue(cursor));
            Put(input, "select", parse.GetValue(select));
            var result = await Exec.RunAsync(connection, "entries.find", input, new ExecOptions(), ct).ConfigureAwait(false);
            var text = new StringBuilder();
            foreach (var item in result.Data?["items"]?.AsArray() ?? [])
            {
                text.Append($"{item!["id"]}  {item["type"],-12} {item["status"],-11} {item["title"]}  {item["url"]}\n");
            }
            if (result.Data?["next"] is JsonValue next)
            {
                text.Append($"(more: --cursor {next})\n");
            }
            return Exec.Print(output(), result.Data, full: parse.GetValue(full), text: text.Length == 0 ? "(no entries)" : text.ToString().TrimEnd());
        });
        return command;
    }

    private static Command Search(CliContext context, Func<CliOutput> output)
    {
        var q = new Argument<string>("words") { Description = "What to find: words, \"a phrase\", or, -word." };
        var type = new Option<string[]>("--type", "-t") { Description = "Only entries of these content types (repeat it for several).", HelpName = "type", AllowMultipleArgumentsPerToken = true };
        var site = new Option<string?>("--site") { Description = "Only entries of this site (and shared entries).", HelpName = "site" };
        var locale = new Option<string?>("--locale", "-l") { Description = "Only this locale's text.", HelpName = "locale" };
        var changeset = Common.Changeset();
        var limit = new Option<int?>("--limit") { Description = "How many per page (1 to 50, default 20).", HelpName = "n" };
        var cursor = new Option<string?>("--cursor") { Description = "The next page: meta.next of the previous one.", HelpName = "cursor" };
        var command = new Command("search", "Search entries' text (entries.search), drafts and unpublished entries included, those whose title matches first, with a snippet of each.")
        {
            q, type, site, locale, changeset, limit, cursor,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["q"] = parse.GetValue(q) };
            if (parse.GetValue(type) is { Length: > 0 } types)
            {
                input["type"] = new JsonArray([.. types.Select(t => (JsonNode)t)]);
            }
            Put(input, "site", parse.GetValue(site));
            Put(input, "locale", parse.GetValue(locale));
            Put(input, "changeset", parse.GetValue(changeset));
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            Put(input, "cursor", parse.GetValue(cursor));
            var result = await Exec.RunAsync(connection, "entries.search", input, new ExecOptions(), ct).ConfigureAwait(false);
            var text = new StringBuilder();
            foreach (var hit in result.Data?["items"]?.AsArray() ?? [])
            {
                var entry = hit!["entry"];
                text.Append($"{entry?["id"]}  {entry?["type"],-12} {entry?["status"],-11} {entry?["title"]}  [{hit["matchedLocale"]}{((bool?)hit["drafted"] == true ? ", draft" : "")}]\n");
                text.Append($"    {((string?)hit["snippet"]?["text"])?.ReplaceLineEndings(" ")}\n");
            }
            if (result.Data?["next"] is JsonValue next)
            {
                text.Append($"(more: --cursor {next})\n");
            }
            return Exec.Print(output(), result.Data, text: text.Length == 0 ? "(no matches)" : text.ToString().TrimEnd());
        });
        return command;
    }

    private static Command Tree(CliContext context, Func<CliOutput> output)
    {
        var site = new Argument<string?>("site") { Description = "The site (default: the only site).", Arity = ArgumentArity.ZeroOrOne };
        var root = new Option<string?>("--root") { Description = "Start at this page (default: the site's root pages).", HelpName = "ref" };
        var depth = new Option<int?>("--depth") { Description = "Levels below the start (default: every level).", HelpName = "n" };
        var drafts = new Option<bool>("--drafts") { Description = "Include pages that aren't live (never published, unpublished) and their children." };
        var changeset = Common.Changeset();
        var locale = Common.Locale();
        var limit = new Option<int?>("--limit") { Description = "At most this many pages (default 500).", HelpName = "n" };
        var command = new Command("tree", "A site's page tree as editors see it (sites.tree): depth first, each page with its status; a changeset's moves and new pages with --changeset.")
        {
            site, root, depth, drafts, changeset, locale, limit,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var siteId = parse.GetValue(site);
            if (siteId is null)
            {
                var sites = await Exec.RunAsync(connection, "sites.list", [], new ExecOptions(), ct).ConfigureAwait(false);
                var all = sites.Data?["items"]?.AsArray() ?? [];
                siteId = all.Count == 1 ? (string?)all[0]!["id"]
                    : throw new CliProblemException(new CliProblem("usage", "badInput", "This host has several sites: name one.",
                        Hint: $"The sites: {string.Join(", ", all.Select(s => (string?)s!["id"]))}.", Fix: Invocation.Fix($"tree {(string?)all.FirstOrDefault()?["id"]}")));
            }
            var max = parse.GetValue(limit) ?? 500;
            var withDrafts = parse.GetValue(drafts);
            var nodes = new JsonArray();
            var text = new StringBuilder();
            int? hiddenBelow = null;
            string? cursor = null;
            do
            {
                var input = new JsonObject { ["site"] = siteId, ["limit"] = 200 };
                Put(input, "root", parse.GetValue(root));
                if (parse.GetValue(depth) is { } d)
                {
                    input["depth"] = d;
                }
                Put(input, "changeset", parse.GetValue(changeset));
                Put(input, "locale", parse.GetValue(locale));
                Put(input, "cursor", cursor);
                var page = await Exec.RunAsync(connection, "sites.tree", input, new ExecOptions(), ct).ConfigureAwait(false);
                foreach (var node in page.Data?["items"]?.AsArray() ?? [])
                {
                    var level = (int?)node!["depth"] ?? 0;
                    if (hiddenBelow is { } hidden && level > hidden)
                    {
                        continue;
                    }
                    hiddenBelow = null;
                    if (!withDrafts && (string?)node["status"] == "unpublished")
                    {
                        hiddenBelow = level;
                        continue;
                    }
                    if (nodes.Count >= max)
                    {
                        cursor = null;
                        break;
                    }
                    nodes.Add(node.DeepClone());
                    text.Append($"{new string(' ', level * 2)}{node["title"]}  [{node["status"]}{((bool?)node["moved"] == true ? ", moved" : "")}]  {node["url"]}  {node["id"]}\n");
                }
                cursor = nodes.Count >= max ? null : (string?)page.Data?["next"];
            }
            while (cursor is not null);
            return Exec.Print(output(), new JsonObject { ["site"] = siteId, ["items"] = nodes }, text: text.Length == 0 ? "(no pages)" : text.ToString().TrimEnd());
        });
        return command;
    }

    private static Command Redirects(CliContext context, Func<CliOutput> output)
    {
        var site = new Option<string?>("--site") { Description = "The site (default: the only site).", HelpName = "site" };
        var q = new Option<string?>("--q", "-q") { Description = "Text to look for in the address, and in the title and URL of what it leads to.", HelpName = "text" };
        var origin = new Option<string?>("--origin") { Description = "Only those people made (manual), or only those moved pages left (moved).", HelpName = "origin" };
        var status = new Option<string?>("--status") { Description = "Only redirect entries with this status: draft, published, changed, scheduled or deleted.", HelpName = "status" };
        var editedBy = new Option<string?>("--edited-by") { Description = "Only redirect entries this actor last wrote: me, or an actor's id.", HelpName = "actor" };
        var changeset = Common.Changeset();
        var limit = new Option<int?>("--limit") { Description = "How many per page (1 to 100, default 50).", HelpName = "n" };
        var cursor = new Option<string?>("--cursor") { Description = "The next page: meta.next of the previous one.", HelpName = "cursor" };
        var list = new Command("ls", "List a site's redirects (redirects.list): those people made, by address, then those moved pages left, a page at a time (meta.next).")
        {
            site, q, origin, status, editedBy, changeset, limit, cursor,
        };
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            Put(input, "site", parse.GetValue(site));
            Put(input, "q", parse.GetValue(q));
            Put(input, "origin", parse.GetValue(origin));
            Put(input, "status", parse.GetValue(status));
            Put(input, "editedBy", parse.GetValue(editedBy));
            Put(input, "changeset", parse.GetValue(changeset));
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            Put(input, "cursor", parse.GetValue(cursor));
            var data = (await Exec.RunAsync(connection, "redirects.list", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var text = new StringBuilder();
            foreach (var item in data?["items"]?.AsArray() ?? [])
            {
                text.Append($"{RedirectLine(item!)}\n");
            }
            if (data?["next"] is JsonValue next)
            {
                text.Append($"(more: --cursor {next})\n");
            }
            return Exec.Print(output(), data, text: text.Length == 0 ? "(no redirects)" : text.ToString().TrimEnd());
        });

        var address = new Argument<string>("address") { Description = "A path (/old-page) or a full URL on the site." };
        var checkSite = new Option<string?>("--site") { Description = "The site (default: the only site, or the one a full URL's host names).", HelpName = "site" };
        var locale = new Option<string?>("--locale", "-l") { Description = "The locale a path is in, on a site with a host per locale.", HelpName = "locale" };
        var checkChangeset = Common.Changeset();
        var check = new Command("check", "Where an address leads on the published site (redirects.check): each redirect on the way, and whether it ends at a page, another site, a loop, something gone or nothing.")
        {
            address, checkSite, locale, checkChangeset,
        };
        Verb.Connected(check, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["address"] = parse.GetValue(address) };
            Put(input, "site", parse.GetValue(checkSite));
            Put(input, "locale", parse.GetValue(locale));
            Put(input, "changeset", parse.GetValue(checkChangeset));
            var data = (await Exec.RunAsync(connection, "redirects.check", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var text = new StringBuilder();
            foreach (var step in data?["steps"]?.AsArray() ?? [])
            {
                text.Append(step!["address"]);
                if (step["redirect"] is { } redirect)
                {
                    var from = (string?)redirect["from"] == (string?)step["address"] ? "" : $", from {redirect["from"]}";
                    text.Append($"  {redirect["status"]} ({redirect["origin"]}{from}{(redirect["entry"] is { } entry ? $", {entry["id"]}" : "")})");
                }
                else if (step["page"] is { } page)
                {
                    text.Append($"  {page["title"]}  {page["id"]}{(page["visibility"] is JsonArray { Count: > 0 } ? "  (restricted)" : "")}");
                }
                text.Append('\n');
                if (step["waiting"] is { } waiting)
                {
                    text.Append($"  not published yet: {RedirectLine(waiting)}\n");
                }
            }
            var manualGone = data?["steps"]?.AsArray().LastOrDefault()?["redirect"] is { } last && (int?)last["status"] == 410 && last["location"] is null;
            text.Append((string?)data?["outcome"] switch
            {
                "page" => "Ends at a page.",
                "elsewhere" => "Ends at another site, whose answer isn't checked.",
                "loop" => "Never ends: the redirects lead round in a loop.",
                "gone" when manualGone => "Gone for good: it answers 410 Gone, and nothing is served there.",
                "gone" => "What was there isn't published any more.",
                _ => "Nothing answers there.",
            });
            return Exec.Print(output(), data, text: text.ToString());
        });

        return new Command("redirects", "A site's redirects: list them, and check where an address leads. Create one with aronia create redirect.") { list, check };
    }

    /// <summary>A redirect on one line: from → to, the status, and the entry with its status or that a moved page left it.</summary>
    private static string RedirectLine(JsonNode item)
    {
        var to = item["to"];
        var title = (string?)to?["title"] is { } named ? $" ({named})" : "";
        var state = item["entry"] is { } entry ? $"{entry["status"]}  {entry["id"]}" : $"moved, until {((string?)item["expiresAt"])?[..10] ?? "it is taken"}";
        var target = to is null ? "gone (410), no target" : (string?)to["url"] ?? "nothing published";
        return $"{item["from"]} → {target}{title}  {item["status"]}  {state}";
    }

    private static Command Refs(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref();
        var changeset = Common.Changeset();
        var shared = new Option<bool>("--shared") { Description = "Read the shared draft's view, even when the current target is a changeset or an agent runs the CLI." };
        var command = new Command("refs", "Where an entry is used (entries.whereUsed): the entries that reference it, as the current write target sees them (published, the shared drafts, the target changeset's drafts, and an unpublished part's last published version where its draft doesn't change the field).")
        {
            reference, changeset, shared,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            // The layer is the write target's, as for writes: --changeset, else aronia cs use, else an agent's own changeset.
            var target = await ChangesetForReadAsync(connection, parse.GetValue(changeset), parse.GetValue(shared), ct).ConfigureAwait(false);
            // entries.whereUsed answers a page at a time: follow its cursor to the end.
            var items = new JsonArray();
            string? cursor = null;
            do
            {
                var input = new JsonObject { ["entry"] = parse.GetValue(reference), ["limit"] = 200 };
                if (target is not null)
                {
                    input["changeset"] = target;
                }
                if (cursor is not null)
                {
                    input["cursor"] = cursor;
                }
                var result = await Exec.RunAsync(connection, "entries.whereUsed", input, new ExecOptions(), ct).ConfigureAwait(false);
                foreach (var item in result.Data?["items"]?.AsArray() ?? [])
                {
                    items.Add(item?.DeepClone());
                }
                cursor = (string?)result.Data?["next"];
            }
            while (cursor is not null);
            return Exec.Print(output(), new JsonObject { ["items"] = items, ["next"] = null });
        });
        return command;
    }

    private static Command Types(CliContext context, Func<CliOutput> output)
    {
        var command = new Command("types", "List the content types in the host's schema (schema.get), with their kind and fields.");
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, "schema.get", [], new ExecOptions(), ct).ConfigureAwait(false);
            var types = new JsonArray();
            var text = new StringBuilder();
            foreach (var type in result.Data?["manifest"]?["types"]?.AsArray() ?? [])
            {
                var fields = type!["fields"]?.AsArray().Select(f => (string?)f!["key"]).ToList() ?? [];
                types.Add((JsonNode)new JsonObject { ["key"] = type["key"]?.DeepClone(), ["kind"] = type["kind"]?.DeepClone(), ["localized"] = type["localized"]?.DeepClone(), ["fields"] = new JsonArray([.. fields.Select(f => (JsonNode?)f)]) });
                text.Append($"{type["key"],-16} {type["kind"],-10} {string.Join(", ", fields)}\n");
            }
            return Exec.Print(output(), new JsonObject { ["types"] = types }, text: text.ToString().TrimEnd());
        });
        return command;
    }

    private static Command TypeCommand(CliContext context, Func<CliOutput> output)
    {
        var name = new Argument<string>("name") { Description = "The content type's key." };
        var command = new Command("type", "Describe a content type: its fields, their kinds and constraints (schema.get).") { name };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, "schema.get", [], new ExecOptions(), ct).ConfigureAwait(false);
            var key = parse.GetValue(name)!;
            var types = result.Data?["manifest"]?["types"]?.AsArray() ?? [];
            var type = types.FirstOrDefault(t => (string?)t!["key"] == key)
                ?? throw new CliProblemException(new CliProblem("usage", "unknownType", $"There is no content type '{key}'.",
                    Hint: Suggestions.Closest(key, types.Select(t => (string?)t!["key"] ?? "")) is { } close ? $"Did you mean '{close}'?" : $"See {Invocation.Prefix} types.",
                    Fix: Invocation.Fix("types")));
            var text = new StringBuilder($"{key} ({type["kind"]}{((bool?)type["localized"] == true ? ", localized" : "")})\n");
            foreach (var field in type["fields"]?.AsArray() ?? [])
            {
                text.Append($"  {field!["key"],-16} {field["kind"]}{((bool?)field["required"] == true ? " required" : "")}{((bool?)field["localized"] == true ? " localized" : "")}\n");
            }
            return Exec.Print(output(), type.DeepClone(), text: text.ToString().TrimEnd());
        });
        return command;
    }

    private static Command CreateEntry(CliContext context, Func<CliOutput> output)
    {
        var type = new Argument<string>("type") { Description = "The content type's key." };
        var fields = new Argument<string[]>("field=value") { Description = "Field values (field=@file reads a file; Markdown or HTML for rich text).", Arity = ArgumentArity.ZeroOrMore };
        var site = new Option<string?>("--site") { Description = "The site, for a type that belongs to one (default: the only site).", HelpName = "site" };
        var parent = new Option<string?>("--parent") { Description = "The tree parent's id, for a tree page.", HelpName = "ref" };
        var after = new Option<string?>("--after") { Description = "Place the page after this sibling (in a changeset; by default after the siblings as the changeset leaves them).", HelpName = "ref" };
        var before = new Option<string?>("--before") { Description = "Place the page before this sibling (in a changeset).", HelpName = "ref" };
        var locale = Common.Locale();
        var markdown = new Option<bool>("--markdown") { Description = "Read rich-text values as Markdown even when they look like JSON." };
        var html = new Option<bool>("--html") { Description = "Read rich-text values as HTML even when they look like JSON." };
        var changeset = Common.Changeset();
        var shared = Common.Shared();
        var command = new Command("create", "Create an entry (entries.create) in the current write target.") { type, fields, site, parent, after, before, locale, markdown, html, changeset, shared };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var schema = await FieldValues.SchemaAsync(connection, ct).ConfigureAwait(false);
            var manifestType = FieldValues.Type(schema, parse.GetValue(type)!);
            var input = new JsonObject
            {
                ["type"] = manifestType.Key,
                ["fields"] = FieldValues.Parse(context, manifestType, parse.GetValue(fields) ?? [], parse.GetValue(markdown), parse.GetValue(html)),
            };
            Put(input, "site", parse.GetValue(site));
            Put(input, "parent", parse.GetValue(parent));
            Put(input, "after", parse.GetValue(after));
            Put(input, "before", parse.GetValue(before));
            Put(input, "locale", parse.GetValue(locale));
            Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
            var result = await Exec.RunAsync(connection, "entries.create", input, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: WriteText(result.Data));
        });
        return command;
    }

    private static Command Set(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref();
        var fields = new Argument<string[]>("field=value") { Description = "Changes: field=value, a path (seo.title=…), field=@file, or field= to clear.", Arity = ArgumentArity.OneOrMore };
        var locale = Common.Locale();
        var markdown = new Option<bool>("--markdown") { Description = "Read rich-text values as Markdown even when they look like JSON." };
        var html = new Option<bool>("--html") { Description = "Read rich-text values as HTML even when they look like JSON." };
        var changeset = Common.Changeset();
        var shared = Common.Shared();
        var command = new Command("set", "Change an entry's fields (entries.update) in the current write target.") { reference, fields, locale, markdown, html, changeset, shared };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var entry = parse.GetValue(reference)!;
            var target = await ChangesetForReadAsync(connection, parse.GetValue(changeset), parse.GetValue(shared), ct).ConfigureAwait(false);
            var readInput = new JsonObject { ["entry"] = entry };
            Put(readInput, "changeset", target);
            var read = await Exec.RunAsync(connection, "entries.get", readInput, new ExecOptions(), ct).ConfigureAwait(false);
            var schema = await FieldValues.SchemaAsync(connection, ct).ConfigureAwait(false);
            var manifestType = FieldValues.Type(schema, (string?)read.Data?["type"] ?? "");
            var input = new JsonObject { ["entry"] = entry, ["set"] = FieldValues.Parse(context, manifestType, parse.GetValue(fields) ?? [], parse.GetValue(markdown), parse.GetValue(html)) };
            Put(input, "locale", parse.GetValue(locale));
            Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
            var result = await Exec.RunAsync(connection, "entries.update", input, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: WriteText(result.Data));
        });
        return command;
    }

    /// <summary>
    /// The changeset a read of a write's layer goes through: <c>--changeset</c>, none with <c>--shared</c>, the current
    /// write target, else an agent's own open changeset. Null for the shared draft.
    /// </summary>
    internal static async Task<string?> ChangesetForReadAsync(Connection connection, string? changeset, bool shared, CancellationToken ct)
    {
        var target = changeset ?? (shared ? "shared" : connection.Target);
        if (target is null)
        {
            target = await ChangesetCommands.OwnAgentChangesetAsync(connection, ct).ConfigureAwait(false);
        }
        return target is null or "shared" ? null : target;
    }

    /// <summary>Reads an entry through a changeset, or the shared draft when <paramref name="changeset"/> is null.</summary>
    private static Task<CallResult> ReadEntryAsync(Connection connection, string entry, string? locale, string? changeset, CancellationToken ct)
    {
        var input = new JsonObject { ["entry"] = entry };
        Put(input, "locale", locale);
        Put(input, "changeset", changeset);
        return Exec.RunAsync(connection, "entries.get", input, new ExecOptions(), ct);
    }

    /// <summary>
    /// Whether a changeset changes or drafts an entry, so its view is the one to read. A published or abandoned changeset
    /// can stay the current target; its view would hide what the shared draft holds since, so it touches nothing.
    /// </summary>
    private static async Task<bool> ChangesetTouchesEntryAsync(Connection connection, string changeset, string entry, CancellationToken ct)
    {
        var result = await Exec.RunAsync(connection, "changesets.get", new JsonObject { ["changeset"] = changeset }, new ExecOptions(), ct).ConfigureAwait(false);
        return (string?)result.Data?["state"] is not ("published" or "abandoned") && result.Data?["entries"]?.AsArray()
            .Any(e => string.Equals((string?)e?["id"], entry, StringComparison.OrdinalIgnoreCase)) == true;
    }

    /// <summary>Whether a read asks for a published version, by <c>--version</c> or <c>id@version</c>.</summary>
    private static bool IsVersionReference(string entry, string? version)
    {
        if (version is not null)
        {
            return true;
        }
        var at = entry.IndexOf('@', StringComparison.Ordinal);
        return at > 0 && Guid.TryParse(entry[..at], out _) && Guid.TryParse(entry[(at + 1)..], out _);
    }

    private static Command Move(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref();
        var parent = new Option<string?>("--parent") { Description = "The new tree parent's id.", HelpName = "ref" };
        var root = new Option<bool>("--root") { Description = "Make it a root page." };
        var after = new Option<string?>("--after") { Description = "Place it after this sibling.", HelpName = "ref" };
        var before = new Option<string?>("--before") { Description = "Place it before this sibling.", HelpName = "ref" };
        var changeset = Common.Changeset();
        var shared = Common.Shared();
        var command = new Command("move", "Move a tree page (entries.move): to another parent, and/or among its siblings. Its URLs follow, and the old ones redirect.")
        {
            reference, parent, root, after, before, changeset, shared,
        };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["entry"] = parse.GetValue(reference) };
            Put(input, "parent", parse.GetValue(parent));
            if (parse.GetValue(root))
            {
                input["root"] = true;
            }
            Put(input, "after", parse.GetValue(after));
            Put(input, "before", parse.GetValue(before));
            Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
            var result = await Exec.RunAsync(connection, "entries.move", input, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: WriteText(result.Data));
        });
        return command;
    }

    private static Command Duplicate(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref();
        var changeset = Common.Changeset();
        var shared = Common.Shared();
        var command = new Command("duplicate", "Copy an entry into a new draft entry (entries.duplicate): every locale, a page with a fresh slug ({slug}-copy, -copy-2, …), after the original in a changeset. Nothing is published.")
        {
            reference, changeset, shared,
        };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["entry"] = parse.GetValue(reference) };
            Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
            var result = await Exec.RunAsync(connection, "entries.duplicate", input, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: WriteText(result.Data));
        });
        return command;
    }

    private static Command Discard(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref();
        var locale = new Option<string?>("--locale", "-l") { Description = "Only this part: a locale, or invariant (default: every part with a draft).", HelpName = "locale" };
        var changeset = Common.Changeset();
        var shared = Common.Shared();
        var command = new Command("discard", "Throw away an entry's draft in the current write target (drafts.discard): it is kept as a checkpoint first, so aronia restore-version brings it back. An agent confirms it first.")
        {
            reference, locale, changeset, shared,
        };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["entry"] = parse.GetValue(reference) };
            Put(input, "locale", parse.GetValue(locale));
            Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
            var result = await Exec.RunAsync(connection, "drafts.discard", input, write.From(parse), ct).ConfigureAwait(false);
            var text = new StringBuilder($"{result.Data?["entry"]}  → {(result.Data?["target"]?["changeset"] is { } c ? $"changeset {Render.ChangesetName(c)} ({c["id"]})" : "the shared draft")}");
            foreach (var part in result.Data?["parts"]?.AsArray() ?? [])
            {
                var fields = part!["changedFields"]?.AsArray().Select(f => (string?)f) ?? [];
                text.Append($"\n  {(string?)part["locale"] ?? "invariant"}: {string.Join(", ", fields)}{(part["checkpoint"]?["id"] is { } id ? $"  (kept as {id})" : "")}");
            }
            return Exec.Print(output(), result.Data, text: text.ToString());
        });
        return command;
    }

    private static Command LocaleCommand(CliContext context, Func<CliOutput> output)
    {
        var reference = Verb.Ref();
        var locale = new Argument<string>("locale") { Description = "The locale to add a variant in." };
        var from = new Option<string?>("--from") { Description = "Start from this locale's values.", HelpName = "locale" };
        var changeset = Common.Changeset();
        var shared = Common.Shared();
        var add = new Command("add", "Add a variant in a locale (entries.addLocale).") { reference, locale, from, changeset, shared };
        var write = Common.WriteOptions.Add(add);
        Verb.Connected(add, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["entry"] = parse.GetValue(reference), ["locale"] = parse.GetValue(locale) };
            Put(input, "from", parse.GetValue(from));
            Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
            var result = await Exec.RunAsync(connection, "entries.addLocale", input, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: WriteText(result.Data));
        });
        return new Command("locale", "Work with an entry's locales.") { add };
    }

    /// <summary>delete, restore, publish and unpublish: an entry and, for some, locales.</summary>
    private static IEnumerable<Command> Lifecycle(CliContext context, Func<CliOutput> output)
    {
        foreach (var (name, operation, description, takesLocales) in new[]
        {
            ("delete", "entries.delete", "Delete an entry (entries.delete): it leaves the site and can be restored. Confirmed first.", false),
            ("restore", "entries.restore", "Restore a deleted entry (entries.restore).", false),
            ("publish", "entries.publish", "Publish an entry's shared draft (entries.publish), or some locales of it, alone or with other entries. Confirmed first.", true),
            ("unpublish", "entries.unpublish", "Unpublish an entry (entries.unpublish), or some locales of it. Confirmed first.", true),
        })
        {
            var reference = Verb.Ref();
            var locales = new Option<string[]>("--locale", "-l") { Description = "Only these locales' variants (repeat it for several).", HelpName = "locale", AllowMultipleArgumentsPerToken = true };
            var with = new Option<string[]>("--with") { Description = "Another entry whose shared draft goes live in the same transaction (repeat it for several): all of them go live or none does.", HelpName = "entry", AllowMultipleArgumentsPerToken = true };
            var changeset = Common.Changeset();
            var shared = Common.Shared();
            var command = new Command(name, description) { reference };
            if (takesLocales)
            {
                command.Options.Add(locales);
            }
            if (name == "publish")
            {
                command.Options.Add(with);
            }
            else
            {
                command.Options.Add(changeset);
                command.Options.Add(shared);
            }
            var write = Common.WriteOptions.Add(command);
            Verb.Connected(command, context, output, async (parse, connection, ct) =>
            {
                var input = new JsonObject { ["entry"] = parse.GetValue(reference) };
                if (takesLocales && parse.GetValue(locales) is { Length: > 0 } list)
                {
                    input["locales"] = new JsonArray([.. list.Select(l => (JsonNode)l)]);
                }
                if (name == "publish")
                {
                    if (parse.GetValue(with) is { Length: > 0 } others)
                    {
                        input["with"] = new JsonArray([.. others.Select(o => (JsonNode)o)]);
                    }
                }
                else
                {
                    Verb.Target(input, connection, parse.GetValue(changeset), parse.GetValue(shared));
                }
                var result = await Exec.RunAsync(connection, operation, input, write.From(parse), ct).ConfigureAwait(false);
                return Exec.Print(output(), result.Data, text: WriteText(result.Data));
            });
            yield return command;
        }
    }

    /// <summary>A write's result for a person: the entry, its status, where the write went, and what changed.</summary>
    public static string WriteText(JsonNode? data)
    {
        var entry = data?["entry"];
        var target = data?["target"]?["changeset"] is { } changeset ? $"changeset {Render.ChangesetName(changeset)} ({changeset["id"]})" : "the shared draft";
        var text = new StringBuilder($"{entry?["id"]}  {entry?["type"]}  {entry?["sys"]?["title"]}  [{entry?["sys"]?["status"]}]  → {target}");
        if ((bool?)data?["unchanged"] == true)
        {
            text.Append("\n(unchanged)");
        }
        else if (data?["with"] is JsonArray && data["published"] is null)
        {
            // Only those published with it had something to publish.
            text.Append("  (nothing to publish)");
        }
        foreach (var change in data?["changes"]?.AsArray() ?? [])
        {
            text.Append($"\n  {change!["path"]}");
        }
        foreach (var language in data?["otherLocales"]?.AsArray() ?? [])
        {
            var fields = language!["changedFields"]?.AsArray().Select(f => (string?)f).OfType<string>().ToList() ?? [];
            text.Append($"\n  also changed: {language["locale"]} (revision {language["revision"]}, {fields.Count switch { 0 => "no changed fields", _ => string.Join(", ", fields) }})");
        }
        foreach (var other in data?["with"]?.AsArray() ?? [])
        {
            text.Append($"\nwith {other!["entry"]}  {other["type"]}{((bool?)other["unchanged"] == true ? "  (nothing to publish)" : "")}");
            foreach (var change in other["changes"]?.AsArray() ?? [])
            {
                text.Append($"\n  {change!["path"]}");
            }
        }
        return text.ToString();
    }

    internal static void Put(JsonObject input, string name, string? value)
    {
        if (value is not null)
        {
            input[name] = value;
        }
    }
}
