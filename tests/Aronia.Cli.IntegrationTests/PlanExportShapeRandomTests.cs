using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Cli.Plans;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// A seeded random check of the three export promises over plan shapes: two or three articles in random locale sets,
/// some naming an image by id, by `{ $key: "asset:<hash>" }` or by an `$asset` value, an image made by a create step or
/// only by <c>$asset</c> values, <c>set</c> steps anywhere (before their create steps too), <c>blob</c> values with a
/// name and focal point, visibility, a plain and a localized field with an earlier key, entries and images without the
/// default locale, the author created in en or nb, some plans with an alt text held only by one article, random edits
/// (including clearing a bio, alt or caption, adding an empty locale to the author or image, clearing or deleting an
/// article, and changing an image's blob), and exports naming all, some or one of the entries. An unchanged site
/// leaves the plan byte for byte, the plan of the first export gives an empty host the same content or warns about
/// exactly what it leaves out, and applying the export to the source changes nothing except where the plan's steps
/// write one value twice with different values.
/// <c>ARONIA_PROPERTY_SEED</c> sets the seed (default 860) and <c>ARONIA_PROPERTY_ITERATIONS</c> the rounds (default 4).
/// </summary>
public sealed class PlanExportShapeRandomTests
{
    private const string Namespace = "8a6c1e4b-2d7f-4c93-a851-6b3e9f2d4c71";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Id(string ns, string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse(ns), key).ToString();

    private static int Seed => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var seed) ? seed : 860;

    private static int Iterations => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var count) ? Math.Max(1, count) : 4;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        await using var source = await StartHostAsync();
        await using var target = await StartHostAsync();
        using var from = new CliSession(source);
        using var to = new CliSession(target);
        await from.LoginAsync();
        await to.LoginAsync();
        for (var round = 0; round < count; round++)
        {
            var roundSeed = unchecked(seed + round);
            try
            {
                if (round > 0)
                {
                    await ResetAsync(from);
                    await ResetAsync(to);
                }
                await RoundAsync(roundSeed, source, target, from, to);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new InvalidOperationException(
                    $"PlanExportShapeRandomTests failed (ARONIA_PROPERTY_SEED={seed} ARONIA_PROPERTY_ITERATIONS={round + 1} replays this round)\n{e.Message}", e);
            }
        }
    }

    private static async Task ResetAsync(CliSession cli)
    {
        var first = await cli.RunAsync("reset", "--no-seed");
        if (first.Exit == 0)
        {
            return;
        }
        Assert.True(first.Problem["details"]?["confirmToken"] is JsonValue token && token.TryGetValue<string>(out _), $"reset failed:\n{first.Out}\n{first.Error}");
        (await cli.RunAsync("reset", "--no-seed", "--confirm", (string)first.Problem["details"]!["confirmToken"]!)).Ok();
    }

    private static T Pick<T>(Random random, params T[] options) => options[random.Next(options.Length)];

    private static bool Chance(Random random, double p) => random.NextDouble() < p;

    private static string Tag(int seed)
    {
        var raw = unchecked((uint)seed).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        return string.Concat(raw.Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))));
    }

    private static (JsonObject Plan, string? ExclusiveAltKey) Plan(int seed, string ns, string tag, string assetId, string dotSha)
    {
        var random = new Random(seed);
        var twoLocales = Chance(random, 0.5);
        var only = Pick(random, "en", "nb");
        string[] locales = twoLocales ? ["en", "nb"] : [only];
        string Locale() => locales[random.Next(locales.Length)];
        string Text(string what) => what + " " + tag + " " + random.Next(100, 999);
        JsonArray? Vis(bool broad = false)
        {
            if (!Chance(random, 0.4))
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
        JsonObject AssetValue(bool allowAlt = true, bool forceAlt = false)
        {
            var value = new JsonObject { ["$asset"] = "@files/dot.png" };
            if (forceAlt || (allowAlt && Chance(random, 0.6)))
            {
                value["alt"] = Text("Alt");
            }
            if (Chance(random, 0.45))
            {
                value[Pick(random, "caption", "oldCaption")] = Text("Cap");
            }
            return value;
        }
        JsonObject ImageFields(bool allowBlob, bool allowAlt = true)
        {
            var fields = new JsonObject();
            if (allowBlob && Chance(random, 0.45))
            {
                fields["blob"] = BlobValue(dotSha, random, Tag(seed));
            }
            if (allowAlt && Chance(random, 0.8))
            {
                fields["alt"] = Text("Alt");
            }
            if (Chance(random, 0.7))
            {
                fields[Pick(random, "caption", "oldCaption")] = Text("Cap");
            }
            if (fields.Count == 0)
            {
                if (allowAlt)
                {
                    fields["alt"] = Text("Alt set");
                }
                else
                {
                    fields["caption"] = Text("Cap set");
                }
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
            ["create"] = "author", ["key"] = "author", ["locale"] = Pick(random, "en", "nb"),
            ["fields"] = new JsonObject { ["name"] = "Author " + tag },
        };
        if (Chance(random, 0.8))
        {
            authorCreate["fields"]!["bio"] = Text("Bio");
        }
        AddVis(authorCreate, broad: true);
        movable.Add(authorCreate);
        if ((string?)authorCreate["locale"] == "nb")
        {
            movable.Add(new JsonObject
            {
                ["set"] = new JsonObject { ["$key"] = "author" }, ["locale"] = "en",
                ["fields"] = new JsonObject { ["bio"] = Text("Bio en") },
            });
        }
        for (var n = random.Next(1, 3); n > 0; n--)
        {
            var fields = new JsonObject();
            if (Chance(random, 0.85))
            {
                fields["bio"] = Text("Bio set");
            }
            if (Chance(random, 0.45))
            {
                fields["name"] = Text("Author set");
            }
            if (fields.Count == 0)
            {
                fields["name"] = Text("Author set");
            }
            var step = new JsonObject { ["set"] = new JsonObject { ["$key"] = "author" }, ["locale"] = Locale(), ["fields"] = fields };
            AddVis(step, broad: true);
            movable.Add(step);
        }
        // Two or three articles; some name the image by id, `{ $key: "asset:<hash>" }` or `$asset`, at least one names
        // it with $asset. Some plans have an alt text one article holds alone.
        var articles = random.Next(2, 4);
        var exclusiveAltIndex = Chance(random, 0.5) ? random.Next(articles) : -1;
        var exclusiveAltKey = exclusiveAltIndex >= 0 ? "article" + (exclusiveAltIndex + 1) : null;
        var articleKeys = new List<string>();
        var articleCreates = new List<JsonObject>();
        for (var i = 0; i < articles; i++)
        {
            var key = "article" + (i + 1);
            articleKeys.Add(key);
            var allowsAlt = exclusiveAltIndex < 0 || i == exclusiveAltIndex;
            JsonNode Hero(bool mayId, bool forceAlt = false)
            {
                if (!forceAlt)
                {
                    var choice = random.Next(mayId ? 3 : 2);
                    if (choice == 0)
                    {
                        return new JsonObject { ["$key"] = "asset:" + dotSha };
                    }
                    if (!mayId || choice == 1)
                    {
                        return AssetValue(allowsAlt);
                    }
                    return JsonValue.Create(assetId)!;
                }
                return AssetValue(allowsAlt, forceAlt: true);
            }
            var create = new JsonObject
            {
                ["create"] = "article", ["key"] = key, ["site"] = "docs",
                ["parent"] = new JsonObject { ["$key"] = "front" }, ["locale"] = Locale(),
                ["fields"] = new JsonObject
                {
                    ["slug"] = key + "-" + tag, ["heading"] = Text("Heading"), ["publishedOn"] = "2026-01-0" + (i + 2),
                    ["author"] = new JsonObject { ["$key"] = "author" },
                    ["hero"] = Hero(i > 0 || Chance(random, 0.5), forceAlt: i == exclusiveAltIndex),
                },
            };
            if (Chance(random, 0.7))
            {
                create["fields"]!["summary"] = Text("Summary");
            }
            AddVis(create);
            articleCreates.Add(create);
            movable.Add(create);
            for (var n = random.Next(1, 3); n > 0; n--)
            {
                var fields = new JsonObject { ["slug"] = key + "-" + tag + "-" + random.Next(100, 999), ["heading"] = Text("Heading set") };
                if (Chance(random, 0.6))
                {
                    fields["summary"] = Text("Summary set");
                }
                if (Chance(random, 0.75))
                {
                    fields["hero"] = Hero(true);
                }
                var step = new JsonObject
                {
                    ["set"] = new JsonObject { ["$key"] = key }, ["locale"] = Locale(), ["fields"] = fields,
                };
                AddVis(step);
                movable.Add(step);
            }
        }
        // The image: a create step of its own half the time, otherwise only the articles' $asset values make it.
        var hasImageCreate = Chance(random, 0.5);
        if (!hasImageCreate)
        {
            // Make sure at least one movable article create names the image with $asset, so the initial plan has a maker.
            if (!movable.Any(step => step["create"] is JsonValue create && create.TryGetValue<string>(out var typeName)
                    && typeName == "article" && step["fields"] is JsonObject fields && fields["hero"] is JsonObject hero && hero.ContainsKey("$asset")))
            {
                var create = articleCreates[0];
                create["fields"]!["hero"] = AssetValue(allowAlt: exclusiveAltIndex <= 0);
            }
        }
        if (hasImageCreate)
        {
            var imageCreate = new JsonObject
            {
                ["create"] = "image", ["id"] = assetId, ["locale"] = twoLocales ? "en" : only,
                ["fields"] = ImageFields(true, allowAlt: exclusiveAltIndex < 0),
            };
            if (!imageCreate["fields"]!.AsObject().ContainsKey("blob"))
            {
                imageCreate["fields"]!["blob"] = BlobValue(dotSha, random, Tag(seed));
            }
            AddVis(imageCreate);
            movable.Add(imageCreate);
        }
        var imageTarget = assetId;
        for (var n = random.Next(1, 4); n > 0; n--)
        {
            var fields = ImageFields(Chance(random, 0.4), allowAlt: exclusiveAltIndex < 0);
            var step = new JsonObject { ["set"] = imageTarget, ["locale"] = Locale(), ["fields"] = fields };
            AddVis(step);
            movable.Add(step);
        }
        // Fully random order: set steps anywhere, before their entry's create step too.
        var remaining = new List<JsonObject>(movable);
        var ordered = new List<JsonObject>();
        while (remaining.Count > 0)
        {
            var index = random.Next(remaining.Count);
            ordered.Add(remaining[index]);
            remaining.RemoveAt(index);
        }
        if (!hasImageCreate)
        {
            // The initial plan must apply to an empty host: a step that uses the image as an id or set target cannot
            // stand before the first maker until export --into moves the set steps there. Keep the initial plan
            // applicable by putting such steps right after the first maker, in their order.
            var imageId = assetId;
            bool IsImageSet(JsonObject step) => step["set"] is JsonValue value && value.TryGetValue<string>(out var id)
                && id.Equals(imageId, StringComparison.OrdinalIgnoreCase);
            bool MakesImage(JsonObject step) => step["fields"] is JsonObject fields && HasAssetNode(fields);
            bool UsesImage(JsonObject step) => IsImageSet(step) || (step["fields"] is { } fields && UsesAssetId(fields, imageId, dotSha));
            var firstMaker = ordered.FindIndex(MakesImage);
            if (firstMaker >= 0)
            {
                var early = new List<JsonObject>();
                for (var i = 0; i < firstMaker; i++)
                {
                    if (!MakesImage(ordered[i]) && UsesImage(ordered[i]))
                    {
                        early.Add(ordered[i]);
                    }
                }
                foreach (var step in early)
                {
                    ordered.Remove(step);
                }
                if (early.Count > 0)
                {
                    var at = ordered.FindIndex(MakesImage);
                    ordered.InsertRange(at + 1, early);
                }
            }
        }
        steps.AddRange(ordered);
        return (new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = ns,
            ["changeset"] = new JsonObject { ["title"] = "Shapes " + tag },
            ["steps"] = new JsonArray([.. steps.Select(s => (JsonNode)s)]),
            ["publish"] = true,
        }, exclusiveAltKey);
    }

    private static bool HasAssetNode(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonObject obj)
            {
                if (obj.ContainsKey("$asset"))
                {
                    return true;
                }
                foreach (var (_, child) in obj)
                {
                    pending.Push(child);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var child in array)
                {
                    pending.Push(child);
                }
            }
        }
        return false;
    }

    private static bool UsesAssetId(JsonNode? node, string assetId, string dotSha)
    {
        var pending = new Stack<JsonNode?>([node]);
        while (pending.TryPop(out var current))
        {
            if (current is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String
                && string.Equals(value.GetValue<string>(), assetId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (current is JsonObject keyed && keyed["$key"] is JsonValue keyValue && keyValue.GetValueKind() == System.Text.Json.JsonValueKind.String
                && string.Equals(keyValue.GetValue<string>(), "asset:" + dotSha, StringComparison.Ordinal))
            {
                return true;
            }
            if (current is JsonObject obj)
            {
                foreach (var (_, child) in obj)
                {
                    pending.Push(child);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var child in array)
                {
                    pending.Push(child);
                }
            }
        }
        return false;
    }

    private static JsonObject BlobValue(string dotSha, Random random, string tag)
    {
        var blob = new JsonObject();
        if (Chance(random, 0.5))
        {
            blob["$blob"] = "@files/dot.png";
        }
        else
        {
            blob["sha256"] = dotSha;
        }
        if (Chance(random, 0.6))
        {
            blob["name"] = Pick(random, "dot.png", "hero-" + tag + ".png");
        }
        if (Chance(random, 0.5))
        {
            blob["focalPoint"] = new JsonObject { ["x"] = Pick(random, 0.2, 0.5, 0.75), ["y"] = Pick(random, 0.3, 0.25, 0.8) };
        }
        return blob;
    }

    private sealed record Identity(string Target, string Field, string? Locale);

    private sealed record EntryContent(string Visibility, Dictionary<string, string> Locales);

    /// <summary>
    /// The identities each step of an exported plan writes, and those written twice with different values. A value is an
    /// entry's visibility or one of its fields in a locale, or an image's blob, also written by $asset values.
    /// </summary>
    private static (HashSet<Identity> Duplicates, List<HashSet<Identity>> StepWrites) WrittenValues(JsonObject plan, string ns, string assetId)
    {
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
        string Target(string owner) => owner == "image" ? assetId : Id(ns, owner);
        string? TargetOf(JsonNode? target) => target switch
        {
            JsonObject o when (string?)o["$key"] is { } key => Target(key),
            JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String && v.GetValue<string>() == assetId => assetId,
            _ => null,
        };
        var writes = new Dictionary<Identity, List<(int Step, string Value)>>();
        var stepWrites = new List<HashSet<Identity>>();
        void Write(int index, Identity identity, JsonNode? value)
        {
            if (!writes.TryGetValue(identity, out var list))
            {
                writes[identity] = list = [];
            }
            list.Add((index, value?.ToJsonString() ?? "null"));
            stepWrites[index].Add(identity);
        }
        var steps = plan["steps"]!.AsArray().OfType<JsonObject>().ToList();
        for (var i = 0; i < steps.Count; i++)
        {
            stepWrites.Add([]);
        }
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            string owner;
            string target;
            if (step["create"] is JsonValue create && create.TryGetValue<string>(out var typeName))
            {
                if (typeName == "image")
                {
                    owner = "image";
                    target = (string?)step["id"] is { } explicitId ? explicitId : assetId;
                }
                else
                {
                    owner = typeName;
                    target = Target((string?)step["key"] is { } createKey ? createKey : typeName);
                }
            }
            else if (step["set"] is not null)
            {
                if (TargetOf(step["set"]) is not { } setTarget)
                {
                    continue;
                }
                target = setTarget;
                owner = target == assetId ? "image"
                    : target == Target("author") ? "author"
                    : target == Target("front") ? "landingPage"
                    : target == Target("article1") || target == Target("article2") || target == Target("article3") ? "article"
                    : "image";
            }
            else
            {
                continue;
            }
            var locale = (string?)step["locale"] ?? en;
            if (step["visibility"] is not null)
            {
                Write(i, new Identity(target, "visibility", null), step["visibility"]);
            }
            if (step["fields"] is not JsonObject fields || !canonical.TryGetValue(owner, out var keys))
            {
                continue;
            }
            var localizedFields = localized.GetValueOrDefault(owner) ?? [];
            foreach (var (name, value) in fields)
            {
                var field = keys.GetValueOrDefault(name, name);
                var fieldLocale = localizedFields.Contains(field) ? locale : null;
                Write(i, new Identity(target, field, fieldLocale), value);
                if (owner.StartsWith("article", StringComparison.Ordinal) && name == "hero" && value is JsonObject asset && asset.ContainsKey("$asset"))
                {
                    var blob = new JsonObject { ["sha256"] = "dot" };
                    if (asset["$asset"] is JsonValue directive && directive.GetValueKind() == System.Text.Json.JsonValueKind.String
                        && directive.GetValue<string>() is { Length: > 1 } reference && reference[0] == '@')
                    {
                        blob["name"] = Path.GetFileName(reference[1..]);
                    }
                    Write(i, new Identity(assetId, "blob", null), blob);
                    foreach (var (extra, extraValue) in asset)
                    {
                        if (extra is "$asset" or "type")
                        {
                            continue;
                        }
                        var imageField = extra == "oldCaption" ? "caption" : extra;
                        Write(i, new Identity(assetId, imageField, imageField is "alt" or "caption" ? locale : null), extraValue);
                    }
                }
            }
        }
        var duplicates = new HashSet<Identity>();
        foreach (var (identity, list) in writes)
        {
            if (list.Select(p => p.Value).Distinct(StringComparer.Ordinal).Count() > 1)
            {
                duplicates.Add(identity);
            }
        }
        return (duplicates, stepWrites);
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
        var folder = Directory.CreateDirectory(Path.Combine(from.Home, "rounds", seed.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "dot.png"), dot, ct);
        var planPath = Path.Combine(folder, "plan.yaml");
        var (plan, exclusiveAltKey) = Plan(seed, ns, tag, assetId, dotSha);
        var plannedArticleKeys = plan["steps"]!.AsArray().OfType<JsonObject>()
            .Where(s => s["create"] is not null && (string?)s["key"] is string key && key.StartsWith("article", StringComparison.Ordinal))
            .Select(s => (string)s["key"]!).ToList();
        var ids = new List<string> { Id(ns, "front"), Id(ns, "author") };
        ids.AddRange(plannedArticleKeys.Select(k => Id(ns, k)));
        ids.Add(assetId);
        var singleArticle = exclusiveAltKey ?? (plannedArticleKeys.Count > 0 ? plannedArticleKeys[random.Next(plannedArticleKeys.Count)] : null);
        var selection = Pick(random,
            Array.Empty<string>(),
            plannedArticleKeys.Count > 1 ? ids.Where(id => id != Id(ns, plannedArticleKeys[^1])).ToArray() : Array.Empty<string>(),
            plannedArticleKeys.Select(k => Id(ns, k)).ToArray(),
            singleArticle is not null ? [Id(ns, singleArticle)] : Array.Empty<string>());
        var selected = selection.Length == 0 ? ids.ToHashSet(StringComparer.OrdinalIgnoreCase) : selection.ToHashSet(StringComparer.OrdinalIgnoreCase);
        await File.WriteAllTextAsync(planPath, YamlWriter.Write(plan), ct);
        async Task<CliRun> ExportAsync() => (await from.RunAsync(["export", .. selection, "--into", planPath])).Ok();
        async Task<CliRun> ApplyAsync(CliSession cli, string path)
        {
            var first = await cli.RunAsync("apply", path);
            if (first.Exit != 0 && first.Problem["details"]?["confirmToken"] is JsonValue token
                && token.TryGetValue<string>(out var confirm))
            {
                return await cli.RunAsync("apply", path, "--confirm", confirm);
            }
            return first;
        }
        async Task DeleteAsync(CliSession cli, string id)
        {
            var first = await cli.RunAsync("delete", id);
            if (first.Exit != 0 && first.Problem["details"]?["confirmToken"] is JsonValue token
                && token.TryGetValue<string>(out var confirm))
            {
                (await cli.RunAsync("delete", id, "--confirm", confirm)).Ok();
                return;
            }
            first.Ok();
        }
        async Task PublishAsync(CliSession cli, string id)
        {
            var first = await cli.RunAsync("publish", id);
            if (first.Exit != 0 && first.Problem["details"]?["confirmToken"] is JsonValue token
                && token.TryGetValue<string>(out var confirm))
            {
                (await cli.RunAsync("publish", id, "--confirm", confirm)).Ok();
                return;
            }
            first.Ok();
        }

        var applied = await ApplyAsync(from, planPath);
        Assert.True(applied.Exit == 0, $"round {seed}: applying the plan failed:\n{applied.Out}\n{applied.Error}\n{await File.ReadAllTextAsync(planPath, ct)}");
        var initial = await SnapshotAsync(folder, ct);
        var unchanged = await from.RunAsync(["export", .. selection, "--into", planPath]);
        Assert.True(unchanged.Exit == 0, $"round {seed}: unchanged export failed:\n{unchanged.Out}\n{unchanged.Error}");
        AssertSame(initial, await SnapshotAsync(folder, ct), $"round {seed}: an unchanged site changed the plan or its files\n{await File.ReadAllTextAsync(planPath, ct)}");

        // A few random edits on the site, of entries this export covers.
        var authorCreateLocale = (string?)plan["steps"]!.AsArray().OfType<JsonObject>()
            .FirstOrDefault(s => (string?)s["create"] == "author")?["locale"] ?? "en";
        var edits = random.Next(1, 5);
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deleteChosen = selection.Length == 0 && Chance(random, 0.35);
        for (var i = 0; i < edits; i++)
        {
            var choice = random.Next(9);
            if (choice == 0 && selected.Contains(Id(ns, "author")))
            {
                await UpdateAsync(source, Id(ns, "author"), new JsonObject { ["name"] = "Author edit " + tag + " " + random.Next(100, 999) }, null, ct);
                await PublishAsync(from, Id(ns, "author"));
            }
            else if (choice == 1 && selected.Contains(Id(ns, "author")))
            {
                var locales = await LocalesAsync(source, Id(ns, "author"), ct);
                string locale;
                string? bio;
                if (Chance(random, 0.35))
                {
                    bio = null;
                    locale = locales.Contains(authorCreateLocale, StringComparer.Ordinal) ? authorCreateLocale : PickExisting(locales, random);
                }
                else
                {
                    bio = "Bio edit " + tag + " " + random.Next(100, 999);
                    locale = PickExisting(locales, random);
                }
                await UpdateAsync(source, Id(ns, "author"), new JsonObject { ["bio"] = bio }, locale, ct);
                await PublishAsync(from, Id(ns, "author"));
            }
            else if (choice == 2)
            {
                var key = Pick(random, [.. selected.Where(id => id != Id(ns, "author") && id != assetId && id != Id(ns, "front")).Select(id => id == Id(ns, "article1") ? "article1" : id == Id(ns, "article2") ? "article2" : "article3")]);
                var id = Id(ns, key);
                if (deleted.Contains(id))
                {
                    continue;
                }
                var locales = await LocalesAsync(source, id, ct);
                var locale = PickExisting(locales, random);
                var set = Chance(random, 0.5)
                    ? new JsonObject { ["heading"] = "Heading edit " + tag + " " + random.Next(100, 999) }
                    : new JsonObject { ["summary"] = "Summary edit " + tag + " " + random.Next(100, 999) };
                if (Chance(random, selection.Length == 1 ? 0.7 : 0.3))
                {
                    set = new JsonObject { ["hero"] = null };
                }
                await UpdateAsync(source, id, set, locale, ct);
                await PublishAsync(from, id);
            }
            else if (choice == 3 && selected.Contains(assetId))
            {
                var locale = PickExisting(await LocalesAsync(source, assetId, ct), random);
                if (Chance(random, 0.35))
                {
                    var blob = new JsonObject { ["sha256"] = dotSha, ["name"] = Pick(random, "dot.png", "changed-" + tag + ".png") };
                    if (Chance(random, 0.6))
                    {
                        blob["focalPoint"] = new JsonObject { ["x"] = Pick(random, 0.1, 0.4, 0.9), ["y"] = Pick(random, 0.2, 0.7, 0.8) };
                    }
                    await UpdateAsync(source, assetId, new JsonObject { ["blob"] = blob }, null, ct);
                }
                else
                {
                    string? value = Chance(random, 0.35) ? null : "Edit " + tag + " " + random.Next(100, 999);
                    var set = Chance(random, 0.5)
                        ? new JsonObject { ["alt"] = value }
                        : new JsonObject { ["caption"] = value };
                    await UpdateAsync(source, assetId, set, locale, ct);
                }
                await PublishAsync(from, assetId);
            }
            else if (choice == 4)
            {
                var visibilityChoices = selected.Where(id => id != Id(ns, "front") && !deleted.Contains(id)).ToList();
                if (visibilityChoices.Count == 0)
                {
                    continue;
                }
                var visibilityTarget = Pick(random, [.. visibilityChoices]);
                var visibilityValue = visibilityTarget == Id(ns, "author")
                    ? "public"
                    : Pick(random, "public", "members", "staff", "signedIn");
                await PostAsync(source, $"entries/{visibilityTarget}/visibility",
                    new JsonObject { ["visibility"] = new JsonArray(visibilityValue) }, ct);
                await PublishAsync(from, visibilityTarget);
            }
            else if (choice == 5 && selected.Contains(assetId))
            {
                // Replace the file in the shared draft: the export must read it from the Authoring API.
                var two = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");
                var twoPath = Path.Combine(folder, "files", "two.png");
                await File.WriteAllBytesAsync(twoPath, two, ct);
                (await from.RunAsync("upload", twoPath)).Ok();
                await UpdateAsync(source, assetId, new JsonObject { ["blob"] = new JsonObject { ["sha256"] = Sha(two), ["name"] = "two.png" } }, null, ct);
                await PublishAsync(from, assetId);
            }
            else if (choice == 6 && deleteChosen)
            {
                deleteChosen = false;
                var candidates = plannedArticleKeys.Select(k => Id(ns, k)).ToList();
                var victim = candidates[random.Next(candidates.Count)];
                await DeleteAsync(from, victim);
                deleted.Add(victim);
            }
            else if (choice == 7 && selected.Contains(Id(ns, "author")))
            {
                var entryId = Id(ns, "author");
                var missing = new[] { "en", "nb" }.Except(await LocalesAsync(source, entryId, ct), StringComparer.Ordinal).ToList();
                if (missing.Count == 0)
                {
                    continue;
                }
                (await from.RunAsync("locale", "add", entryId, Pick(random, [.. missing]), "--shared")).Ok();
                await PublishAsync(from, entryId);
            }
            else if (choice == 8 && selected.Contains(assetId))
            {
                var missing = new[] { "en", "nb" }.Except(await LocalesAsync(source, assetId, ct), StringComparer.Ordinal).ToList();
                if (missing.Count == 0)
                {
                    continue;
                }
                (await from.RunAsync("locale", "add", assetId, Pick(random, [.. missing]), "--shared")).Ok();
                await PublishAsync(from, assetId);
            }
        }
        if (deleteChosen)
        {
            var candidates = plannedArticleKeys.Select(k => Id(ns, k)).ToList();
            var victim = candidates[random.Next(candidates.Count)];
            await DeleteAsync(from, victim);
            deleted.Add(victim);
        }

        var expected = await ContentsAsync(source, ids, ct);
        var first = await ExportAsync();
        var warnings = first.Envelope["meta"]?["warnings"]?.AsArray().Select(w => (string)w!).ToList() ?? [];
        var afterEdit = await SnapshotAsync(folder, ct);

        // The plan of the first export is what an empty host gets.
        var toApply = await ApplyAsync(to, planPath);
        Assert.True(toApply.Exit == 0, $"round {seed}: applying the first export to an empty host failed (warnings {string.Join(" | ", warnings)}):\n{toApply.Out}\n{toApply.Error}\n{await File.ReadAllTextAsync(planPath, ct)}");
        var actual = await ContentsAsync(target, ids, ct);
        AssertContents(expected, actual, warnings, seed, await File.ReadAllTextAsync(planPath, ct), ns: ns, assetId: assetId);

        var again = await from.RunAsync(["export", .. selection, "--into", planPath]);
        Assert.True(again.Exit == 0, $"round {seed}: second export failed:\n{again.Out}\n{again.Error}");
        AssertSame(afterEdit, await SnapshotAsync(folder, ct), $"round {seed}: exporting an unchanged plan changed it\n{await File.ReadAllTextAsync(planPath, ct)}");

        // Applying it back to where it came from changes nothing, except where the plan's own steps write one value
        // twice with different values: only the steps that write such a value may report a change, and the content stays.
        var exportedPlan = Yaml.Parse(await File.ReadAllTextAsync(planPath, ct), planPath)!.AsObject();
        var (duplicates, stepWrites) = WrittenValues(exportedPlan, ns, assetId);
        var sourceBeforeApply = await ContentsAsync(source, ids, ct);
        var reapply = await ApplyAsync(from, planPath);
        Assert.True(reapply.Exit == 0, $"round {seed}: applying the export back to the source failed:\n{reapply.Out}\n{reapply.Error}");
        AssertContents(sourceBeforeApply, await ContentsAsync(source, ids, ct), [], seed, await File.ReadAllTextAsync(planPath, ct),
            "applying the export back to the source changed its content", ns, assetId);
        var results = reapply.Data!["steps"]!.AsArray();
        for (var i = 0; i < results.Count; i++)
        {
            var outcome = (string?)results[i]!["outcome"];
            var touchesDuplicate = i < stepWrites.Count && stepWrites[i].Overlaps(duplicates);
            if (outcome != "unchanged" && !touchesDuplicate)
            {
                Assert.Fail($"round {seed}: applying the export to the source updated step {i} ({results[i]!.ToJsonString()}), which writes no value twice with different values\nplan:\n{await File.ReadAllTextAsync(planPath, ct)}\n{reapply.Out}");
            }
        }
        if (duplicates.Count == 0 && (string?)reapply.Data?["changeset"] is not null)
        {
            Assert.Fail($"round {seed}: applying the export to the source made a changeset although no value is written twice with different values\n{await File.ReadAllTextAsync(planPath, ct)}\n{reapply.Out}");
        }
        if (duplicates.Count == 0)
        {
            var text = await File.ReadAllTextAsync(planPath, ct);
            Assert.All(results,
                step => Assert.True((string?)step!["outcome"] == "unchanged",
                    $"round {seed}: applying the export to the source updated a step: {step!.ToJsonString()}\nplan:\n{text}\n{reapply.Out}"));
        }
    }

    private static readonly Dictionary<string, HashSet<string>> LocalizedFields = new(StringComparer.Ordinal)
    {
        ["author"] = ["bio"],
        ["article"] = ["slug", "heading", "summary", "body", "hero", "sections", "seo", "social", "feature", "callToAction", "memberNote", "memberPick", "editorNote", "memberFile"],
        ["image"] = ["alt", "caption"],
    };

    private static void AssertContents(Dictionary<string, EntryContent?> expected, Dictionary<string, EntryContent?> actual,
        List<string> warnings, int seed, string plan, string message = "empty host differs from the source", string? ns = null, string? assetId = null)
    {
        var nsValue = ns ?? Namespace;
        var excused = new List<(string Id, string Locale)>();
        foreach (var warning in warnings)
        {
            var match = Regex.Match(warning, @"^The (?:asset|entry) ([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}) has a '([^']+)' translation that the plan doesn't make\.$");
            if (!match.Success)
            {
                Assert.Fail($"round {seed}: unexpected warning: {warning}\nplan:\n{plan}");
            }
            excused.Add((match.Groups[1].Value, match.Groups[2].Value));
        }
        var problems = new List<string>();
        foreach (var id in expected.Keys.Union(actual.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            expected.TryGetValue(id, out var want);
            actual.TryGetValue(id, out var got);
            if (want is null || got is null)
            {
                if (want is null != got is null)
                {
                    problems.Add($"{id}: {(want is null ? "source has no entry" : "target has no entry")}");
                }
                continue;
            }
            if (want.Visibility != got.Visibility)
            {
                problems.Add($"{id}: visibility {want.Visibility} != {got.Visibility}");
            }
            var excusedLocales = excused.Where(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)).Select(e => e.Locale).ToHashSet(StringComparer.Ordinal);
            foreach (var locale in want.Locales.Keys.Union(got.Locales.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                want.Locales.TryGetValue(locale, out var wantFields);
                got.Locales.TryGetValue(locale, out var gotFields);
                if (wantFields is null || gotFields is null)
                {
                    if (wantFields is not null && gotFields is null && excusedLocales.Remove(locale)
                        && IsEmptyTranslation(OwnerOf(id, nsValue, assetId), wantFields))
                    {
                        continue;
                    }
                    problems.Add($"{id} [{locale}]: source {(wantFields is null ? "lacks" : wantFields)} target {(gotFields is null ? "lacks" : gotFields)}");
                    continue;
                }
                if (wantFields != gotFields)
                {
                    problems.Add($"{id} [{locale}]: source {wantFields} target {gotFields}");
                }
            }
            if (excusedLocales.Count > 0)
            {
                problems.Add($"{id}: warning names locale(s) {string.Join(", ", excusedLocales)} that are not missing on the target");
            }
        }
        if (problems.Count > 0)
        {
            Assert.Fail($"round {seed}: {message} with warning(s) [{string.Join(" | ", warnings)}]:\n{string.Join("\n", problems)}\nplan:\n{plan}");
        }
    }

    private static string OwnerOf(string id, string ns, string? assetId) =>
        string.Equals(id, assetId, StringComparison.OrdinalIgnoreCase) ? "image"
        : string.Equals(id, Id(ns, "author"), StringComparison.OrdinalIgnoreCase) ? "author"
        : string.Equals(id, Id(ns, "front"), StringComparison.OrdinalIgnoreCase) ? "landingPage"
        : "article";

    private static bool IsEmptyTranslation(string owner, string fieldsJson)
    {
        if (JsonNode.Parse(fieldsJson) is not JsonObject fields || !LocalizedFields.TryGetValue(owner, out var localized))
        {
            return false;
        }
        static bool Empty(JsonNode? node) => node switch
        {
            null => true,
            JsonValue v => v.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.Null => true,
                System.Text.Json.JsonValueKind.String => v.GetValue<string>().Length == 0,
                System.Text.Json.JsonValueKind.False => true,
                _ => false,
            },
            JsonArray a => a.All(Empty),
            JsonObject o => o.All(p => Empty(p.Value)),
            _ => false,
        };
        return fields.Where(p => localized.Contains(p.Key)).All(p => Empty(p.Value));
    }

    private static string PickExisting(string[] locales, Random random) => locales[random.Next(locales.Length)];

    private static async Task<string[]> LocalesAsync(AroniaTestHost host, string id, CancellationToken ct)
    {
        var full = await GetAsync(host, id, null, ct);
        Assert.NotNull(full);
        var locales = full["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null).Select(l => l!).ToList() ?? [];
        return locales.Count > 0 ? [.. locales] : [(string?)full["locale"] ?? "en"];
    }

    private static async Task<Dictionary<string, EntryContent?>> ContentsAsync(AroniaTestHost host, IEnumerable<string> ids, CancellationToken ct)
    {
        var result = new Dictionary<string, EntryContent?>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var full = await GetAsync(host, id, null, ct);
            if (full is null)
            {
                result[id] = null;
                continue;
            }
            var locales = full["sys"]?["locales"]?.AsArray().Select(l => (string?)l).Where(l => l is not null).Select(l => l!).Order(StringComparer.Ordinal).ToList() ?? [];
            var parts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var locale in locales.Count > 0 ? locales : [(string?)full["locale"] ?? "en"])
            {
                var read = await GetAsync(host, id, locale, ct);
                Assert.NotNull(read);
                parts[locale] = Normalize(read["fields"])?.ToJsonString() ?? "null";
            }
            result[id] = new EntryContent(full["sys"]?["visibility"]?.ToJsonString() ?? "null", parts);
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

    private static async Task<JsonObject?> GetAsync(AroniaTestHost host, string id, string? locale, CancellationToken ct)
    {
        var path = $"entries/{Uri.EscapeDataString(id)}" + (locale is null ? "" : $"?locale={Uri.EscapeDataString(locale)}");
        using var response = await host.Authoring.GetAsync(path, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!.AsObject();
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
