using System.CommandLine;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>sync pull</c>, <c>sync push</c> and <c>sync files</c> (docs/spec/11-dx-testing.md#environment-sync): thin loops over the
/// target's <c>sync.pull</c>, <c>sync.push</c> and <c>sync.fetchFiles</c>, one step a call; the rules (the cursor the target
/// keeps, the three-way check, scrubbing, publishing or waiting for approval, which files fall through) are the host's.
/// </summary>
internal static class SyncCommands
{
    private const int MaxSteps = 10_000;

    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return new Command("sync", "Environment sync: pull content from a source into this environment, or push this environment's changes to another as a changeset.")
        {
            Pull(context, output), Push(context, output), Files(context, output),
        };
    }

    private static Command Pull(CliContext context, Func<CliOutput> output)
    {
        var from = new Option<string>("--from") { Description = "The source: its name in the target host's Aronia:Sync:Sources (name it as in aronia.json).", Required = true, HelpName = "env" };
        var scrub = new Option<bool>("--scrub") { Description = "Replace the values of fields marked [PersonalData] (the source scrubs them before they leave)." };
        var theirs = new Option<bool>("--theirs") { Description = "Take the source's state for entries this environment changed since the last sync (they are left alone as conflicts otherwise)." };
        var reset = new Option<bool>("--reset") { Description = "Read the source's change feed from the start (after the source was replaced or restored)." };
        var command = new Command("pull",
            "Pull content from a source environment into this one (--env) with sync.pull, step by step: the source's change feed from the cursor this environment keeps, into a sync changeset, published at the end (or waiting for approval where publishing needs one). Conflicts are listed.")
        {
            from, scrub, theirs, reset,
        };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var options = write.From(parse);
            var conflicts = new JsonArray();
            var written = 0;
            JsonObject? previous = null;
            JsonObject? last = null;
            for (var step = 0; step < MaxSteps; step++)
            {
                var input = new JsonObject { ["source"] = parse.GetValue(from) };
                if (parse.GetValue(scrub))
                {
                    input["scrub"] = true;
                }
                if (parse.GetValue(theirs))
                {
                    input["theirs"] = true;
                }
                if (parse.GetValue(reset) && step == 0)
                {
                    input["reset"] = true;
                }
                // Each step is a call of its own, so a retry gets a key of its own for each step.
                var stepOptions = options.IdempotencyKey is { } key ? options with { IdempotencyKey = StepKey(key, step) } : options;
                last = (await Exec.RunAsync(connection, "sync.pull", input, stepOptions, ct).ConfigureAwait(false)).Data as JsonObject ?? [];
                if (previous is not null && JsonNode.DeepEquals(previous, last))
                {
                    throw new CliProblemException(new CliProblem("internal", "syncStalled",
                        $"sync.pull answered the same result twice (step '{(string?)last["step"]}', cursor '{(string?)last["cursor"]}') while it still had more.",
                        Hint: "Check the host's version and sync state, then run the sync again."));
                }
                previous = last;
                Tally(last, conflicts, ref written);
                // A dry run changes nothing, so the next step would be the same one.
                if (options.DryRun || (bool?)last["more"] != true || (string?)last["step"] is "awaitingApproval" or "upToDate" or "abandoned")
                {
                    break;
                }
            }
            return Report(connection, last, conflicts, written);
        });
        return command;
    }

    private static Command Push(CliContext context, Func<CliOutput> output)
    {
        var to = new Option<string>("--to") { Description = "The target environment from aronia.json.", Required = true, HelpName = "env" };
        var theirs = new Option<bool>("--theirs") { Description = "Take this environment's state for entries the target changed since the last push." };
        var reset = new Option<bool>("--reset") { Description = "Send this environment's change feed from the start." };
        var command = new Command("push",
            "Push this environment's (--env) changes to another (--to) as a sync changeset there (sync.changes here, sync.push there): applied directly in a development target, waiting for a person's approval everywhere else. Outside development the target must list this environment by name in Aronia:Sync:PushFrom. Files the target lacks are uploaded first.")
        {
            to, theirs, reset,
        };
        Verb.Connected(command, context, output, async (parse, local, ct) =>
        {
            using var target = Connection.Open(context, local.Output, parse.GetValue(to));
            var status = (await Exec.RunAsync(local, "system.status", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var identity = status?["identity"];
            var key = "push:" + ((string?)identity?["id"] ?? (string?)status?["environment"] ?? "unknown");
            var sources = (await Exec.RunAsync(target, "sync.sources", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var since = parse.GetValue(reset) ? null : (string?)sources?["items"]?.AsArray().FirstOrDefault(s => (string?)s!["name"] == key)?["cursor"];
            var conflicts = new JsonArray();
            var written = 0;
            JsonObject? page = null;
            JsonObject? last = null;
            for (var step = 0; step < MaxSteps; step++)
            {
                var read = new JsonObject { ["limit"] = 100 };
                if (since is not null)
                {
                    read["since"] = since;
                }
                page = (await Exec.RunAsync(local, "sync.changes", read, new ExecOptions(), ct).ConfigureAwait(false)).Data as JsonObject ?? [];
                var next = (string?)page["next"];
                if ((bool?)page["more"] == true && (next is null || string.Equals(next, since, StringComparison.Ordinal)))
                {
                    throw new CliProblemException(new CliProblem("internal", "syncStalled",
                        $"sync.changes answered more with the cursor '{(string?)page["since"] ?? since}' unchanged.",
                        Hint: "Check the host's version and sync state, then run the sync again."));
                }
                last = await SendAsync(local, target, page, parse.GetValue(theirs), parse.GetValue(reset) && step == 0, ct).ConfigureAwait(false);
                Tally(last, conflicts, ref written);
                if ((string?)last["step"] == "awaitingApproval")
                {
                    // An earlier push's changeset still waits for its approval there.
                    return Report(target, last, conflicts, written);
                }
                since = next;
                if ((bool?)page["more"] != true)
                {
                    break;
                }
            }
            var finish = (JsonObject)page!.DeepClone();
            finish["items"] = new JsonArray();
            finish["since"] = since;
            finish["more"] = false;
            // Finishing may set entries aside that wouldn't publish there first (more: true); the next call publishes the rest.
            for (var step = 0; step < MaxSteps; step++)
            {
                last = (await Exec.RunAsync(target, "sync.push", new JsonObject { ["changes"] = finish.DeepClone(), ["finish"] = true }, new ExecOptions(), ct).ConfigureAwait(false)).Data as JsonObject ?? [];
                Tally(last, conflicts, ref written);
                if ((bool?)last["more"] != true)
                {
                    break;
                }
            }
            return Report(target, last, conflicts, written);
        });
        return command;
    }

    private static Command Files(CliContext context, Func<CliOutput> output)
    {
        var from = new Option<string>("--from") { Description = "Only files from this source (its name in the host's Aronia:Sync:Sources); every source's when left out.", HelpName = "env" };
        // No --idempotency-key: each page is a call of its own (with its own after), and running the verb again is the retry.
        var dryRun = new Option<bool>("--dry-run") { Description = "Fetch nothing: list what would be fetched and what is here already." };
        var limit = new Option<int?>("--limit") { Description = "Files per call (1 to 100, default 100); every page is fetched either way.", HelpName = "n" };
        var command = new Command("files",
            "Fetch every file that still falls through to a sync source into this environment's (--env) blob store now, with sync.fetchFiles, page by page: what a site moved by sync does before its old host stops. Lists what failed and how many are left from every source; run it again to retry them.")
        {
            from,
            dryRun,
            limit,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var options = new ExecOptions(parse.GetValue(dryRun));
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var failed = new JsonArray();
            string? after = null;
            JsonObject? last = null;
            for (var step = 0; step < MaxSteps; step++)
            {
                var input = new JsonObject { ["limit"] = parse.GetValue(limit) ?? 100 };
                if (parse.GetValue(from) is { } source)
                {
                    input["source"] = source;
                }
                if (after is not null)
                {
                    input["after"] = after;
                }
                last = (await Exec.RunAsync(connection, "sync.fetchFiles", input, options, ct).ConfigureAwait(false)).Data as JsonObject ?? [];
                foreach (var file in last["files"]?.AsArray() ?? [])
                {
                    var outcome = (string?)file!["outcome"] ?? "";
                    counts[outcome] = counts.GetValueOrDefault(outcome) + 1;
                    if (outcome == "failed")
                    {
                        failed.Add(file.DeepClone());
                    }
                }
                var previous = after;
                after = (string?)last["next"];
                // A page that doesn't move on ends the loop, whatever it says.
                if ((bool?)last["more"] != true || after == previous)
                {
                    break;
                }
            }
            var data = new JsonObject
            {
                ["fetched"] = counts.GetValueOrDefault("fetched"),
                ["present"] = counts.GetValueOrDefault("present"),
                ["wouldFetch"] = counts.GetValueOrDefault("wouldFetch"),
                ["removed"] = counts.GetValueOrDefault("removed"),
                ["failed"] = failed,
                ["left"] = (long?)last?["left"] ?? 0,
            };
            var text = new StringBuilder();
            text.Append(options.DryRun
                ? $"{data["wouldFetch"]} file(s) to fetch, {data["present"]} here already"
                : $"{data["fetched"]} file(s) fetched, {data["present"]} here already, {failed.Count} failed; {data["left"]} still fall through");
            foreach (var file in failed)
            {
                text.Append($"\nfailed {file!["sha256"]} (asset {file["asset"]}, {file["name"]}) from {file["source"]}: {file["reason"]}");
            }
            if (!options.DryRun && failed.Count > 0)
            {
                text.Append($"\nRun {Invocation.Prefix} sync files again to retry them.");
            }
            return Exec.Print(connection.Output, data, text: text.ToString());
        });
        return command;
    }

    /// <summary>An idempotency key for one step of a pull: a key of its own for each step, the same one when the verb is run again with the same key.</summary>
    private static string StepKey(string key, int step)
    {
        // Leave a key the server refuses as it is, so its refusal is what the user sees.
        if (key.Length is 0 or > 255 || key.Any(char.IsControl))
        {
            return key;
        }
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return $"sync-pull:{step}:{hash}";
    }

    /// <summary>Sends a page; when the target lacks files the page names, downloads them here, uploads them there and sends it again.</summary>
    private static async Task<JsonObject> SendAsync(Connection local, Connection target, JsonObject page, bool theirs, bool reset, CancellationToken ct)
    {
        var input = new JsonObject { ["changes"] = page.DeepClone() };
        if (theirs)
        {
            input["theirs"] = true;
        }
        if (reset)
        {
            input["reset"] = true;
        }
        var result = (await Exec.RunAsync(target, "sync.push", input, new ExecOptions(), ct).ConfigureAwait(false)).Data as JsonObject ?? [];
        if ((string?)result["step"] != "missingBlobs")
        {
            return result;
        }
        var folder = Directory.CreateTempSubdirectory("aronia-sync-").FullName;
        try
        {
            foreach (var blob in result["missingBlobs"]?.AsArray() ?? [])
            {
                var sha = (string)blob!["sha256"]!;
                var name = (string?)blob["name"] ?? "file";
                var path = Path.Combine(folder, sha[..12] + "-" + Path.GetFileName(name));
                var asset = (string)blob["asset"]!;
                var download = await PlanExport.DownloadFileAsync(local, asset, name, sha, path, ct, signedIn: true).ConfigureAwait(false);
                if (!download.Saved)
                {
                    // One way for every file: the Authoring API (uploads.file, content:read), which serves restricted and
                    // unpublished assets alike and names no signed URL. Say what stopped it.
                    var problem = download.Problem;
                    var what = $"The file of the asset {asset} ({sha[..12]}…)";
                    throw problem switch
                    {
                        { Code: "refused" or "unauthenticated" } => new CliProblemException(new CliProblem(problem.Code, "asset",
                            $"{what} can't be read here to push it: the token here may not read files ({problem.Message})",
                            Hint: $"Sign in to this environment as a user who may read files ({Invocation.Prefix} login --env {local.Name}), or push from an environment whose user can.")),
                        { Code: "not_found" } => new CliProblemException(new CliProblem("not_found", "asset",
                            $"{what} is gone here, so it can't be pushed: {problem.Message}",
                            Hint: problem.Hint)),
                        _ => new CliProblemException(new CliProblem(problem?.Code ?? "unavailable", "asset",
                            $"{what} couldn't be read here to push it: {problem?.Message ?? $"the host answered HTTP {download.Status}"}",
                            Hint: problem?.Hint)),
                    };
                }
                await PlanAssets.EnsureUploadedAsync(target, path, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
        return (await Exec.RunAsync(target, "sync.push", input, new ExecOptions(), ct).ConfigureAwait(false)).Data as JsonObject ?? [];
    }

    private static void Tally(JsonObject result, JsonArray conflicts, ref int written)
    {
        written += result["applied"]?.AsArray().Count(a => (string?)a!["outcome"] is not "unchanged") ?? 0;
        foreach (var conflict in result["conflicts"]?.AsArray() ?? [])
        {
            conflicts.Add(conflict!.DeepClone());
        }
    }

    private static int Report(Connection connection, JsonObject? last, JsonArray conflicts, int written)
    {
        var data = new JsonObject
        {
            ["step"] = (string?)last?["step"],
            ["changeset"] = (string?)last?["changeset"],
            ["written"] = written,
            ["conflicts"] = conflicts,
            ["cursor"] = (string?)last?["cursor"],
        };
        if (HostAddresses.Page(connection.BaseUrl, (string?)last?["approvalPath"]) is { } page)
        {
            data["approvalUrl"] = page;
        }
        var text = new StringBuilder();
        text.Append($"{data["step"]}: {written} change(s) written");
        if (data["changeset"] is not null)
        {
            text.Append($" in changeset {data["changeset"]}");
        }
        if (data["approvalUrl"] is { } url)
        {
            text.Append($"; it waits for approval: {url}");
        }
        foreach (var conflict in conflicts)
        {
            text.Append($"\nconflict {conflict!["entry"]} ({conflict["type"]}): {conflict["reason"]}: {conflict["detail"]}");
        }
        return Exec.Print(connection.Output, data, text: text.ToString());
    }
}
