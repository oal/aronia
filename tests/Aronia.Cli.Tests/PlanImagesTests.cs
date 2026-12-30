using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;
using Aronia.Cli.Output;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary>Image writer state built from plan steps, its order, and merging through it, without a host.</summary>
public sealed class PlanImagesTests
{
    private static readonly Guid Namespace = Guid.Parse("0d4d5c25-6d1f-4a5e-9b38-4e7a1c2f9d60");
    private static readonly string Hash = new('a', 64);
    private static readonly string AssetId = DeterministicIds.Create(Namespace, "asset:" + Hash).ToString();

    private static SchemaManifest Schema() => new()
    {
        FormatVersion = 1,
        Hash = "sha256:0",
        Types =
        [
            new ManifestType
            {
                Key = "article",
                Name = "Article",
                Kind = "entry",
                Fields =
                [
                    new ManifestField { Key = "title", Kind = "text" },
                    new ManifestField { Key = "image", Kind = "asset" },
                ],
            },
            new ManifestType
            {
                Key = "image",
                Name = "Image",
                Kind = "asset",
                AssetKind = "image",
                Fields =
                [
                    new ManifestField { Key = "blob", Kind = "blob" },
                    new ManifestField { Key = "alt", Kind = "text", Localized = true },
                ],
            },
        ],
    };

    private static string? Target(JsonNode? target) => target switch
    {
        JsonValue value when value.TryGetValue<string>(out var id) => id,
        JsonObject obj when (string?)obj["id"] is { } id => id,
        _ => null,
    };

    private static string? EntryOf(JsonObject step) =>
        step["create"] is not null ? (string?)step["id"] ?? (string?)step["key"] : Target(step["set"]);

    private static PlanImages Images(Connection? connection = null, string folder = "/plan") => new(connection!, folder, "plan.yaml", Namespace,
        new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase), Target, EntryOf, CancellationToken.None);

    private static JsonObject Asset(string alt) => new()
    {
        ["$asset"] = new JsonObject { ["sha256"] = Hash, ["name"] = "photo.jpg" },
        ["type"] = "image",
        ["alt"] = alt,
    };

    private static PlanValueMapper Mapper(SchemaManifest schema, PlanImages.References? references = null, HashSet<JsonNode>? referencesNodes = null)
    {
        references ??= new PlanImages.References(
            new Dictionary<string, IReadOnlyList<JsonObject>>(), new Dictionary<JsonObject, IReadOnlyList<string>>(),
            new Dictionary<JsonObject, string?>(), new Dictionary<string, IReadOnlyList<string>>());
        return new PlanValueMapper(new PlanValueMapper.Context(
            schema, "/plan", "plan.yaml", new PlanLinks(_ => Guid.Empty, _ => null), references,
            referencesNodes ?? new HashSet<JsonNode>(), key => key, new Dictionary<string, string>(), Connection: null!, new HashSet<string>()));
    }

    [Fact]
    public async Task Writers_are_ordered_by_steps_and_keep_create_fields_and_set_steps_in_step_order()
    {
        var firstSet = new JsonObject
        {
            ["set"] = AssetId,
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["alt"] = "set first" },
        };
        var firstValue = Asset("asset first");
        var secondValue = Asset("asset second");
        var createA = new JsonObject
        {
            ["create"] = "article",
            ["id"] = "article-a",
            ["key"] = "a",
            ["fields"] = new JsonObject { ["image"] = firstValue },
        };
        var createB = new JsonObject
        {
            ["create"] = "article",
            ["id"] = "article-b",
            ["key"] = "b",
            ["fields"] = new JsonObject { ["image"] = secondValue },
        };
        var lastSet = new JsonObject
        {
            ["set"] = AssetId,
            ["fields"] = new JsonObject { ["alt"] = "set last" },
        };

        var writers = await Images().BuildWritersAsync([firstSet, createA, createB, lastSet]);

        var occurrences = writers.Of(AssetId);
        Assert.Equal(["set:nb", "asset", "asset", "set:"], occurrences.Select(o => o.Writer.Name));
        Assert.Equal([firstSet, createA, createB, lastSet], occurrences.Select(o => o.Step));
        Assert.Equal([false, true, true, false], occurrences.Select(o => o.Form is not null));
        Assert.All(occurrences.Where(o => o.Form is not null), o =>
        {
            Assert.Equal([Hash], o.Form!.Shas);
            Assert.Equal([AssetId], o.Form!.Ids);
            Assert.Equal("photo.jpg", o.Form!.Name);
        });
        Assert.Equal(["create:", "create:"], writers.Of("article-a").Concat(writers.Of("article-b")).Select(o => o.Writer.Name));
    }

    [Fact]
    public async Task Writer_state_lists_freeze_while_targets_stay_live_until_steps_change()
    {
        var asset = Asset("initial");
        var create = new JsonObject
        {
            ["create"] = "article",
            ["id"] = "article-a",
            ["fields"] = new JsonObject { ["image"] = asset },
        };

        var images = Images();
        var before = await images.BuildWritersAsync([create]);
        asset["alt"] = "mutated in place";
        create["fields"]!.AsObject()["extra"] = Asset("added");

        Assert.Single(before.Of(AssetId));
        Assert.Equal("mutated in place", (string?)before.Of(AssetId)[0].Writer.Target["alt"]);
        var after = await images.BuildWritersAsync([create]);
        Assert.Equal(2, after.Of(AssetId).Count);
        Assert.Equal(["mutated in place", "added"], after.Of(AssetId).Select(o => (string?)o.Writer.Target["alt"]));
    }

    [Fact]
    public async Task Rewriting_an_asset_use_reports_its_mutation_and_detaches_held_targets()
    {
        var asset = Asset("initial");
        var create = new JsonObject
        {
            ["create"] = "article",
            ["id"] = "article-a",
            ["fields"] = new JsonObject { ["image"] = asset },
        };
        var images = Images();
        var before = await images.BuildWritersAsync([create]);

        Assert.True(await images.RewriteAssetUsesAsync([create], AssetId, "asset-key"));

        Assert.True(create["fields"]!["image"]!.AsObject().ContainsKey("$key"));
        Assert.Same(asset, before.Of(AssetId)[0].Writer.Target);
        Assert.True(before.Of(AssetId)[0].Writer.Target.ContainsKey("$asset"));
        var after = await images.BuildWritersAsync([create]);
        Assert.Empty(after.Of(AssetId));
        Assert.False(await images.RewriteAssetUsesAsync([create], AssetId, "asset-key"));
    }

    [Fact]
    public async Task Merging_through_image_writers_writes_the_last_writer_in_step_order()
    {
        var schema = Schema();
        var firstSet = new JsonObject
        {
            ["set"] = AssetId,
            ["fields"] = new JsonObject { ["alt"] = "set first" },
        };
        var create = new JsonObject
        {
            ["create"] = "article",
            ["id"] = "article-a",
            ["fields"] = new JsonObject { ["image"] = Asset("asset value") },
        };
        var lastSet = new JsonObject
        {
            ["set"] = AssetId,
            ["fields"] = new JsonObject { ["alt"] = "set last" },
        };
        var writers = (await Images().BuildWritersAsync([firstSet, create, lastSet])).Of(AssetId);
        var rules = new PlanRules(schema);
        var type = rules.Type("image")!;
        var alt = PlanRules.Current(type.Fields, "alt")!;
        var types = new PlanWriters(rules, type, "en");
        var mapper = Mapper(schema);

        var changed = types.Merge(writers.Select(o => o.Writer).ToList(),
            [new PlanRules.FieldValue(alt, null, JsonValue.Create("from host"))], mapper, AssetId, (_, _, _) => null);

        Assert.True(changed);
        Assert.Equal("set first", (string?)firstSet["fields"]!["alt"]);
        Assert.Equal("asset value", (string?)create["fields"]!["image"]!["alt"]);
        Assert.Equal("from host", (string?)lastSet["fields"]!["alt"]);
    }

    [Fact]
    public async Task References_snapshot_asset_uses_and_locales_and_the_mapper_keeps_a_per_call_locale()
    {
        var schema = Schema();
        var asset = Asset("nb value");
        var step = new JsonObject
        {
            ["create"] = "article",
            ["id"] = "article-a",
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["image"] = asset },
        };
        var images = Images();
        await images.ScanAsync([step]);
        var references = images.SnapshotReferences();
        await images.ScanAsync([new JsonObject
        {
            ["create"] = "article",
            ["id"] = "article-b",
            ["locale"] = "en",
            ["fields"] = new JsonObject { ["image"] = Asset("later value") },
        }]);
        Assert.Single(references.Values[AssetId]);
        Assert.Equal("nb", references.ValueLocales[asset]);
        var id = JsonValue.Create(AssetId)!;
        var mapper = Mapper(schema, references, new HashSet<JsonNode>(ReferenceEqualityComparer.Instance) { id });
        var field = PlanRules.Current(schema.Types[0].Fields, "image")!;

        var otherLocale = mapper.MapField(id, null, beforePresent: false, field, "/steps/0", locale: "en");
        var sameLocale = mapper.MapField(id, null, beforePresent: false, field, "/steps/0", locale: "nb");
        var noLocale = mapper.MapField(id, null, beforePresent: false, field, "/steps/0");

        Assert.Null(otherLocale!["alt"]);
        Assert.Equal("nb value", (string?)sameLocale!["alt"]);
        Assert.Equal("nb value", (string?)noLocale!["alt"]);
    }

    [Fact]
    public async Task File_hashes_view_updates_when_later_scan_posts_a_new_hash()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-images-").FullName;
        try
        {
            var path = Path.Combine(folder, "photo.txt");
            File.WriteAllText(path, "hello");
            var local = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            var stored = new string('b', 64);
            using var stub = new StubConnection(folder, _ => Json(HttpStatusCode.OK, new JsonObject { ["sha256"] = stored }));
            var images = Images(stub.Connection, folder);
            var references = images.SnapshotReferences();
            Assert.Empty(references.FileShas);
            await images.ScanAsync([new JsonObject
            {
                ["create"] = "article",
                ["id"] = "article-a",
                ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["$blob"] = "@photo.txt" } },
            }]);

            Assert.Equal([local, stored], references.FileShas["@photo.txt"]);
            var schema = Schema();
            var mapper = Mapper(schema, references);
            var blobField = PlanRules.Current(schema.Types.Single(t => t.Key == "image").Fields, "blob")!;
            var plan = new JsonObject { ["$blob"] = "@photo.txt" };
            var storedBlob = new JsonObject { ["sha256"] = stored, ["name"] = "photo.txt" };
            var mapped = mapper.MapField(storedBlob, plan, beforePresent: true, blobField, "/steps/0");
            Assert.True(JsonNode.DeepEquals(plan, mapped));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Merge_reports_whether_fields_changed_and_rebuilds_writer_state_after_a_change()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-images-").FullName;
        try
        {
            var hostAlt = "Plan";
            using var stub = new StubConnection(folder, request => request.RequestUri!.AbsolutePath switch
            {
                var path when path.EndsWith("/meta", StringComparison.Ordinal) => Json(HttpStatusCode.OK, Meta()),
                var path when path.EndsWith("/operations", StringComparison.Ordinal) => Json(HttpStatusCode.OK, Catalog()),
                var path when path.Contains("/entries/", StringComparison.Ordinal) => Json(HttpStatusCode.OK, ImageRead(hostAlt)),
                _ => Json(HttpStatusCode.NotFound, new JsonObject { ["code"] = "not_found", ["reason"] = "missing", ["detail"] = "Not here." }),
            });
            var schema = Schema();
            var export = new PlanExport.Export([], new Dictionary<string, PlanExport.Exported>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], schema);
            var rules = new PlanRules(schema);

            async Task<(bool Changed, JsonObject Asset)> MergeAsync(string alt, string planAlt, bool rebuildAfter)
            {
                hostAlt = alt;
                var images = Images(stub.Connection, folder);
                await images.LoadReadsAsync([AssetId], export);
                var asset = Asset(planAlt);
                var steps = new List<JsonObject>
                {
                    new() { ["create"] = "article", ["id"] = "article-a", ["fields"] = new JsonObject { ["image"] = asset } },
                };
                var writers = await images.BuildWritersAsync(steps);
                var mapper = Mapper(schema, images.SnapshotReferences(), export.ReferenceNodes);
                var context = new PlanImages.Context(export, mapper, rules);
                var changed = await images.MergeAsync(AssetId, steps, writers, context, publishedAt: false);
                if (rebuildAfter && changed)
                {
                    var rebuilt = await images.BuildWritersAsync(steps);
                    Assert.Equal(alt, (string?)rebuilt.Of(AssetId).Single().Writer.Target["alt"]);
                    Assert.False(await images.MergeAsync(AssetId, steps, rebuilt, context, publishedAt: false));
                }
                return (changed, asset);
            }

            var unchanged = await MergeAsync("Plan", "Plan", rebuildAfter: false);
            Assert.False(unchanged.Changed);
            Assert.Equal("Plan", (string?)unchanged.Asset["alt"]);

            var changed = await MergeAsync("Host", "Plan", rebuildAfter: true);
            Assert.True(changed.Changed);
            Assert.Equal("Host", (string?)changed.Asset["alt"]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static JsonObject Meta() => new()
    {
        ["version"] = CliOutput.Version,
        ["environment"] = "development",
        ["catalogHash"] = "",
        ["schemaHash"] = "s",
        ["actor"] = new JsonObject { ["kind"] = "user", ["id"] = "test", ["name"] = "Test" },
        ["scopes"] = new JsonArray(),
        ["permissions"] = new JsonArray(),
        ["features"] = new JsonArray(),
    };

    private static JsonObject Catalog() => new()
    {
        ["items"] = new JsonArray(new JsonObject
        {
            ["name"] = "entries.get",
            ["effect"] = "read",
            ["scope"] = "content:read",
            ["summary"] = "Gets an entry.",
            ["http"] = new JsonObject { ["method"] = "GET", ["path"] = "/api/authoring/v1/entries/{entry}", ["successStatus"] = 200 },
            ["input"] = new JsonObject { ["type"] = "object" },
        }),
    };

    private static JsonObject ImageRead(string alt) => new()
    {
        ["id"] = AssetId,
        ["type"] = "image",
        ["locale"] = "en",
        ["fields"] = new JsonObject
        {
            ["blob"] = new JsonObject { ["sha256"] = Hash, ["name"] = "photo.jpg" },
            ["alt"] = alt,
        },
        ["sys"] = new JsonObject { ["locales"] = new JsonArray("en"), ["visibility"] = new JsonArray("public") },
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private sealed class StubConnection : IDisposable
    {
        private readonly StringWriter _out = new();
        private readonly StringWriter _error = new();
        private readonly Connection _connection;

        public StubConnection(string folder, Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            var context = new CliContext
            {
                Out = _out,
                Error = _error,
                IsTerminal = false,
                WorkingDirectory = folder,
                GetEnvironmentVariable = name => name == "ARONIA_CONFIG_DIR" ? Path.Combine(folder, ".config") : null,
                CreateHttpHandler = () => new Handler(respond),
            };
            var output = new CliOutput(context, OutputFormat.Json);
            _connection = Connection.Open(context, output, "http://localhost:5999");
            _connection.Client.Token = "test";
        }

        public Connection Connection => _connection;

        public void Dispose()
        {
            _connection.Dispose();
            _out.Dispose();
            _error.Dispose();
        }

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(respond(request));
        }
    }
}
