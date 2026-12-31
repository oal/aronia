using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Operations.Entries;
using Aronia.Plans;
using Aronia.Storage;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Random plans over stored entries in every lifecycle and changeset state: <c>plans.check</c> against a dry run of
/// <c>plans.apply</c>. A difference passes only through a named rule below that names the <c>notChecked</c> entry
/// covering it. <c>ARONIA_PROPERTY_ITERATIONS</c> sets the number of plans (default 300), and
/// <c>ARONIA_PROPERTY_SEED</c> sets the random seed (default 507).
/// </summary>
public sealed class PlanCheckParityTests
{
    private const string Ns = "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b30";
    private static readonly Guid Namespace = new(Ns);
    private static readonly string[] Types = ["author", "tag", "landingPage", "note", "article", "legalPage"];
    private static readonly string[] States = ["pub", "draft", "del", "this", "other", "abandoned", "absent", "thisdel", "thisunpub", "otherdel", "unpub", "thisedit"];

    private static int Seed => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var seed) ? seed : 507;

    private static int Plans => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var count) ? Math.Max(1, count) : 300;

    private static string Id(string key) => DeterministicId.Create(Namespace, key).ToString();

    private static JsonObject Good(string type, string key) => type switch
    {
        "author" => new() { ["name"] = "A " + key },
        "tag" => new() { ["label"] = "T " + new string([.. key.Where(char.IsLetter)]) },
        "note" => new() { ["heading"] = "N " + key },
        "legalPage" => new() { ["slug"] = key.ToLowerInvariant(), ["heading"] = "L " + key },
        "article" => new() { ["slug"] = key.ToLowerInvariant(), ["heading"] = "P " + key, ["publishedOn"] = "2027-03-01", ["author"] = new JsonObject { ["id"] = Id("author-pub") } },
        _ => new() { ["slug"] = key.ToLowerInvariant(), ["heading"] = "H " + key, ["publishedOn"] = "2027-03-01" },
    };

    private static JsonObject Create(string type, string key)
    {
        var step = new JsonObject { ["create"] = type, ["key"] = key, ["fields"] = Good(type, key) };
        if (type is "landingPage" or "article" or "legalPage")
        {
            step["site"] = "main";
        }
        if (type is "landingPage" or "legalPage" or "article" && key != "root")
        {
            step["parent"] = new JsonObject { ["id"] = Id("root") };
        }
        return step;
    }

    private static JsonObject Plan(IEnumerable<JsonNode> steps, bool publish, Guid? changeset = null)
    {
        var plan = new JsonObject
        {
            ["version"] = 1, ["namespace"] = Ns, ["publish"] = publish,
            ["steps"] = new JsonArray([.. steps.Select(s => s.DeepClone())]),
        };
        if (changeset is { } id)
        {
            plan["changeset"] = new JsonObject { ["id"] = id.ToString(), ["title"] = "T" };
        }
        return plan;
    }

    private static JsonObject PlanIn(Guid changeset, bool publish, params JsonNode[] steps)
    {
        var plan = Plan(steps, publish);
        plan["changeset"] = new JsonObject { ["id"] = changeset.ToString(), ["title"] = "T" };
        return plan;
    }

    private static async Task<Guid> ApplySetupAsync(AroniaTestHost host, JsonObject plan) =>
        (await host.ApplyAsync(System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!)).Changeset!.Value;

    private static string? AllowedDifference(JsonObject plan, bool checkValid, bool applyOk, string? applyCode, JsonObject? applyBody, JsonArray problems, JsonArray notChecked,
        Func<Guid, bool> isStored)
    {
        string? Entry(string prefix) => notChecked.Select(n => (string?)n).FirstOrDefault(n => n is not null && n.StartsWith(prefix, StringComparison.Ordinal));
        bool Named(string prefix) => Entry(prefix) is not null;
        var applyErrors = applyBody?["errors"] as JsonArray ?? [];
        var applyMessage = (string?)applyBody?["detail"] ?? applyBody?.ToJsonString() ?? "";
        bool HasApply(string text) => applyMessage.Contains(text, StringComparison.Ordinal);
        var steps = plan["steps"] as JsonArray ?? [];
        bool FieldInPlan(string key) => steps.OfType<JsonObject>().Any(s => s["fields"] is JsonObject fields &&
            fields.Any(p => EntryWrites.TopField(p.Key) == key));
        static string TopField(string pointer)
        {
            var rest = pointer.StartsWith("/fields/", StringComparison.Ordinal) ? pointer["/fields/".Length..] : pointer;
            var slash = rest.IndexOf('/');
            return slash < 0 ? rest : rest[..slash];
        }
        // The ids the plan's steps name, keyed or explicit; a create with neither is a fresh id applying made.
        var namedIds = new HashSet<string>(StringComparer.Ordinal);
        var createdIds = new HashSet<string>(StringComparer.Ordinal);
        var hasKeylessCreate = false;
        foreach (var step in steps.OfType<JsonObject>())
        {
            string? id = null;
            if (step["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var explicitId))
            {
                id = explicitId;
            }
            else if (step["key"] is JsonValue keyValue && keyValue.TryGetValue<string>(out var key) && plan["namespace"] is JsonValue nsValue && nsValue.TryGetValue<string>(out var ns) && Guid.TryParse(ns, out var nsId))
            {
                id = DeterministicId.Create(nsId, key).ToString();
            }
            if (step.ContainsKey("create"))
            {
                if (id is null)
                {
                    hasKeylessCreate = true;
                }
                else
                {
                    namedIds.Add(id);
                    createdIds.Add(id);
                }
            }
            foreach (var verb in new[] { "set", "move", "delete", "unpublish" })
            {
                if (step[verb] is JsonNode target)
                {
                    var targetId = TargetId(target, plan);
                    if (targetId is not null)
                    {
                        namedIds.Add(targetId);
                    }
                }
            }
        }
        bool StoredFieldLeftAlone()
        {
            if (applyCode is not ("validation/requiredMissing" or "validation/fieldInvalid") || applyErrors.Count == 0)
            {
                return false;
            }
            foreach (var error in applyErrors.OfType<JsonObject>())
            {
                var pointer = (string?)error["pointer"] ?? "";
                if (!pointer.StartsWith("/fields/", StringComparison.Ordinal))
                {
                    return false;
                }
                var field = TopField(pointer);
                if (FieldInPlan(field))
                {
                    return false;
                }
                var entry = (string?)error["entry"];
                // Only a stored entry's untouched field is left alone; a fresh create is checked for every field.
                if (entry is null || !Guid.TryParse(entry, out var entryId) || createdIds.Contains(entry) || hasKeylessCreate || !isStored(entryId))
                {
                    return false;
                }
            }
            return true;
        }
        static string? TargetId(JsonNode target, JsonObject plan)
        {
            if (target is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var given))
            {
                return given.ToString();
            }
            if (target is not JsonObject obj)
            {
                return null;
            }
            if (obj["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var explicitId) && Guid.TryParse(explicitId, out var parsed))
            {
                return parsed.ToString();
            }
            if (obj["$key"] is JsonValue keyValue && keyValue.TryGetValue<string>(out var key) && plan["namespace"] is JsonValue nsValue && nsValue.TryGetValue<string>(out var ns) && Guid.TryParse(ns, out var nsId))
            {
                return DeterministicId.Create(nsId, key).ToString();
            }
            return null;
        }
        // Check accepts a publishedAt on an existing entry that applying refuses because it differs from the first
        // publish (or because the entry is a shared draft that was never published).
        if (applyCode == "usage/badInput" && !applyOk && Named("publishedAt on an existing entry:") && (HasApply("first published at") || HasApply("original publish time")))
        {
            return "publishedAt on an existing entry";
        }
        // Check refuses a write-then-take-down (or a field issue on the value it sets) because it can't see the write
        // changes nothing; applying drafted nothing and accepts it. Only take-down refusals and publish-only field
        // issues on a field the plan's step gives count, and applying must report the relevant step as unchanged.
        var applySteps = applyBody?["steps"] as JsonArray ?? [];
        bool ApplyUnchanged(int index)
        {
            foreach (var s in applySteps.OfType<JsonObject>())
            {
                if ((int?)s["index"] == index && (string?)s["outcome"] == "unchanged")
                {
                    return true;
                }
            }
            return false;
        }
        bool ApplyUnchangedForEntryAtOrBefore(string? entryId, int problemIndex)
        {
            foreach (var s in applySteps.OfType<JsonObject>())
            {
                if (entryId is not null && (string?)s["entry"] == entryId && (int?)s["index"] <= problemIndex &&
                    (string?)s["outcome"] == "unchanged")
                {
                    return true;
                }
            }
            return false;
        }
        if (!checkValid && applyOk && Named("whether a write changes anything:") && problems.Count > 0 && problems.All(p =>
            {
                var parts = ((string?)p!["path"] ?? "").Split('/');
                var stepIndex = parts.Length >= 3 && parts[1] == "steps" && int.TryParse(parts[2], out var parsed) ? parsed : -1;
                if (stepIndex < 0 || stepIndex >= steps.Count)
                {
                    return false;
                }
                var message = (string?)p["message"] ?? "";
                if ((string?)p["code"] == "usage" && (string?)p["reason"] == "badInput" &&
                    (message.StartsWith("The changeset drafts ", StringComparison.Ordinal) || message.StartsWith("The changeset takes ", StringComparison.Ordinal)))
                {
                    return ApplyUnchangedForEntryAtOrBefore(EntryIdOfStep(plan, stepIndex), stepIndex) || ApplyUnchanged(stepIndex);
                }
                if ((bool?)p["publishOnly"] != true || (string?)p["code"] != "validation" ||
                    (string?)p["reason"] is not ("requiredMissing" or "fieldInvalid") ||
                    parts.Length < 5 || parts[3] != "fields")
                {
                    return false;
                }
                return steps[stepIndex] is JsonObject step && step["fields"] is JsonObject fields &&
                    fields.Any(g => EntryWrites.TopField(g.Key) == parts[4]) && ApplyUnchanged(stepIndex);
            }))
        {
            return "whether a write changes anything";
        }
        // A parent's page type, site and child rules are tree placement, which is in notChecked (applying checks them
        // on create and move).
        if (!applyOk && applyCode == "validation/notAllowedChild" && Named("routes and tree placement:") &&
            applyErrors.OfType<JsonObject>().All(e => ((string?)e["pointer"] ?? "").StartsWith("/parent", StringComparison.Ordinal) || ((string?)e["pointer"] ?? "").StartsWith("/fields", StringComparison.Ordinal)))
        {
            return "tree placement";
        }
        if (!applyOk && applyCode == "validation/treeCycle" && Named("routes and tree placement:") &&
            applyErrors.OfType<JsonObject>().All(e => ((string?)e["pointer"] ?? "").StartsWith("/parent", StringComparison.Ordinal) || (string?)e["pointer"] == "/move"))
        {
            return "tree placement";
        }
        if (!applyOk && applyCode == "not_found/route" && Named("routes and tree placement:") && HasApply("route"))
        {
            return "route parent";
        }
        if (!applyOk && Named("routes and tree placement:") &&
            ((applyCode == "usage/badInput" && (HasApply("sibling") || HasApply("after") || HasApply("before")) && !HasApply("aren't placed in a site's tree"))
             || (applyCode == "not_found/entry" && applyErrors.OfType<JsonObject>().All(e => (string?)e["pointer"] == "/parent" || ((string?)e["pointer"] ?? "").StartsWith("/parent/", StringComparison.Ordinal)))))
        {
            return "tree placement";
        }
        // A nested patch path on a stored entry is only checked at its top-level field; its stored value isn't read.
        if (!applyOk && Named("nested field paths on entries whose stored values aren't read") &&
            (applyCode is "usage/badPath" or "not_found/component" or "validation/fieldInvalid" or "usage/readOnlyField"
                || HasApply("patch path") || HasApply("no item with the key") || HasApply("retired") || HasApply("read-only")))
        {
            return "nested field paths on stored entries";
        }
        // Publishing checks that live content stays whole: its required references stay live and visible, pages keep
        // their live children, and published variants keep their invariant locale.
        if (!applyOk && Named("published content:") &&
            (applyCode is "validation/referenced" or "validation/requiredRefNotLive" or "validation/referenceRestricted"
                or "validation/invariantNotPublished" or "validation/liveChildren" or "validation/entryDeleted"
                or "validation/singleton" or "conflict/singletonExists"))
        {
            return "published content";
        }
        bool ApplyReasonIn(params string[] reasons) =>
            applyCode is not null && reasons.Any(r => applyCode.EndsWith("/" + r, StringComparison.Ordinal) || applyCode == r)
            || applyBody is not null && ((string?)applyBody["reason"] is { } reason && reasons.Contains(reason, StringComparer.Ordinal)
                || applyBody["code"] is { } code && reasons.Contains(code.ToString(), StringComparer.Ordinal))
            || applyErrors.OfType<JsonObject>().Any(e => (string?)e["code"] is { } errorCode && reasons.Contains(errorCode, StringComparer.Ordinal));
        if ((bool)plan["publish"]! && !applyOk)
        {
            // Publishing validates what the check lists in notChecked; the route failures match their reason codes.
            if (Named("routes and tree placement:") && ApplyReasonIn(
                "notAllowedChild", "parentNotLive", "treeCycle", "mountNotLive", "mountInUse", "addressReserved",
                "draftedChildren", "liveChildren", "routeTaken", "noRoomBetween", "route"))
            {
                return "routes";
            }
            if (Named("uniqueness:") && (HasApply("unique") || HasApply("like entry") || HasApply("singleton") || HasApply("already has the") || HasApply("already has its")))
            {
                return "uniqueness";
            }
            if (Named("stored fields the plan leaves alone:") && StoredFieldLeftAlone())
            {
                return "stored fields the plan leaves alone";
            }
            if (Named("references to stored entries outside the actor's grants:") && HasApply("reference"))
            {
                return "references outside the actor's grants";
            }
        }
        return null;
    }

    private static string? AllowedWarningDifference(JsonObject plan, List<string> checkWarnings, List<string> applyWarnings, JsonArray notChecked,
        Func<Guid, bool> isStored)
    {
        bool Named(string prefix) => notChecked.Select(n => (string?)n).Any(n => n is not null && n.StartsWith(prefix, StringComparison.Ordinal));
        var steps = plan["steps"] as JsonArray ?? [];
        static bool FieldGivenAtLastStep(JsonObject plan, JsonArray steps, string entryId, string field)
        {
            JsonObject? last = null;
            for (var i = 0; i < steps.Count; i++)
            {
                if (EntryIdOfStep(plan, i) == entryId && steps[i] is JsonObject step)
                {
                    last = step;
                }
            }
            return last?["fields"] is JsonObject fields && fields.Any(p => EntryWrites.TopField(p.Key) == field);
        }
        static bool FieldGivenAnywhere(JsonObject plan, JsonArray steps, string entryId, string field)
        {
            for (var i = 0; i < steps.Count; i++)
            {
                if (steps[i] is JsonObject step && step["fields"] is JsonObject fields &&
                    fields.Any(p => EntryWrites.TopField(p.Key) == field) && EntryIdOfStep(plan, i) == entryId)
                {
                    return true;
                }
            }
            return false;
        }
        static bool TryWarningEntry(string signature, out string entryId, out string field)
        {
            entryId = "";
            field = "";
            var space = signature.IndexOf(' ');
            var path = space < 0 ? "" : signature[(space + 1)..];
            var parts = path.Split('/');
            if (parts.Length < 5 || parts[1] != "entries" || parts[3] != "fields")
            {
                return false;
            }
            entryId = parts[2];
            field = parts[4];
            return true;
        }
        var checkSet = checkWarnings.ToHashSet(StringComparer.Ordinal);
        var applySet = applyWarnings.ToHashSet(StringComparer.Ordinal);
        var checkExtra = checkWarnings.Where(w => !applySet.Contains(w)).ToList();
        var applyExtra = applyWarnings.Where(w => !checkSet.Contains(w)).ToList();
        // A warning only the check gives for a field a step sets that applying finds already has that value: applying
        // drafted nothing, so it neither warns nor records the entry. Only a field the plan itself gives counts.
        if (checkExtra.Count > 0)
        {
            if (!Named("whether a write changes anything:") || applyExtra.Count > 0)
            {
                return null;
            }
            foreach (var signature in checkExtra)
            {
                if (!TryWarningEntry(signature, out var entryId, out var field) || !FieldGivenAnywhere(plan, steps, entryId, field))
                {
                    return null;
                }
            }
            return "whether a write changes anything";
        }
        // A warning only applying gives for a stored field the plan leaves alone: the check reads only what the plan
        // gives, while applying warns on the entry's final stored state. Only fields the plan does not give on a stored
        // entry count, never a fresh create's missing fields.
        if (applyExtra.Count > 0)
        {
            if (!Named("stored fields the plan leaves alone:"))
            {
                return null;
            }
            foreach (var signature in applyExtra)
            {
                if (!TryWarningEntry(signature, out var entryId, out var field) || field.Length == 0 ||
                    !Guid.TryParse(entryId, out var entryGuid) || !isStored(entryGuid) ||
                    FieldGivenAtLastStep(plan, steps, entryId, field))
                {
                    return null;
                }
            }
            return "stored fields the plan leaves alone";
        }
        return null;
    }

    private static string? EntryIdOfStep(JsonObject plan, int index)
    {
        if (plan["steps"] is not JsonArray steps || index < 0 || index >= steps.Count || steps[index] is not JsonObject step)
        {
            return null;
        }
        foreach (var verb in new[] { "set", "move", "delete", "unpublish" })
        {
            if (step[verb] is not JsonNode target)
            {
                continue;
            }
            if (target is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var given))
            {
                return given.ToString();
            }
            if (target is JsonObject obj)
            {
                if (obj["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var explicitId) && Guid.TryParse(explicitId, out var parsed))
                {
                    return parsed.ToString();
                }
                if (obj["$key"] is JsonValue keyValue && keyValue.TryGetValue<string>(out var key) && plan["namespace"] is JsonValue nsValue && nsValue.TryGetValue<string>(out var ns) && Guid.TryParse(ns, out var nsId))
                {
                    return DeterministicId.Create(nsId, key).ToString();
                }
            }
        }
        if (step["id"] is JsonValue stepId && stepId.TryGetValue<string>(out var explicitStepId) && Guid.TryParse(explicitStepId, out var stepParsed))
        {
            return stepParsed.ToString();
        }
        if (step["key"] is JsonValue stepKey && stepKey.TryGetValue<string>(out var stepKeyText) && plan["namespace"] is JsonValue nsv && nsv.TryGetValue<string>(out var nss) && Guid.TryParse(nss, out var nsGuid))
        {
            return DeterministicId.Create(nsGuid, stepKeyText).ToString();
        }
        return null;
    }

    private static List<string> WarningSignatures(JsonObject plan, JsonObject result, bool fromCheck)
    {
        var list = new List<string>();
        if (result["warnings"] is not JsonArray warnings)
        {
            return list;
        }
        foreach (var warning in warnings.OfType<JsonObject>())
        {
            var code = (string?)(fromCheck ? warning["reason"] : warning["code"]);
            var path = (string?)warning["path"] ?? "";
            // Only field warnings (requiredMissing/fieldInvalid) are what the check reports; applying also warns
            // about the plan's authoring details (unnamed entries, invariant-only locales, dry runs).
            if (code is not ("requiredMissing" or "fieldInvalid"))
            {
                continue;
            }
            // A stored entry's last writer step can differ between check (which does not read stored values) and apply;
            // compare the warning by the entry and field it is about, not the step index that reports it.
            var parts = path.Split('/');
            if (parts.Length >= 5 && parts[1] == "steps" && int.TryParse(parts[2], out var stepIndex) && parts[3] == "fields")
            {
                var entry = EntryIdOfStep(plan, stepIndex) ?? $"step:{stepIndex}";
                path = $"/entries/{entry}/fields/{string.Join('/', parts[4..])}";
            }
            list.Add($"{code} {path}");
        }
        list.Sort(StringComparer.Ordinal);
        return [.. list.Distinct(StringComparer.Ordinal)];
    }

    private static async Task<(bool Ok, string? Signature, string Why)> CompareAsync(AroniaTestHost host, JsonObject plan)
    {
        var check = await host.Authoring.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone() });
        var apply = await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() });
        var applyOk = apply.Status is HttpStatusCode.OK or HttpStatusCode.Created;
        var storage = host.Services.GetRequiredService<IStorage>();
        var layerId = plan["changeset"] is JsonObject cs && cs["id"] is JsonValue cid && cid.TryGetValue<string>(out var cidText) && Guid.TryParse(cidText, out var layerGuid) ? layerGuid : (Guid?)null;
        var storedCache = new Dictionary<Guid, bool>();
        bool IsStored(Guid id)
        {
            if (!storedCache.TryGetValue(id, out var stored))
            {
                var session = storage.BeginAsync(default).AsTask().GetAwaiter().GetResult();
                try
                {
                    var row = session.Content.GetEntryAsync(id, default).AsTask().GetAwaiter().GetResult();
                    stored = row is not null && (row.CreatedIn is null || row.CreatedIn == layerId);
                }
                finally
                {
                    session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                storedCache[id] = stored;
            }
            return stored;
        }
        var applyCode = applyOk ? "ok" : (string?)apply.Body?["code"] + "/" + (string?)apply.Body?["reason"];
        var applyBody = apply.Body as JsonObject;
        var applyText = applyOk ? "" : ((string?)applyBody?["detail"] ?? applyBody?.ToJsonString() ?? "");
        var detail = applyOk ? "" : Regex.Replace(applyText, "[0-9a-f]{8}-[0-9a-f-]{27}|'[^']*'|\\d+", "_");
        if (check.Status != HttpStatusCode.OK)
        {
            return (false, $"check HTTP {(int)check.Status} / apply {applyCode}", check.Body?.ToJsonString() ?? "");
        }
        var valid = (bool)check.Json["valid"]!;
        var problems = check.Json["problems"]!.AsArray();
        var notChecked = check.Json["notChecked"]!.AsArray();
        if ((int)apply.Status >= 500)
        {
            return (false, $"apply 500 {detail}", apply.Body!.ToJsonString());
        }
        var agrees = valid == applyOk && (applyOk || problems.Any(p => (string?)p!["code"] + "/" + (string?)p!["reason"] == applyCode));
        if (agrees && applyOk)
        {
            var checkWarnings = WarningSignatures(plan, check.Json, fromCheck: true);
            var applyWarnings = WarningSignatures(plan, apply.Json, fromCheck: false);
            if (!checkWarnings.SequenceEqual(applyWarnings, StringComparer.Ordinal))
            {
                if (AllowedWarningDifference(plan, checkWarnings, applyWarnings, notChecked, IsStored) is { } warningRule)
                {
                    return (true, null, $"allowed by {warningRule}");
                }
                return (false, $"check warnings [{string.Join("; ", checkWarnings)}] / apply warnings [{string.Join("; ", applyWarnings)}]", check.Json.ToJsonString() + "\n   apply: " + apply.Body?.ToJsonString());
            }
            return (true, null, "");
        }
        if (agrees)
        {
            return (true, null, "");
        }
        if (AllowedDifference(plan, valid, applyOk, applyCode, applyBody, problems, notChecked, IsStored) is { } rule)
        {
            return (true, null, $"allowed by {rule}");
        }
        var first = valid ? "valid" : string.Join(",", problems.Select(p => (string?)p!["code"] + "/" + (string?)p!["reason"]).Distinct());
        if (!applyOk)
        {
            first = valid ? "valid" : "other problems";
        }
        return (false, $"check {first} / apply {applyCode} {(detail.Length > 130 ? detail[..130] : detail)}", (valid ? "" : problems.ToJsonString()) + "\n   apply: " + (applyOk ? apply.Body?.ToJsonString() ?? "" : applyText));
    }

    [Fact]
    public async Task Random_plans_agree_between_check_and_apply_dry_run()
    {
        var seed = Seed;
        var count = Plans;
        await using var host = await Hosts.StartAsync();
        await ApplySetupAsync(host, Plan([Create("landingPage", "root")], true));
        await ApplySetupAsync(host, Plan(Types.SelectMany(t => new[] { "pub", "del", "thisdel", "thisunpub", "otherdel", "unpub", "thisedit" }
            .Select(s => (JsonNode)Create(t, t + "-" + s))), true));
        foreach (var type in Types)
        {
            await host.ExecuteAsync(new Aronia.Operations.Entries.DeleteEntry { Entry = new(Guid.Parse(Id(type + "-del"))) });
            await host.ExecuteAsync(new Aronia.Operations.Entries.UnpublishEntry { Entry = new(Guid.Parse(Id(type + "-unpub"))) });
            var draft = Create(type, type + "-draft");
            draft["type"] = type;
            draft.Remove("create");
            draft.Remove("key");
            draft["id"] = Id(type + "-draft");
            if (draft["parent"] is JsonObject parent)
            {
                draft["parent"] = parent["id"]!.DeepClone();
            }
            (await host.Authoring.PostJson("entries", draft)).Expect(HttpStatusCode.Created);
        }
        JsonNode TargetFor(string verb, string key) => new JsonObject { [verb] = new JsonObject { ["id"] = Id(key) } };
        var changeset = await ApplySetupAsync(host, Plan([.. Types.Select(t => Create(t, t + "-this")),
            .. Types.Select(t => TargetFor("delete", t + "-thisdel")), .. Types.Select(t => TargetFor("unpublish", t + "-thisunpub")),
            .. Types.Select(t =>
            {
                var step = (JsonObject)TargetFor("set", t + "-thisedit");
                step["fields"] = t is "tag" ? new JsonObject { ["label"] = "E" } : t is "author" ? new JsonObject { ["name"] = "E" } : new JsonObject { ["heading"] = "E" };
                return step;
            })], false));
        await ApplySetupAsync(host, Plan([.. Types.Select(t => Create(t, t + "-other")), .. Types.Select(t => TargetFor("delete", t + "-otherdel"))], false));
        var abandoned = await ApplySetupAsync(host, Plan(Types.Select(t => Create(t, t + "-abandoned")), false));
        await Database.ExecuteAsync(host, "UPDATE aronia.changesets SET state = $1 WHERE id = $2::uuid", "abandoned", abandoned);

        // Fixed coverage plans, always compared: the four rules a review broke to prove this test catches them
        // (required issues not reported, required reported for a stored field the plan leaves alone, a move of a
        // non-tree page, and taking down a part the named changeset drafts).
        var setPub = (JsonObject)TargetFor("set", "author-pub");
        setPub["fields"] = new JsonObject { ["bio"] = "b" };
        var moveTag = new JsonObject { ["move"] = new JsonObject { ["id"] = Id("tag-pub") }, ["parent"] = new JsonObject { ["$key"] = "root" } };
        foreach (var coverage in new[]
        {
            Plan([new JsonObject { ["create"] = "author", ["key"] = "coverage-missing" }], false),
            Plan([setPub], false),
            Plan([moveTag], false),
            PlanIn(changeset, false, TargetFor("delete", "author-thisedit")),
        })
        {
            var fixedResult = await CompareAsync(host, coverage);
            if (!fixedResult.Ok)
            {
                Assert.Fail($"seed {seed}, fixed coverage: {fixedResult.Signature}\n{coverage.ToJsonString()}\n{fixedResult.Why}");
            }
        }

        var random = new Random(seed);
        T Pick<T>(params T[] values) => values[random.Next(values.Length)];
        bool Chance(double p) => random.NextDouble() < p;

        JsonObject Fields(string type, string key, bool full)
        {
            var fields = full ? Good(type, key) : [];
            if (!full || Chance(.4))
            {
                switch (random.Next(12))
                {
                    case 0: fields["nope"] = 1; break;
                    case 1: fields[type == "tag" ? "label" : type == "author" ? "name" : "heading"] = Chance(.5) ? 3 : JsonValue.Create("x"); break;
                    case 2: if (type == "author") { fields["nickname"] = "n"; } else { fields["heading"] = null; } break;
                    case 3: if (type == "author") { fields["bio"] = "b"; } else { fields["summary"] = "s"; } break;
                    case 4: fields[type == "article" ? "author" : "body"] = type == "article" ? new JsonObject { ["$key"] = Pick(Types) + "-" + Pick(States) } : new JsonObject { ["$markdown"] = "[x](aronia:$" + Pick(Types) + "-" + Pick(States) + ")" }; break;
                    case 5: fields["sections"] = new JsonArray(new JsonObject { ["type"] = Pick("hero", "faq", "promo", "zip"), ["key"] = Pick("k", "k2"), ["fields"] = new JsonObject { [Pick("headline", "kicker", "text")] = "v" } }); break;
                    case 6: fields[Pick("seo.title", "seo.robots", "nope.deep", "sections[k:k].headline", "name.x")] = "t"; break;
                    case 7: fields["seo"] = new JsonObject { [Pick("title", "robots", "zip")] = "t" }; break;
                    case 8: fields["links"] = new JsonArray(new JsonObject { ["label"] = "l", [Pick("note", "key")] = "n" }); break;
                    case 9: fields["name"] = new JsonObject { ["$key"] = "author-pub" }; break;
                    case 10: fields["email"] = "not an email"; fields["name"] = Chance(.5) ? "" : "ok"; break;
                    default: fields["internalNote"] = "i"; break;
                }
            }
            return fields;
        }
        JsonNode Target(string key) => random.Next(8) switch
        {
            0 => JsonValue.Create(Id(key)),
            1 or 2 or 3 => new JsonObject { ["id"] = Id(key) },
            _ => new JsonObject { ["$key"] = key },
        };

        for (var n = 0; n < count; n++)
        {
            var entries = Enumerable.Range(0, 1 + random.Next(3)).Select(_ => (Type: Pick(Types), State: Pick(States))).ToArray();
            var steps = new List<JsonObject>();
            for (var k = 1 + random.Next(4); k > 0; k--)
            {
                var (type, state) = entries[random.Next(entries.Length)];
                var key = type + "-" + state;
                JsonObject step;
                switch (random.Next(10))
                {
                    case < 5:
                        step = Create(Chance(.93) ? type : Pick(Types), key);
                        step["fields"] = Fields(type, key, Chance(.8));
                        if (Chance(.2)) { step.Remove("fields"); }
                        if (Chance(.35)) { step["mode"] = Pick("create", "update", "upsert", "zap"); }
                        if (Chance(.15)) { step.Remove("site"); }
                        if (Chance(.1)) { step["site"] = Pick("docs", "main", "zip"); }
                        if (Chance(.1)) { step.Remove("parent"); }
                        if (Chance(.08)) { step["parent"] = Target(Pick(Types) + "-" + Pick(States)); }
                        // A placement (after/before, like visibility) turns an otherwise unchanged write on an existing
                        // entry into apply's "moved" or "updated" outcome, outside the narrowed no-op-write rule.
                        if (Chance(.08) && state == "absent") { step[Pick("after", "before")] = Target(Pick("landingPage", "legalPage") + "-" + Pick(States)); }
                        if (Chance(.05)) { step["publishedAt"] = Pick("2020-01-01T00:00:00Z", "2099-01-01T00:00:00Z"); }
                        if (Chance(.04)) { step.Remove("key"); }
                        break;
                    case < 8:
                        step = new JsonObject { ["set"] = Target(key), ["fields"] = Fields(type, key, false) };
                        break;
                    case 8:
                        step = new JsonObject { [Pick("delete", "unpublish")] = Target(key) };
                        break;
                    default:
                        step = Chance(.5)
                            ? new JsonObject { ["move"] = Target(key), ["parent"] = Target(Chance(.6) ? "root" : Pick(Types) + "-" + Pick(States)) }
                            : new JsonObject { [Pick("delete", "unpublish")] = Target(key) };
                        break;
                }
                if (Chance(.12) && !step.ContainsKey("delete") && !step.ContainsKey("move")) { step["locale"] = Pick("en", "nb", "xx"); }
                // Visibility on an existing entry can turn an otherwise unchanged write into apply's "updated" outcome,
                // which is outside the narrowed whether-a-write-changes-anything rule; fresh creates still exercise it.
                if (Chance(.06) && step.ContainsKey("create") && state == "absent") { step["visibility"] = new JsonArray(Pick("public", "members", "zip")); }
                steps.Add(step);
            }
            Guid? into = Chance(.3) ? changeset : null;
            // Publishing a plan into a changeset that holds entries the plan doesn't name hits a known apply bug
            // (it fails on main too, reported separately), so the parity generator only publishes into a new changeset.
            var publish = into is null && Chance(.2);
            var plan = Plan(steps, publish, into);
            var result = await CompareAsync(host, plan);
            if (!result.Ok)
            {
                var text = plan.ToJsonString();
                foreach (var type in Types)
                {
                    foreach (var state in States)
                    {
                        text = text.Replace(Id(type + "-" + state), $"<{type}-{state}>", StringComparison.Ordinal);
                    }
                }
                Assert.Fail($"seed {seed}, plan {n}: {result.Signature}\n{text}\n{result.Why}");
            }
        }
    }

    private static string? EmptyStricterCase(JsonObject plan, JsonObject problem)
    {
        if ((string?)problem["code"] != "not_found" || (string?)problem["reason"] != "entry")
        {
            return null;
        }
        if (problem["step"] is not JsonValue stepValue || !stepValue.TryGetValue<int>(out var index))
        {
            return null;
        }
        if (plan["steps"] is not JsonArray steps || index < 0 || index >= steps.Count || steps[index] is not JsonObject step)
        {
            return null;
        }
        var path = (string?)problem["path"] ?? "";
        if (path == $"/steps/{index}/set" && step["set"] is not null
            && (step["fields"] is null || step["fields"] is JsonObject { Count: 0 }))
        {
            return "set without fields on an unknown target";
        }
        if (path == $"/steps/{index}/parent" && step["create"] is not null && EntryIdOfStep(plan, index) is { } id)
        {
            for (var i = 0; i < index; i++)
            {
                if (steps[i] is JsonObject earlier && earlier["create"] is not null && EntryIdOfStep(plan, i) == id)
                {
                    return "parent of a repeated create";
                }
            }
        }
        return null;
    }

    private static async Task<(bool Ok, string? Why)> CompareEmptyAsync(AroniaTestHost host, JsonObject plan)
    {
        var check = await host.Authoring.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone(), ["empty"] = true });
        var apply = await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() });
        if (check.Status != HttpStatusCode.OK)
        {
            return (false, $"check HTTP {(int)check.Status}: {check.Body?.ToJsonString()}");
        }
        if ((int)apply.Status >= 500)
        {
            return (false, $"apply 500: {apply.Body?.ToJsonString()}");
        }
        var valid = (bool)check.Json["valid"]!;
        var applyOk = apply.Status is HttpStatusCode.OK or HttpStatusCode.Created;
        var problems = check.Json["problems"]!.AsArray();
        if (valid == applyOk)
        {
            return (true, null);
        }
        if (!valid && applyOk)
        {
            var allowed = problems.OfType<JsonObject>().Select(p => EmptyStricterCase(plan, p)).ToList();
            return allowed.All(a => a is not null)
                ? (true, $"allowed by {string.Join(", ", allowed.Distinct())}")
                : (false, $"check refused what apply accepted, beyond the two stricter cases: {problems.ToJsonString()}");
        }
        return (false, $"check valid, apply {apply.Status}: {apply.Body?.ToJsonString()}");
    }

    [Fact]
    public async Task Empty_checks_agree_with_apply_on_a_fresh_host_except_the_two_stricter_cases()
    {
        var seed = Seed;
        var count = Plans;
        await using var host = await Hosts.StartAsync();

        var fixedPlans = new[]
        {
            Plan([new JsonObject { ["set"] = new JsonObject { ["$key"] = "a" } }], false),
            Plan([Create("author", "a"), new JsonObject
            {
                ["create"] = "author", ["key"] = "a", ["parent"] = new JsonObject { ["$key"] = "missing" },
                ["fields"] = new JsonObject { ["name"] = "Again" },
            }], false),
        };
        foreach (var plan in fixedPlans)
        {
            var fixedResult = await CompareEmptyAsync(host, plan);
            if (!fixedResult.Ok)
            {
                Assert.Fail($"seed {seed}, fixed coverage: {fixedResult.Why}\n{plan.ToJsonString()}");
            }
        }

        var random = new Random(seed + 1039);
        T Pick<T>(params T[] values) => values[random.Next(values.Length)];
        bool Chance(double p) => random.NextDouble() < p;
        string[] createdKeys = ["a", "b", "c"];
        string[] targetKeys = ["root", "author-pub", "a", "b", "c", "missing"];
        JsonObject CreateStep(string type, string key)
        {
            var step = Create(type, key);
            if (step.ContainsKey("parent"))
            {
                if (Chance(.15))
                {
                    step["parent"] = new JsonObject { ["$key"] = "missing" };
                }
                else if (Chance(.1))
                {
                    step["parent"] = new JsonObject { ["path"] = "/nowhere" };
                }
            }
            if (Chance(.15))
            {
                step["fields"]!["nope"] = 1;
            }
            else if (Chance(.1))
            {
                step["fields"]!["name"] = 3;
            }
            if (Chance(.3))
            {
                step["mode"] = Pick("create", "update", "upsert", "zap");
            }
            return step;
        }
        JsonNode TargetFor(string key) => random.Next(5) switch
        {
            0 => JsonValue.Create(Id(key)),
            1 => new JsonObject { ["id"] = Id(key) },
            _ => new JsonObject { ["$key"] = key },
        };

        for (var n = 0; n < count; n++)
        {
            var steps = new List<JsonObject> { Create("landingPage", "root"), Create("author", "author-pub") };
            for (var k = 1 + random.Next(5); k > 0; k--)
            {
                var key = Pick(createdKeys);
                var type = Pick(Types);
                JsonObject step;
                switch (random.Next(10))
                {
                    case < 4:
                        step = CreateStep(type, key);
                        if (Chance(.12))
                        {
                            step["parent"] = new JsonObject { ["path"] = "/nowhere" };
                        }
                        break;
                    case < 6:
                        step = new JsonObject { ["set"] = TargetFor(Pick(targetKeys)) };
                        if (Chance(.75))
                        {
                            step["fields"] = random.Next(3) switch
                            {
                                0 => new JsonObject { ["bio"] = "x" },
                                1 => new JsonObject { ["heading"] = "H" },
                                _ => new JsonObject { ["heading"] = 3 },
                            };
                        }
                        break;
                    case < 7:
                        step = new JsonObject { [Pick("delete", "unpublish")] = TargetFor(Pick(targetKeys)) };
                        break;
                    case < 9:
                        step = new JsonObject { ["move"] = TargetFor(Pick("root", "missing")) };
                        if (Chance(.5))
                        {
                            step["parent"] = Pick(
                                new JsonObject { ["$key"] = "missing" },
                                new JsonObject { ["path"] = "/nowhere" });
                        }
                        break;
                    default:
                        step = new JsonObject
                        {
                            ["create"] = "author", ["key"] = key,
                            ["fields"] = new JsonObject { ["name"] = key, ["bio"] = Chance(.3) ? 3 : "Bio" },
                        };
                        if (Chance(.5))
                        {
                            step["parent"] = new JsonObject { ["$key"] = "missing" };
                        }
                        break;
                }
                steps.Add(step);
            }
            // A repeated create with a parent that doesn't exist: check refuses it, applying ignores the parent of an existing entry.
            if (Chance(.25))
            {
                steps.Add(new JsonObject
                {
                    ["create"] = "author", ["key"] = Pick(createdKeys), ["parent"] = new JsonObject { ["$key"] = "missing" },
                    ["fields"] = new JsonObject { ["name"] = "Repeated" },
                });
            }
            var plan = Plan(steps, false);
            var result = await CompareEmptyAsync(host, plan);
            if (!result.Ok)
            {
                Assert.Fail($"seed {seed}, plan {n}: {result.Why}\n{plan.ToJsonString()}");
            }
        }
    }
}
