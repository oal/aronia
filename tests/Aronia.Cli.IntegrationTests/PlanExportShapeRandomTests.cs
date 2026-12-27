using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Plans;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// A seeded random check of the three export promises over the plan shapes this change touches: create and set steps for
/// an author, an article and an image in random order, with visibility, a plain and a localized field, a localized field
/// under its earlier key, <c>$asset</c> values with and without texts, and one or two locales; then a few random edits.
/// An unchanged site leaves the plan byte for byte, an empty host gets the same content or a warning, and applying the
/// plan to the source reports nothing changed unless the plan's author wrote one value twice.
/// <c>ARONIA_PROPERTY_SEED</c> sets the seed (default 860) and <c>ARONIA_PROPERTY_ITERATIONS</c> the rounds (default 6).
/// </summary>
public sealed class PlanExportShapeRandomTests
{
    private const string Namespace = "8a6c1e4b-2d7f-4c93-a851-6b3e9f2d4c71";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Id(string ns, string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), key).ToString();

    private static int Seed => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var seed) ? seed : 860;

    private static int Iterations => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var count) ? Math.Max(1, count) : 6;

    private sealed class ShapeModel : IContentModel
    {
        private const string Hash = "sha256:exportshapes0000000000000000000";

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var caption = manifest["types"]!.AsArray().Single(t => (string)t!["key"]! == "image")!["fields"]!.AsArray()
                .OfType<JsonObject>().Single(f => (string?)f["key"] == "caption");
            caption["renamedFrom"] = new JsonArray("oldCaption");
            manifest["hash"] = Hash;
            return new ContentModel(manifest.ToJsonString(), Hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    private static Task<AroniaTestHost> StartHostAsync() => SampleHost.StartAsync<ShapeModel>();

    [Fact]
    public async Task Random_export_plan_shapes_keep_the_three_promises()
    {
        var seed = Seed;
        var count = Iterations;
        for (var round = 0; round < count; round++)
        {
            var roundSeed = unchecked(seed + round);
            try
            {
                await using var source = await StartHostAsync();
                await using var target = await StartHostAsync();
                using var from = new CliSession(source);
                using var to = new CliSession(target);
                await from.LoginAsync();
                await to.LoginAsync();
                await RoundAsync(roundSeed, source, target, from, to);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new InvalidOperationException(
                    $"PlanExportShapeRandomTests failed (ARONIA_PROPERTY_SEED={seed} ARONIA_PROPERTY_ITERATIONS={round + 1} replays this round)\n{e.Message}", e);
            }
        }
    }

    private static T Pick<T>(Random random, params T[] options) => options[random.Next(options.Length)];

    private static bool Chance(Random random, double p) => random.NextDouble() < p;

    private static string Tag(int seed)
    {
        var raw = unchecked((uint)seed).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        return string.Concat(raw.Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))));
    }

    private static JsonObject Plan(int seed, string ns, string tag, string assetId)
    {
        var random = new Random(seed);
        var twoLocales = Chance(random, 0.6);
        var only = Pick(random, "en", "nb");
        string[] locales = twoLocales ? ["en", "nb"] : [only];
        string Locale() => locales[random.Next(locales.Length)];
        string Text(string what) => what + " " + tag + " " + random.Next(100, 999);
        JsonArray? Vis(bool broad = false)
        {
            if (!Chance(random, 0.45))
            {
                return null;
            }
            var value = Pick(random, "public", "members", "staff", "signedIn");
            return new JsonArray(broad && value != "public" ? "public" : value);
        }
        void AddVis(JsonObject step, bool broad = false)
        {
            if (Vis(broad) is { } visibility)
            {
                step["visibility"] = visibility;
            }
        }
        JsonObject AssetValue()
        {
            var value = new JsonObject { ["$asset"] = "@files/dot.png" };
            if (Chance(random, 0.5))
            {
                value["alt"] = Text("Alt");
            }
            if (Chance(random, 0.4))
            {
                value[Pick(random, "caption", "oldCaption")] = Text("Cap");
            }
            return value;
        }
        JsonObject ImageFields()
        {
            var fields = new JsonObject();
            if (Chance(random, 0.8))
            {
                fields["alt"] = Text("Alt");
            }
            if (Chance(random, 0.7))
            {
                fields[Pick(random, "caption", "oldCaption")] = Text("Cap");
            }
            return fields;
        }

        var steps = new List<JsonObject>
        {
            new()
            {
                ["create"] = "landingPage", ["key"] = "front", ["site"] = "docs",
                ["fields"] = new JsonObject { ["slug"] = "front-" + tag, ["heading"] = "Front " + tag, ["publishedOn"] = "2026-01-01" },
            },
        };
        var movable = new List<JsonObject>();
        // Author: name is the plain field and bio the localized one.
        var authorCreate = new JsonObject
        {
            ["create"] = "author", ["key"] = "author", ["locale"] = locales.Contains("en") ? "en" : "nb",
            ["fields"] = new JsonObject { ["name"] = "Author " + tag },
        };
        if (Chance(random, 0.8))
        {
            authorCreate["fields"]!["bio"] = Text("Bio");
        }
        AddVis(authorCreate, broad: true);
        movable.Add(authorCreate);
        for (var n = random.Next(1, 3); n > 0; n--)
        {
            var fields = new JsonObject();
            if (Chance(random, 0.85))
            {
                fields["bio"] = Text("Bio set");
            }
            if (Chance(random, 0.35))
            {
                fields["name"] = "Author set " + tag + " " + random.Next(100, 999);
            }
            if (fields.Count == 0)
            {
                fields["bio"] = Text("Bio set");
            }
            var step = new JsonObject { ["set"] = new JsonObject { ["$key"] = "author" }, ["locale"] = Locale(), ["fields"] = fields };
            AddVis(step, broad: true);
            movable.Add(step);
        }
        // Article: localized slug, heading, summary and hero; invariant publishedOn and author.
        var articleCreate = new JsonObject
        {
            ["create"] = "article", ["key"] = "article", ["site"] = "docs",
            ["parent"] = new JsonObject { ["$key"] = "front" }, ["locale"] = Locale(),
            ["fields"] = new JsonObject
            {
                ["slug"] = "article-" + tag, ["heading"] = Text("Heading"), ["publishedOn"] = "2026-01-02",
                ["author"] = new JsonObject { ["$key"] = "author" }, ["hero"] = AssetValue(),
            },
        };
        if (Chance(random, 0.7))
        {
            articleCreate["fields"]!["summary"] = Text("Summary");
        }
        AddVis(articleCreate);
        movable.Add(articleCreate);
        for (var n = random.Next(1, 3); n > 0; n--)
        {
            var fields = new JsonObject { ["slug"] = "article-" + tag + "-" + random.Next(100, 999), ["heading"] = Text("Heading set") };
            if (Chance(random, 0.6))
            {
                fields["summary"] = Text("Summary set");
            }
            if (Chance(random, 0.7))
            {
                fields["hero"] = AssetValue();
            }
            var step = new JsonObject
            {
                ["set"] = new JsonObject { ["$key"] = "article" }, ["locale"] = Locale(), ["fields"] = fields,
            };
            AddVis(step);
            movable.Add(step);
        }
        // Image: explicit id so the article's $asset value names the same entry; caption is written under its earlier key.
        var imageCreate = new JsonObject
        {
            ["create"] = "image", ["id"] = assetId, ["locale"] = Locale(),
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["$blob"] = "@files/dot.png" } },
        };
        foreach (var (name, value) in ImageFields())
        {
            imageCreate["fields"]![name] = value?.DeepClone();
        }
        AddVis(imageCreate);
        movable.Add(imageCreate);
        for (var n = random.Next(1, 3); n > 0; n--)
        {
            var fields = ImageFields();
            if (fields.Count == 0)
            {
                fields["alt"] = Text("Alt set");
            }
            var step = new JsonObject { ["set"] = assetId, ["locale"] = Locale(), ["fields"] = fields };
            AddVis(step);
            movable.Add(step);
        }
        string Owner(JsonObject step)
        {
            if (step["create"] is not null)
            {
                return (string?)step["key"] ?? (string?)step["id"] ?? "";
            }
            return step["set"] switch
            {
                JsonObject o => (string?)o["$key"] ?? "",
                JsonValue v => (string?)v ?? "",
                _ => "",
            };
        }
        // Random order, but a create step stands before its entry's set steps, so an unchanged export has no step to move.
        var remaining = new List<JsonObject>(movable);
        var placedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (remaining.Count > 0)
        {
            var creates = remaining.Where(s => s["create"] is not null).ToList();
            var readySets = remaining.Where(s => s["set"] is not null && placedOwners.Contains(Owner(s))).ToList();
            JsonObject next;
            if (readySets.Count == 0 || (creates.Count > 0 && Chance(random, 0.5)))
            {
                next = creates[random.Next(creates.Count)];
                placedOwners.Add(Owner(next));
            }
            else
            {
                next = readySets[random.Next(readySets.Count)];
            }
            remaining.Remove(next);
            steps.Add(next);
        }
        return new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = ns,
            ["changeset"] = new JsonObject { ["title"] = "Shapes " + tag },
            ["steps"] = new JsonArray([.. steps.Select(s => (JsonNode)s)]),
            ["publish"] = true,
        };
    }

    /// <summary>Whether the plan's author wrote one entry's field, visibility or an image's field more than once.</summary>
    private static bool AuthorWroteOneValueTwice(JsonObject plan, string ns, string assetId)
    {
        var counts = new Dictionary<(string Target, string Value, string? Locale), int>();
        void Count(string target, string value, string? locale)
        {
            var key = (target.ToLowerInvariant(), value, locale);
            counts.TryGetValue(key, out var n);
            counts[key] = n + 1;
        }
        string Target(string owner)
        {
            if (owner == "image")
            {
                return assetId;
            }
            return Id(ns, owner);
        }
        string? TargetOf(JsonNode? target) => target switch
        {
            JsonObject o when (string?)o["$key"] is { } key => Target(key),
            JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String && v.GetValue<string>() == assetId => assetId,
            _ => null,
        };
        const string en = "en";
        var localized = new Dictionary<string, HashSet<string>>
        {
            ["author"] = ["bio"],
            ["article"] = ["slug", "heading", "summary", "hero"],
            ["image"] = ["alt", "caption"],
        };
        var canonical = new Dictionary<string, Dictionary<string, string>>
        {
            ["author"] = new() { ["name"] = "name", ["bio"] = "bio" },
            ["article"] = new() { ["slug"] = "slug", ["heading"] = "heading", ["summary"] = "summary", ["publishedOn"] = "publishedOn", ["author"] = "author", ["hero"] = "hero" },
            ["image"] = new() { ["blob"] = "blob", ["alt"] = "alt", ["caption"] = "caption", ["oldCaption"] = "caption" },
        };
        foreach (var step in plan["steps"]!.AsArray().OfType<JsonObject>())
        {
            string owner;
            string target;
            if (step["create"] is JsonValue create && create.TryGetValue<string>(out var typeName))
            {
                owner = typeName == "image" ? "image" : (string?)step["key"] is { } createKey ? createKey : typeName;
                target = typeName == "image" && (string?)step["id"] is { } explicitId ? explicitId : Target(owner);
            }
            else if (step["set"] is not null)
            {
                if (TargetOf(step["set"]) is not { } setTarget)
                {
                    continue;
                }
                target = setTarget;
                owner = target == assetId ? "image" : target == Target("author") ? "author" : target == Target("article") ? "article" : "image";
            }
            else
            {
                continue;
            }
            var locale = (string?)step["locale"] ?? en;
            if (step["visibility"] is not null)
            {
                Count(target, "visibility", null);
            }
            if (step["fields"] is not JsonObject fields || !localized.TryGetValue(owner, out var localizedFields) || !canonical.TryGetValue(owner, out var keys))
            {
                continue;
            }
            foreach (var (name, value) in fields)
            {
                var field = keys.GetValueOrDefault(name, name);
                var fieldLocale = localizedFields.Contains(field) ? locale : null;
                Count(target, field, fieldLocale);
                if (owner == "article" && name == "hero" && value is JsonObject asset && asset.ContainsKey("$asset"))
                {
                    foreach (var (extra, _) in asset)
                    {
                        if (extra is "$asset" or "type")
                        {
                            continue;
                        }
                        var imageField = extra == "oldCaption" ? "caption" : extra;
                        Count(assetId, imageField, imageField is "alt" or "caption" ? locale : null);
                    }
                }
            }
        }
        return counts.Values.Any(n => n > 1);
    }

    private static async Task RoundAsync(int seed, AroniaTestHost source, AroniaTestHost target, CliSession from, CliSession to)
    {
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(seed);
        var ns = Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), "round:" + seed.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToString();
        var tag = Tag(seed);
        var dot = Convert.FromBase64String(Png);
        var dotSha = Sha(dot);
        var assetId = Id(ns, "asset:" + dotSha);
        var ids = new[] { Id(ns, "front"), Id(ns, "author"), Id(ns, "article"), assetId };
        var folder = Directory.CreateDirectory(Path.Combine(from.Home, "rounds", seed.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "dot.png"), dot, ct);
        var planPath = Path.Combine(folder, "plan.yaml");
        var plan = Plan(seed, ns, tag, assetId);
        await File.WriteAllTextAsync(planPath, YamlWriter.Write(plan), ct);
        async Task<CliRun> ExportAsync() => (await from.RunAsync(["export", .. ids, "--into", planPath])).Ok();
        async Task<CliRun> ApplyAsync(CliSession cli)
        {
            var first = await cli.RunAsync("apply", planPath);
            if (first.Exit != 0 && first.Problem["details"]?["confirmToken"] is JsonValue token
                && token.TryGetValue<string>(out var confirm))
            {
                return await cli.RunAsync("apply", planPath, "--confirm", confirm);
            }
            return first;
        }

        var applied = await ApplyAsync(from);
        Assert.True(applied.Exit == 0, $"round {seed}: applying the plan failed:\n{applied.Out}\n{applied.Error}\n{await File.ReadAllTextAsync(planPath, ct)}");
        var initial = await SnapshotAsync(folder, ct);
        var unchanged = await from.RunAsync(["export", .. ids, "--into", planPath]);
        Assert.True(unchanged.Exit == 0, $"round {seed}: unchanged export failed:\n{unchanged.Out}\n{unchanged.Error}");
        AssertSame(initial, await SnapshotAsync(folder, ct), $"round {seed}: an unchanged site changed the plan or its files\n{await File.ReadAllTextAsync(planPath, ct)}");

        // A few random edits on the site.
        var edits = random.Next(1, 4);
        for (var i = 0; i < edits; i++)
        {
            var choice = random.Next(5);
            if (choice == 0)
            {
                await UpdateAsync(source, Id(ns, "author"), new JsonObject { ["name"] = "Author edit " + tag + " " + random.Next(100, 999) }, null, ct);
            }
            else if (choice == 1)
            {
                var locale = PickExisting(await LocalesAsync(source, Id(ns, "author"), ct), random);
                await UpdateAsync(source, Id(ns, "author"), new JsonObject { ["bio"] = "Bio edit " + tag + " " + random.Next(100, 999) }, locale, ct);
            }
            else if (choice == 2)
            {
                var locale = PickExisting(await LocalesAsync(source, Id(ns, "article"), ct), random);
                var set = Chance(random, 0.5)
                    ? new JsonObject { ["heading"] = "Heading edit " + tag + " " + random.Next(100, 999) }
                    : new JsonObject { ["summary"] = "Summary edit " + tag + " " + random.Next(100, 999) };
                if (Chance(random, 0.25))
                {
                    set = new JsonObject { ["hero"] = null };
                }
                await UpdateAsync(source, Id(ns, "article"), set, locale, ct);
            }
            else if (choice == 3)
            {
                var locale = PickExisting(await LocalesAsync(source, assetId, ct), random);
                var set = Chance(random, 0.5)
                    ? new JsonObject { ["alt"] = "Alt edit " + tag + " " + random.Next(100, 999) }
                    : new JsonObject { ["caption"] = "Cap edit " + tag + " " + random.Next(100, 999) };
                await UpdateAsync(source, assetId, set, locale, ct);
            }
            else
            {
                var visibilityTarget = Pick(random, Id(ns, "author"), Id(ns, "article"), assetId);
                var visibilityValue = visibilityTarget == Id(ns, "author")
                    ? "public"
                    : Pick(random, "public", "members", "staff", "signedIn");
                await PostAsync(source, $"entries/{visibilityTarget}/visibility",
                    new JsonObject { ["visibility"] = new JsonArray(visibilityValue) }, ct);
            }
        }

        var expected = await ContentsAsync(source, ids, ct);
        var edited = await ExportAsync();
        var warnings = edited.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!).ToList() ?? [];
        var afterEdit = await SnapshotAsync(folder, ct);
        var again = await from.RunAsync(["export", .. ids, "--into", planPath]);
        Assert.True(again.Exit == 0, $"round {seed}: second export failed:\n{again.Out}\n{again.Error}");
        AssertSame(afterEdit, await SnapshotAsync(folder, ct), $"round {seed}: exporting an unchanged plan changed it\n{await File.ReadAllTextAsync(planPath, ct)}");

        var toApply = await ApplyAsync(to);
        Assert.True(toApply.Exit == 0, $"round {seed}: applying the export to an empty host failed:\n{toApply.Out}\n{toApply.Error}\n{await File.ReadAllTextAsync(planPath, ct)}");
        var actual = await ContentsAsync(target, ids, ct);
        if (!SameContents(expected, actual))
        {
            var withWarning = warnings.Count > 0;
            Assert.True(withWarning,
                $"round {seed}: empty host differs with no warning\nplan:\n{await File.ReadAllTextAsync(planPath, ct)}\nsource:\n{Show(expected)}\ntarget:\n{Show(actual)}");
        }

        var duplicate = AuthorWroteOneValueTwice(plan, ns, assetId);
        var sourceBeforeApply = await ContentsAsync(source, ids, ct);
        var reapply = await ApplyAsync(from);
        Assert.True(reapply.Exit == 0, $"round {seed}: applying the export back to the source failed:\n{reapply.Out}\n{reapply.Error}");
        Assert.True(SameContents(sourceBeforeApply, await ContentsAsync(source, ids, ct)),
            $"round {seed}: applying the export back to the source changed its content\n{await File.ReadAllTextAsync(planPath, ct)}");
        if (!duplicate)
        {
            var text = await File.ReadAllTextAsync(planPath, ct);
            Assert.True((string?)reapply.Data?["changeset"] is null,
                $"round {seed}: applying the export to the source made a changeset\n{text}\n{reapply.Out}");
            Assert.All(reapply.Data!["steps"]!.AsArray(),
                step => Assert.True((string?)step!["outcome"] == "unchanged",
                    $"round {seed}: applying the export to the source updated a step: {step!.ToJsonString()}\nplan:\n{text}\n{reapply.Out}"));
        }
    }

    private static string PickExisting(string[] locales, Random random) => locales[random.Next(locales.Length)];

    private static async Task<string[]> LocalesAsync(AroniaTestHost host, string id, CancellationToken ct)
    {
        var full = await GetAsync(host, id, null, ct);
        var locales = full["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null).Select(l => l!).ToList() ?? [];
        return locales.Count > 0 ? [.. locales] : [(string?)full["locale"] ?? "en"];
    }

    private static async Task<Dictionary<string, string>> ContentsAsync(AroniaTestHost host, string[] ids, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var full = await GetAsync(host, id, null, ct);
            var locales = full["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null).Select(l => l!).Order(StringComparer.Ordinal).ToList() ?? [];
            var parts = new List<string> { "visibility=" + full["sys"]?["visibility"]?.ToJsonString() };
            foreach (var locale in locales.Count > 0 ? locales : [(string?)full["locale"] ?? "en"])
            {
                var read = await GetAsync(host, id, locale, ct);
                parts.Add(locale + "=" + (Normalize(read["fields"])?.ToJsonString() ?? "null"));
            }
            result[id] = string.Join('\n', parts);
        }
        return result;
    }

    /// <summary>A reference stub compares by the entry it names, not by the host's derived title, url and asset view.</summary>
    private static JsonNode? Normalize(JsonNode? node) => node switch
    {
        JsonObject obj when obj["id"] is JsonValue && obj.ContainsKey("sys") && !obj.ContainsKey("fields")
            => new JsonObject { ["id"] = obj["id"]!.DeepClone(), ["type"] = obj["type"]?.DeepClone() },
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Normalize(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Normalize)]),
        _ => node?.DeepClone(),
    };

    private static bool SameContents(Dictionary<string, string> expected, Dictionary<string, string> actual) =>
        expected.Count == actual.Count && expected.All(p => actual.TryGetValue(p.Key, out var value) && value == p.Value);

    private static string Show(Dictionary<string, string> contents) =>
        string.Join("\n---\n", contents.Select(p => p.Key + "\n" + p.Value));

    private static async Task<JsonObject> GetAsync(AroniaTestHost host, string id, string? locale, CancellationToken ct)
    {
        var path = $"entries/{Uri.EscapeDataString(id)}" + (locale is null ? "" : $"?locale={Uri.EscapeDataString(locale)}");
        return JsonNode.Parse(await host.Authoring.GetStringAsync(path, ct))!.AsObject();
    }

    private static async Task UpdateAsync(AroniaTestHost host, string entry, JsonObject set, string? locale, CancellationToken ct)
    {
        var input = new JsonObject { ["target"] = "shared", ["set"] = set };
        if (locale is not null)
        {
            input["locale"] = locale;
        }
        using var response = await host.Authoring.PatchAsync($"entries/{Uri.EscapeDataString(entry)}",
            new StringContent(input.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task PostAsync(AroniaTestHost host, string path, JsonObject body, CancellationToken ct)
    {
        HttpContent Content() => new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var dry = await host.Authoring.PostAsync(path + "?dryRun=true", Content(), ct);
        Assert.True(dry.IsSuccessStatusCode, await dry.Content.ReadAsStringAsync(ct));
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Content() };
        if (dry.Headers.TryGetValues("Aronia-Confirm-Token", out var token))
        {
            request.Headers.Add("Aronia-Confirm-Token", token.First());
        }
        using var response = await host.Authoring.SendAsync(request, ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task<Dictionary<string, byte[]>> SnapshotAsync(string folder, CancellationToken ct)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            result[Path.GetRelativePath(folder, file).Replace('\\', '/')] = await File.ReadAllBytesAsync(file, ct);
        }
        return result;
    }

    private static void AssertSame(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after, string message)
    {
        Assert.True(before.Keys.Order(StringComparer.Ordinal).SequenceEqual(after.Keys.Order(StringComparer.Ordinal)),
            $"{message}: files changed: before [{string.Join(", ", before.Keys)}], after [{string.Join(", ", after.Keys)}]");
        foreach (var (name, bytes) in before)
        {
            var detail = name == "plan.yaml"
                ? $"\nBEFORE:\n{Encoding.UTF8.GetString(bytes)}\nAFTER:\n{Encoding.UTF8.GetString(after[name])}"
                : "";
            Assert.True(bytes.AsSpan().SequenceEqual(after[name]), $"{message}: {name} changed{detail}");
        }
    }
}
