using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Plans;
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

    private static async Task<Guid> ApplySetupAsync(AroniaTestHost host, JsonObject plan) =>
        (await host.ApplyAsync(System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(plan.ToJsonString(), Aronia.Json.AroniaJson.Options)!)).Changeset!.Value;

    private static string? AllowedDifference(JsonObject plan, bool checkValid, bool applyOk, string? applyCode, string applyText, JsonArray problems, JsonArray notChecked)
    {
        string? Entry(string prefix) => notChecked.Select(n => (string?)n).FirstOrDefault(n => n is not null && n.StartsWith(prefix, StringComparison.Ordinal));
        bool Named(string prefix) => Entry(prefix) is not null;
        bool HasApply(string text) => applyText.Contains(text, StringComparison.Ordinal);

        // Check accepts a publishedAt on an existing entry that applying refuses because it differs from the first
        // publish (or because the entry is a shared draft that was never published).
        if (applyCode == "usage/badInput" && !applyOk && Named("publishedAt on an existing entry:") && (HasApply("first published at") || HasApply("original publish time")))
        {
            return "publishedAt on an existing entry";
        }
        // Check refuses a delete/unpublish after a write because it can't see that the write changed nothing;
        // applying drafted nothing and accepts the take-down.
        if (!checkValid && applyOk && Named("whether a write changes anything:") &&
            (problems.Any(p => (string?)p!["reason"] == "badInput" && ((string?)p["message"] ?? "").StartsWith("The changeset drafts ", StringComparison.Ordinal))
             || problems.All(p => (bool?)p!["publishOnly"] == true)))
        {
            return "whether a write changes anything";
        }
        // A parent's page type, site and child rules are tree placement, which is in notChecked (applying checks them
        // on create and move).
        if (!applyOk && applyCode == "validation/notAllowedChild" && Named("routes and tree placement:") &&
            (HasApply("parent") || HasApply("child") || HasApply("tree")))
        {
            return "tree placement";
        }
        if (!applyOk && applyCode == "not_found/route" && Named("routes and tree placement:") && HasApply("route"))
        {
            return "route parent";
        }
        if (!applyOk && Named("routes and tree placement:") &&
            ((applyCode == "usage/badInput" && (HasApply("sibling") || HasApply("tree") || HasApply("parent") || HasApply("after") || HasApply("before"))) ||
             (applyCode == "not_found/entry" && HasApply("parent"))))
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
        if ((bool)plan["publish"]! && !applyOk)
        {
            // Publishing validates what the check lists in notChecked.
            if (Named("routes and tree placement:") && (HasApply("route") || HasApply("root page") || HasApply("path") || HasApply("parent") || HasApply("visibility")))
            {
                return "routes";
            }
            if (Named("uniqueness:") && (HasApply("unique") || HasApply("like entry") || HasApply("singleton") || HasApply("already has the") || HasApply("already has its")))
            {
                return "uniqueness";
            }
            if (Named("stored fields the plan leaves alone:") &&
                (HasApply("required to publish") || HasApply("is required") || HasApply("must be") || HasApply("can't be published") || HasApply("fieldInvalid") || HasApply("field")))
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

    private static async Task<(bool Ok, string? Signature, string Why)> CompareAsync(AroniaTestHost host, JsonObject plan)
    {
        var check = await host.Authoring.PostJson("plans/check", new JsonObject { ["plan"] = plan.DeepClone() });
        var apply = await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() });
        var applyOk = apply.Status is HttpStatusCode.OK or HttpStatusCode.Created;
        var applyCode = applyOk ? "ok" : (string?)apply.Body?["code"] + "/" + (string?)apply.Body?["reason"];
        var applyText = applyOk ? "" : ((string?)apply.Body?["detail"] ?? apply.Body?.ToJsonString() ?? "");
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
        if (agrees)
        {
            return (true, null, "");
        }
        if (AllowedDifference(plan, valid, applyOk, applyCode, applyText, problems, notChecked) is { } rule)
        {
            return (true, null, $"allowed by {rule}");
        }
        var first = valid ? "valid" : string.Join(",", problems.Select(p => (string?)p!["code"] + "/" + (string?)p!["reason"]).Distinct());
        if (!applyOk)
        {
            first = valid ? "valid" : "other problems";
        }
        return (false, $"check {first} / apply {applyCode} {(detail.Length > 130 ? detail[..130] : detail)}", (valid ? "" : problems.ToJsonString()) + "\n   apply: " + applyText);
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
                        if (Chance(.08)) { step[Pick("after", "before")] = Target(Pick("landingPage", "legalPage") + "-" + Pick(States)); }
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
                if (Chance(.06)) { step["visibility"] = new JsonArray(Pick("public", "members", "zip")); }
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
}
