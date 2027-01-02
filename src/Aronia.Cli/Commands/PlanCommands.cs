using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Commands;

/// <summary><c>apply</c>, <c>export</c>, <c>seed</c> and <c>reset</c>: plans (docs/spec/08-agents.md#plans) and the local dev loop (11).</summary>
internal static class PlanCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return Apply(context, output);
        yield return Upload(context, output);
        yield return Export(context, output);
        yield return Seed(context, output);
        yield return Reset(context, output);
    }

    private static Command Apply(CliContext context, Func<CliOutput> output)
    {
        var plan = new Argument<string>("plan") { Description = "The plan file (YAML or JSON)." };
        var files = Files();
        var skipRefused = SkipRefusedFiles();
        var noWait = Common.NoWait();
        var noPublish = NoPublish();
        var title = Title();
        var description = Description();
        var check = new Option<bool>("--check") { Description = "Check the plan without applying it (plans.check): report every problem from the plan and the model (unknown types, fields, values, components, rich text, keys and references) with its step and field, and say what was not checked. Nothing is uploaded, written or published; there is no transaction or dry-run limit (the host's Aronia:Plans:CheckStepLimit caps steps, 50,000 by default). Exits 5 when it finds problems." };
        var empty = new Option<bool>("--empty") { Description = "Check the plan as if the database had no entries (plans.check with empty: true), as a seed is applied after aronia reset: stored entries, changesets, changes and drafts are ignored, and every key and id must come from the plan itself. Needs --check." };
        var command = new Command("apply",
            "Apply a plan file (plans.apply): its steps upsert into one changeset by deterministic id, published when the plan says so. A dry run is the real run rolled back; large plans apply as a run, followed to the end. With --check, check the plan without applying it (no transaction or dry-run limit; the host's check step cap applies, no uploads); with --empty it checks it against an empty database.")
        {
            plan, files, skipRefused, noWait, noPublish, title, description, check, empty,
        };
        var write = Common.WriteOptions.Add(command);
        command.Validators.Add(result =>
        {
            if (result.GetValue(empty) && !result.GetValue(check))
            {
                result.AddError("--empty needs --check: it checks a plan against an empty database without applying it.");
            }
            if (result.GetValue(check) && result.GetValue(write.DryRun))
            {
                result.AddError("--check can't be combined with --dry-run: --check checks the plan without applying it, and needs no dry run.");
            }
            if (result.GetValue(check) && result.GetValue(write.Confirm) is not null)
            {
                result.AddError("--check can't be combined with --confirm: --check changes nothing, so it needs no confirmation.");
            }
            if (result.GetValue(check) && result.GetValue(write.IdempotencyKey) is not null)
            {
                result.AddError("--check can't be combined with --idempotency-key: --check is a read, so there is nothing to repeat.");
            }
            if (result.GetValue(check) && result.GetValue(noWait))
            {
                result.AddError("--check can't be combined with --no-wait: --check starts no run to wait for.");
            }
            if (result.GetValue(check) && result.GetValue(skipRefused))
            {
                result.AddError("--check can't be combined with --skip-refused-files: --check uploads no files, so none can be refused.");
            }
        });
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var document = Named(WithoutPublish(PlanFile.Read(context, parse.GetValue(plan)!, parse.GetValue(files)), parse.GetValue(noPublish)),
                parse.GetValue(title), parse.GetValue(description));
            if (parse.GetValue(check))
            {
                return await CheckAsync(connection, document, parse.GetValue(empty), ct).ConfigureAwait(false);
            }
            return await ApplyAsync(connection, document, write.From(parse) with { Wait = !parse.GetValue(noWait) }, parse.GetValue(skipRefused), ct).ConfigureAwait(false);
        });
        return command;
    }

    private static Command Upload(CliContext context, Func<CliOutput> output)
    {
        var file = new Argument<string>("file") { Description = "The file to upload." };
        var command = new Command("upload",
            "Upload a file (uploads.create, streamed): prints its blob (sha256, media type, dimensions). An asset entry references it: create image blob='{\"sha256\":\"…\"}' alt=…, or $asset in a plan. Uploads only what the host doesn't have.")
        {
            file,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var path = context.ResolvePath(parse.GetValue(file)!);
            if (!File.Exists(path))
            {
                throw new CliProblemException(new CliProblem("usage", "fileNotFound", $"There is no file '{parse.GetValue(file)}'."));
            }
            var sha = await PlanAssets.EnsureUploadedAsync(connection, path, ct).ConfigureAwait(false);
            var blob = await Exec.RunAsync(connection, "uploads.get", new JsonObject { ["sha256"] = sha }, new ExecOptions(), ct).ConfigureAwait(false);
            return Exec.Print(connection.Output, blob.Data, text: $"{blob.Data?["sha256"]} {blob.Data?["mediaType"]} {blob.Data?["size"]} bytes" +
                (blob.Data?["width"] is JsonValue w ? $" {w}×{blob.Data?["height"]}" : ""));
        });
        return command;
    }

    public static async Task<int> ApplyAsync(Connection connection, JsonObject document, ExecOptions options, bool skipRefusedFiles, CancellationToken ct)
    {
        // Files the plan names with $asset and $blob go up first (only those the host doesn't have).
        if (!skipRefusedFiles)
        {
            await PlanAssets.UploadAsync(connection, document, ct).ConfigureAwait(false);
        }
        else
        {
            var refused = await PlanAssets.TryUploadAsync(connection, document, ct).ConfigureAwait(false);
            if (refused.Count > 0)
            {
                var skipped = await PlanSkips.RemoveAsync(connection, document, refused, ct).ConfigureAwait(false);
                if (skipped.Kept.Count > 0)
                {
                    throw PlanAssets.Refused(refused, skipped.Kept);
                }
                foreach (var warning in skipped.Warnings)
                {
                    connection.Output.Warnings.Add(warning);
                }
            }
        }
        // Anything else than true or false is the host's to refuse.
        var publishes = document["publish"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
        var result = await Exec.RunAsync(connection, "plans.apply", new JsonObject { ["plan"] = document }, options with { ForceConfirmation = publishes, ChangesNothing = ChangesNothing }, ct).ConfigureAwait(false);
        return Exec.Print(connection.Output, result.Data, text: PlanText(result.Data));
    }

    /// <summary><c>aronia apply --check</c>: checks the plan (plans.check) and exits 5 when it has problems.</summary>
    private static async Task<int> CheckAsync(Connection connection, JsonObject document, bool empty, CancellationToken ct)
    {
        var result = await CheckPlanAsync(connection, document, empty, ct).ConfigureAwait(false);
        var text = PlanCheckText(result.Data);
        Exec.Print(connection.Output, result.Data, text: text);
        return (bool?)result.Data?["valid"] == true ? ExitCodes.Ok : ExitCodes.Conflict;
    }

    /// <summary>The check <c>apply --check</c> and reset make: hashes the plan's local files and calls <c>plans.check</c>.</summary>
    private static async Task<CallResult> CheckPlanAsync(Connection connection, JsonObject document, bool empty, CancellationToken ct)
    {
        // Files are not uploaded: their SHA-256 goes into the plan so plans.check can check everything else.
        await PlanAssets.FillHashesAsync(document, ct).ConfigureAwait(false);
        var input = new JsonObject { ["plan"] = document };
        if (empty)
        {
            input["empty"] = true;
        }
        try
        {
            return await Exec.RunAsync(connection, "plans.check", input, new ExecOptions(), ct).ConfigureAwait(false);
        }
        finally
        {
            // A reset checks and then applies the same document: leave it free to go into the next call.
            input.Remove("plan");
        }
    }

    private static string PlanCheckText(JsonNode? data)
    {
        var text = new StringBuilder();
        var valid = (bool?)data?["valid"] == true;
        var count = (int?)data?["problemCount"] ?? 0;
        var problems = data?["problems"]?.AsArray() ?? [];
        if (valid)
        {
            text.Append("valid");
        }
        else
        {
            text.Append($"{count} {(count == 1 ? "problem" : "problems")}");
            foreach (var problem in problems)
            {
                if (problem is not JsonObject p)
                {
                    continue;
                }
                var step = (int?)p["step"];
                var path = (string?)p["path"] ?? "";
                var message = (string?)p["message"] ?? "";
                var stage = (bool?)p["publishOnly"] == true ? " (refused when publishing)" : "";
                text.Append($"\n  {(step is { } s ? $"step {s}" : "plan")} {path}: {message}{stage}");
            }
            if (count > problems.Count)
            {
                text.Append($"\n  ({count} in all; showing the first {problems.Count})");
            }
        }
        var warnings = data?["warnings"]?.AsArray() ?? [];
        var warningCount = (int?)data?["warningCount"] ?? 0;
        if (warningCount > 0)
        {
            var onlyPublishing = warnings.Count > 0 && warnings.All(w => (bool?)w?["publishOnly"] == true);
            text.Append(onlyPublishing
                ? $"\n{warningCount} publishing {(warningCount == 1 ? "warning" : "warnings")} (applying accepts the plan; publishing refuses it):"
                : $"\n{warningCount} {(warningCount == 1 ? "warning" : "warnings")}:");
            foreach (var warning in warnings)
            {
                if (warning is not JsonObject w)
                {
                    continue;
                }
                var step = (int?)w["step"];
                var path = (string?)w["path"] ?? "";
                var message = (string?)w["message"] ?? "";
                var stage = !onlyPublishing && (bool?)w["publishOnly"] == true ? " (refused when publishing)" : "";
                text.Append($"\n  {(step is { } s ? $"step {s}" : "plan")} {path}: {message}{stage}");
            }
            if (warningCount > warnings.Count)
            {
                text.Append($"\n  ({warningCount} in all; showing the first {warnings.Count})");
            }
        }
        var keys = data?["unresolvedKeys"]?.AsArray() ?? [];
        if (keys.Count > 0)
        {
            text.Append("\nkeys no step defines (applying looks them up in stored entries; not checked):");
            foreach (var key in keys)
            {
                if (key is JsonObject k)
                {
                    text.Append($"\n  step {k["step"]} {k["path"]}: {k["key"]}");
                }
            }
            var keyCount = (int?)data?["unresolvedKeyCount"] ?? keys.Count;
            if (keyCount > keys.Count)
            {
                text.Append($"\n  ({keyCount} in all; showing the first {keys.Count})");
            }
        }
        var notChecked = data?["notChecked"]?.AsArray() ?? [];
        if (notChecked.Count > 0)
        {
            text.Append("\nnot checked:");
            foreach (var item in notChecked)
            {
                text.Append($"\n  - {item}");
            }
        }
        return text.ToString();
    }

    /// <summary>A plan's dry run that leaves nothing behind: no changeset, nothing published, every step unchanged, nothing it couldn't dry-run.</summary>
    private static bool ChangesNothing(JsonNode? data) =>
        data?["steps"] is JsonArray steps && data["changeset"] is null && (bool?)data["published"] != true && data["run"] is null
        && steps.All(s => (string?)s?["outcome"] == "unchanged")
        && !(data["warnings"]?.AsArray() ?? []).Any(w => (string?)w?["code"] == "notDryRun");

    private static string PlanText(JsonNode? data)
    {
        if (data?["run"] is JsonObject run && data["steps"] is not JsonArray { Count: > 0 })
        {
            return $"run {run["id"]}: {run["state"]} ({Invocation.Prefix} op runs.get run={run["id"]})";
        }
        if ((data?["warnings"]?.AsArray() ?? []).Any(w => (string?)w?["code"] == "notDryRun"))
        {
            // A publishing plan too large to dry-run: its dry run applied nothing (the warning says how to check it).
            return $"nothing applied: the plan's {data?["warnings"]!.AsArray().First(w => (string?)w?["code"] == "notDryRun")!["count"]} steps are too many to dry-run";
        }
        var counts = (data?["steps"]?.AsArray() ?? []).GroupBy(s => (string?)s!["outcome"] ?? "?").Select(g => $"{g.Count()} {g.Key}");
        var text = new StringBuilder($"changeset {data?["changeset"] ?? "(none)"}: {string.Join(", ", counts)}");
        text.Append((bool?)data?["published"] == true ? "; published" : "; not published");
        foreach (var step in data?["steps"]?.AsArray() ?? [])
        {
            if ((string?)step!["outcome"] != "unchanged")
            {
                text.Append($"\n  {step["index"]}: {step["action"]}");
                if ((string?)step["type"] is { Length: > 0 } type)
                {
                    text.Append($" {OneLine(type)}");
                }
                if ((string?)step["title"] is { Length: > 0 } title)
                {
                    text.Append($" '{StepTitle(title)}'");
                }
                if ((string?)step["key"] is { Length: > 0 } key)
                {
                    text.Append($" ({OneLine(key)})");
                }
                text.Append($" {step["entry"]} {step["outcome"]}");
            }
        }
        return text.ToString();
    }

    /// <summary>A step's title on one line, safe for a terminal and cut to 80 characters.</summary>
    private static string StepTitle(string title)
    {
        var safe = OneLine(title);
        if (safe.Length <= 80)
        {
            return safe;
        }
        var cut = char.IsHighSurrogate(safe[78]) ? 78 : 79;
        return string.Concat(safe.AsSpan(0, cut), "…");
    }

    /// <summary>Text with line breaks folded to spaces, safe for a terminal.</summary>
    private static string OneLine(string text) =>
        TerminalText.Safe(text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' '));

    private static Command Seed(CliContext context, Func<CliOutput> output)
    {
        var files = Files();
        var skipRefused = SkipRefusedFiles();
        var noPublish = NoPublish();
        var title = Title();
        var description = Description();
        var ifEmpty = new Option<bool>("--if-empty")
        {
            Description = "Apply the seed plan only when the database has no entries (system.hasEntries): skip when it has any, deleted entries included, and print { \"seeded\": false, \"reason\": \"hasEntries\" } in JSON. The AppHost runs the seed with it.",
        };
        var command = new Command("seed", "Apply the project's seed plan (seed in aronia.json, default seed/plan.yaml). It is idempotent: applying it again repairs what drifted. With --if-empty it skips a database that already has any entries.")
        {
            files, skipRefused, noPublish, title, description, ifEmpty,
        };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            if (parse.GetValue(ifEmpty) && await HasEntriesAsync(connection, ct).ConfigureAwait(false))
            {
                return Exec.Print(output(), new JsonObject
                {
                    ["seeded"] = false,
                    ["reason"] = "hasEntries",
                }, text: $"Seed skipped: the database has entries; apply the seed plan with {Invocation.Prefix} seed.");
            }
            var path = SeedPath(connection);
            var document = Named(WithoutPublish(PlanFile.Read(context, path, parse.GetValue(files)), parse.GetValue(noPublish)),
                parse.GetValue(title), parse.GetValue(description));
            return await ApplyAsync(connection, document, write.From(parse), parse.GetValue(skipRefused), ct).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>
    /// Whether the database has any entry, read through <c>system.hasEntries</c>: the one check <c>aronia dev</c> and
    /// <c>aronia seed --if-empty</c> use, whatever the caller's rights.
    /// </summary>
    internal static async Task<bool> HasEntriesAsync(Connection connection, CancellationToken ct)
    {
        var data = (await Exec.RunAsync(connection, "system.hasEntries", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
        if (data?["hasEntries"] is JsonValue value && value.TryGetValue<bool>(out var hasEntries))
        {
            return hasEntries;
        }
        throw new CliProblemException(new CliProblem("internal", "badResponse", "The host's answer to system.hasEntries has no hasEntries."));
    }

    private static Option<string?> Files() => new("--files")
    {
        Description = "Look up the files the plan's $asset and $blob values name in this folder instead of the plan's folder (the same rules hold inside it: no absolute paths, '..' or links out). $markdown and $html files stay relative to the plan's folder.",
        HelpName = "dir",
    };

    private static Option<bool> SkipRefusedFiles() => new("--skip-refused-files")
    {
        Description = "When the host refuses some of the plan's files, leave them out of optional fields and reference lists, with a warning naming the step, field and file, instead of refusing the plan. A refused file in a required field, a new asset's own file, or one inside rich text still refuses the plan.",
    };

    private static Option<bool> NoPublish() => new("--no-publish")
    {
        Description = "Keep the plan's changeset open instead of publishing it (the plan's publish: false), for example where publishing needs a person's approval: request a review of it then.",
    };

    private static Option<string?> Title() => new("--title")
    {
        Description = "Name the plan's new changeset this instead of the plan's changeset.title: say what changed since the plan was last applied. An open changeset the plan writes into (changeset.id) keeps its title.",
        HelpName = "text",
    };

    private static Option<string?> Description() => new("--description")
    {
        Description = "Describe the plan's new changeset with this instead of the plan's changeset.description.",
        HelpName = "text",
    };

    /// <summary>The plan with its changeset's title and description replaced by those given. The host checks them, as it does the plan's own.</summary>
    private static JsonObject Named(JsonObject document, string? title, string? description)
    {
        if (title is null && description is null)
        {
            return document;
        }
        if (document["changeset"] is null)
        {
            document["changeset"] = new JsonObject();
        }
        // Anything else than an object is the host's to refuse.
        if (document["changeset"] is JsonObject changeset)
        {
            ContentCommands.Put(changeset, "title", title);
            ContentCommands.Put(changeset, "description", description);
        }
        return document;
    }

    /// <summary>The plan with its <c>publish</c> set to false when <paramref name="noPublish"/> is given.</summary>
    private static JsonObject WithoutPublish(JsonObject document, bool noPublish)
    {
        if (noPublish)
        {
            document["publish"] = false;
        }
        return document;
    }

    private static string SeedPath(Connection connection)
    {
        var path = connection.Config?.SeedPlan ?? throw new CliProblemException(new CliProblem("usage", "noConfig", "There is no aronia.json here or above, so there is no seed plan.",
            Hint: "Run it in the project."));
        return File.Exists(path) ? path : throw new CliProblemException(new CliProblem("usage", "fileNotFound", $"The seed plan {connection.Context.Display(path)} doesn't exist.",
            Hint: "Write one (docs/spec/08-agents.md#plans), or point seed in aronia.json at it."));
    }

    private static Command Reset(CliContext context, Func<CliOutput> output)
    {
        var noSeed = new Option<bool>("--no-seed") { Description = "Leave the database empty instead of reading, checking and applying the seed plan again." };
        var command = new Command("reset", "Delete all content in a development or test environment (system.reset) and apply the seed plan again. The seed plan is read and checked against an empty database first (plans.check with empty: true), so a missing or invalid seed deletes nothing; --no-seed skips it. Users and tokens stay. Refused in staging and production. Confirmed first.") { noSeed };
        var write = Common.WriteOptions.Add(command);
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var options = write.From(parse);
            var noSeedGiven = parse.GetValue(noSeed);
            JsonObject? seed = null;
            JsonNode? checkedSeed = null;
            if (!noSeedGiven)
            {
                try
                {
                    var seedPath = SeedPath(connection);
                    var document = PlanFile.Read(context, seedPath);
                    seed = document;
                    checkedSeed = await CheckSeedAsync(connection, document, context.Display(seedPath), ct).ConfigureAwait(false);
                }
                catch (CliProblemException e)
                {
                    throw new CliProblemException(NothingDeleted(e.Problem));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new CliProblemException(NothingDeleted(new CliProblem("internal", "fileSystem", e.Message, Hint: "Check the path and its permissions.")));
                }
            }
            var reset = await Exec.RunAsync(connection, "system.reset", [], options, ct).ConfigureAwait(false);
            if (noSeedGiven)
            {
                return Exec.Print(output(), reset.Data, text: $"{reset.Data?["entries"]} entries {(options.DryRun ? "would be" : "were")} deleted.");
            }
            if (options.DryRun)
            {
                var data = reset.Data is JsonObject resetData ? resetData : new JsonObject();
                data["seed"] = checkedSeed?.DeepClone();
                var seedText = checkedSeed is null ? "not checked (too large)" : PlanCheckText(checkedSeed);
                return Exec.Print(output(), data, text: $"{reset.Data?["entries"]} entries would be deleted; seed: {seedText}");
            }
            try
            {
                await PlanAssets.UploadAsync(connection, seed!, ct).ConfigureAwait(false);
                var applied = await Exec.RunAsync(connection, "plans.apply", new JsonObject { ["plan"] = seed }, new ExecOptions(IdempotencyKey: null), ct).ConfigureAwait(false);
                return Exec.Print(output(), new JsonObject { ["reset"] = reset.Data?.DeepClone(), ["seed"] = applied.Data?.DeepClone() },
                    text: $"{reset.Data?["entries"]} entries deleted; seed: {PlanText(applied.Data)}");
            }
            catch (CliProblemException e)
            {
                throw new CliProblemException(AfterReset(e.Problem));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CliProblemException(AfterReset(new CliProblem("internal", "fileSystem", e.Message)));
            }
        });
        return command;
    }

    /// <summary>
    /// The empty check a reset makes before it deletes anything. Returns the check's answer, or null when the plan is
    /// too large to check: that is a warning, and the reset goes on. A plan with problems stops the reset with exit 5.
    /// </summary>
    private static async Task<JsonNode?> CheckSeedAsync(Connection connection, JsonObject seed, string seedDisplay, CancellationToken ct)
    {
        CallResult result;
        try
        {
            result = await CheckPlanAsync(connection, seed, empty: true, ct).ConfigureAwait(false);
        }
        catch (CliProblemException e) when (e.Problem.Code == "usage" && e.Problem.Reason == "tooComplex")
        {
            connection.Output.Warnings.Add(
                $"The seed plan is too large to check (tooComplex), so the reset goes on without checking it: {e.Problem.Message}");
            return null;
        }
        var data = result.Data;
        var valid = (bool?)data?["valid"] == true;
        var problems = data?["problems"]?.AsArray() ?? [];
        var otherProblems = problems.Where(p => (string?)p?["reason"] != "tooComplex").ToArray();
        if (!valid && otherProblems.Length > 0)
        {
            throw new CliProblemException(new CliProblem("validation", "planInvalid",
                $"The seed plan can't be applied to an empty database.\n{PlanCheckText(data)}",
                Hint: $"Fix the plan and check it with {Invocation.Prefix} apply {seedDisplay} --check --empty.",
                Details: new JsonObject { ["check"] = data?.DeepClone() }));
        }
        if (!valid)
        {
            var message = (string?)problems.FirstOrDefault()?["message"] ?? "plans.check stopped at its limit.";
            connection.Output.Warnings.Add($"The seed plan is too large to check (tooComplex), so the reset goes on without checking it: {message}");
        }
        return data;
    }

    private static CliProblem NothingDeleted(CliProblem problem) => problem with
    {
        Message = $"{problem.Message} Nothing was deleted. To delete the content without the seed, run {Invocation.Prefix} reset --no-seed.",
    };

    private static CliProblem AfterReset(CliProblem problem) => problem with
    {
        Message = $"The content was deleted, but the seed wasn't applied: {problem.Message}",
        // Not the hint of plans.apply: it would confirm this command, which deletes again.
        Hint = $"Run {Invocation.Prefix} seed to apply it, once what stopped it is fixed.",
        Fix = Invocation.Fix("seed"),
    };

    private static Command Export(CliContext context, Func<CliOutput> output)
    {
        var refs = new Argument<string[]>("ref") { Description = "Entries to export by id, path (/news/hello) or URL (leave out to export by --type, or everything).", Arity = ArgumentArity.ZeroOrMore };
        var types = new Option<string[]>("--type") { Description = "Export every entry of this type (repeat it).", HelpName = "type", AllowMultipleArgumentsPerToken = true };
        var site = new Option<string?>("--site") { Description = "Only entries of this site.", HelpName = "site" };
        var withRefs = new Option<bool>("--with-refs") { Description = "Add the entries the exported ones reference, and theirs." };
        var outDir = new Option<string?>("--out", "-o") { Description = "The folder to write the plan into (plan.yaml).", HelpName = "dir" };
        var into = new Option<string?>("--into")
        {
            Description = "Write the entries into this plan (a seed written with keys) instead: its steps keep their keys, references to its entries are $key, rich text is Markdown (in the plan's own text files where it names them), new entries are added with a key and deleted ones removed.",
            HelpName = "plan",
        };
        var publishedAt = new Option<bool>("--published-at")
        {
            Description = "Give each published entry's create step the time it was first published (publishedAt), so applying the plan elsewhere keeps it (that needs the permission content.backdate there). With --into, steps that give one keep it either way.",
        };
        var command = new Command("export", "Export entries as a plan folder (plan.yaml, and published assets' files in files/): name entries by id, path or URL; each becomes a step that creates it by id with its visibility and its fields per locale, ready for aronia apply in any environment (a plan with a visibility needs the permission content.visibility there). With --into, write them into an existing plan instead.")
        {
            refs, types, site, withRefs, publishedAt, outDir, into,
        };
        command.Validators.Add(result =>
        {
            if ((result.GetValue(outDir) is null) == (result.GetValue(into) is null))
            {
                result.AddError("Give --out <dir> (a new plan folder) or --into <plan> (an existing plan), not both.");
            }
        });
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            using var files = new FileBatch();
            if (parse.GetValue(into) is { } target)
            {
                var merged = await PlanMerge.MergeAsync(connection, context, target, parse.GetValue(refs) ?? [], parse.GetValue(types) ?? [], parse.GetValue(site), parse.GetValue(withRefs),
                    parse.GetValue(publishedAt), ct, files).ConfigureAwait(false);
                var path = context.ResolvePath(target);
                var body = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? merged.Plan.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = CliJsonContext.Default }) + "\n"
                    : merged.Text ?? merged.Header + YamlWriter.Write(merged.Plan);
                await files.WriteTextAsync(path, body, ct).ConfigureAwait(false);
                // Text files come after the plan: if writing the plan fails, none has changed.
                await merged.WriteTextFilesAsync(files, ct).ConfigureAwait(false);
                files.Commit(ct);
                if (merged.DroppedComments)
                {
                    connection.Output.Warnings.Add(merged.Text is null
                        ? $"Comments inside {context.Display(path)} weren't kept (only the ones at its top)."
                        : $"Comments inside the steps that changed in {context.Display(path)} weren't kept (the ones before them were).");
                }
                if (merged.Lost.Count > 0)
                {
                    const int shown = 10;
                    connection.Output.Warnings.Add($"Properties this CLI doesn't know weren't kept in {context.Display(path)}: {string.Join(", ", merged.Lost.Take(shown))}" +
                        (merged.Lost.Count > shown ? $" and {merged.Lost.Count - shown} more." : "."));
                }
                var count = merged.Plan["steps"]!.AsArray().Count;
                return Exec.Print(output(), new JsonObject
                {
                    ["plan"] = context.Display(path),
                    ["steps"] = count,
                    ["added"] = new JsonArray([.. merged.Added.Select(k => (JsonNode)k)]),
                    ["removed"] = new JsonArray([.. merged.Removed.Select(k => (JsonNode)k)]),
                    ["texts"] = new JsonArray([.. merged.Texts.Select(t => (JsonNode)t)]),
                }, text: $"Wrote {context.Display(path)} ({count} steps; {merged.Added.Count} added, {merged.Removed.Count} removed, {merged.Texts.Count} text files).");
            }
            var folder = context.ResolvePath(parse.GetValue(outDir)!);
            var plan = await PlanExport.BuildAsync(connection, parse.GetValue(refs) ?? [], parse.GetValue(types) ?? [], parse.GetValue(site), parse.GetValue(withRefs), folder,
                parse.GetValue(publishedAt), ct, files).ConfigureAwait(false);
            var file = Path.Combine(folder, "plan.yaml");
            files.WriteText(file, text =>
            {
                text.Write("# Exported by aronia export. Apply it with: aronia apply plan.yaml\n");
                YamlWriter.Write(text, plan);
            });
            files.Commit(ct);
            var steps = plan["steps"]!.AsArray().Count;
            return Exec.Print(output(), new JsonObject { ["plan"] = context.Display(file), ["steps"] = steps }, text: $"Wrote {context.Display(file)} ({steps} steps).");
        });
        return command;
    }
}
