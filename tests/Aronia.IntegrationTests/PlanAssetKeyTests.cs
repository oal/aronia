using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Operations.Runs;
using Aronia.Media.NetVips;
using Aronia.Plans;
using Aronia.Schema;
using Aronia.TestModel;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>$key</c> in a <c>$asset</c> value's own fields (docs/spec/08-agents.md#plans): resolved where a reference goes, as in
/// any field, and refused in a text field, by <c>plans.check</c> and <c>plans.apply</c> alike.
/// </summary>
public sealed class PlanAssetKeyTests : IDisposable
{
    private const string Namespace = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    public void Dispose() => Directory.Delete(_blobs, recursive: true);

    /// <summary>The test model whose image type has references: a photographer, and others pictured.</summary>
    private sealed class PhotographerModel : IContentModel
    {
        private const string Hash = "sha256:assetreferences000000000000";

        public static ContentModel Model { get; } = Make(computed: false);

        internal static ContentModel Make(bool computed)
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            var image = SchemaPlanTests.Type(manifest, "image");
            var fields = image["fields"]!.AsArray();
            foreach (var (key, kind) in new[] { ("photographer", "ref"), ("pictured", "refs") })
            {
                fields.Add(new JsonObject
                {
                    ["key"] = key, ["kind"] = kind, ["format"] = null, ["required"] = false, ["nullable"] = kind == "ref",
                    ["localized"] = false, ["default"] = kind == "ref" ? null : new JsonArray(), ["constraints"] = new JsonObject(), ["builtIn"] = false,
                    ["targets"] = new JsonArray("author"),
                });
            }
            fields.First(f => (string?)f!["key"] == "alt")!["renamedFrom"] = new JsonArray("altText");
            foreach (var key in new[] { "note", "special" })
            {
                fields.Add(new JsonObject
                {
                    ["key"] = key, ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true,
                    ["localized"] = false, ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
                });
            }
            fields.First(f => (string?)f!["key"] == "special")!["requiresPermission"] = "SeoPermission";
            if (computed)
            {
                var info = SchemaPlanTests.Type(manifest, "article")["fields"]!.AsArray().OfType<JsonObject>()
                    .Single(f => (string?)f["key"] == "seo").DeepClone().AsObject();
                info["key"] = "info";
                info["localized"] = false;
                info["renamedFrom"] = new JsonArray("meta");
                fields.Add(info);
                var values = image["computed"] as JsonArray ?? new JsonArray();
                foreach (var key in new[] { "altText", "meta" })
                {
                    values.Add(new JsonObject { ["key"] = key, ["kind"] = "text", ["format"] = null, ["nullable"] = false });
                }
                image["computed"] = values;
            }
            var fileFields = SchemaPlanTests.Type(manifest, "file")["fields"]!.AsArray();
            fileFields.Add(new JsonObject
            {
                ["key"] = "alt", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true,
                ["localized"] = false, ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
            fileFields.Add(new JsonObject
            {
                ["key"] = "note", ["kind"] = "text", ["format"] = null, ["required"] = false, ["nullable"] = true,
                ["localized"] = true, ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false,
            });
            var hash = computed ? "sha256:assetreferencescomputed0000" : Hash;
            manifest["hash"] = hash;
            var model = TestModel.TestModel.Model;
            return new ContentModel(manifest.ToJsonString(), hash, model.Types, model.Sites);
        }
    }

    private sealed class ComputedPhotographerModel : IContentModel
    {
        public static ContentModel Model { get; } = PhotographerModel.Make(computed: true);
    }

    private Task<AroniaTestHost> StartAsync(bool inChunks, Dictionary<string, string?>? extra = null, bool computed = false)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Access:Grants:writer@example.com:Roles:0"] = "contentWriter",
            ["Aronia:Access:Roles:contentWriter:0"] = "content.read",
            ["Aronia:Access:Roles:contentWriter:1"] = "content.write",
        };
        if (inChunks)
        {
            configuration["Aronia:Plans:DryRunStepLimit"] = "1";
            configuration["Aronia:Plans:ChunkSize"] = "1";
        }
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return computed
            ? AroniaTestHost.StartAsync<ComputedPhotographerModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips(),
                configuration: configuration)
            : AroniaTestHost.StartAsync<PhotographerModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips(),
                configuration: configuration);
    }

    private static async Task<HttpClient> WriterAsync(AroniaTestHost host) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("writer@example.com", "Writer", ["content:read", "content:write"], Ct));

    private static JsonObject FieldAsset(string sha, string field, JsonNode? value, string? name = "kari.jpg") =>
        new() { ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = name }, [field] = value?.DeepClone() };

    private static JsonObject PortraitWith(string sha, string key, string? locale, JsonObject? asset = null)
    {
        var step = new JsonObject
        {
            ["create"] = "author", ["key"] = key,
            ["fields"] = new JsonObject { ["name"] = key, ["portrait"] = asset ?? FieldAsset(sha, "alt", key) },
        };
        if (locale is not null)
        {
            step["locale"] = locale;
        }
        return step;
    }

    private static JsonObject AssetOf(string sha, string? type, params (string Field, JsonNode? Value)[] fields)
    {
        var asset = new JsonObject { ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" } };
        if (type is not null)
        {
            asset["type"] = type;
        }
        foreach (var (field, value) in fields)
        {
            asset[field] = value?.DeepClone();
        }
        return asset;
    }

    private static async Task<JsonNode> ApplyRunAsync(AroniaTestHost host, JsonObject request, bool dryRun = false)
    {
        var started = (await host.Authoring.PostJson(dryRun ? "plans/apply?dryRun=true" : "plans/apply", request)).Json;
        if (started["run"] is null)
        {
            return started;
        }
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var done = (await host.Authoring.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)done["state"]);
        return done["result"]!;
    }

    private static JsonNode? AssetWarning(JsonNode result) =>
        result["warnings"]!.AsArray().SingleOrDefault(w => (string?)w!["code"] == "assetValueConflict");

    private static async Task<string> UploadAsync(AroniaTestHost host, string name = "kari.jpg") =>
        (string)(await MediaTests.UploadAsync(host, name == "kari.jpg" ? MediaTests.Jpeg(40, 30) : MediaTests.Jpeg(41, 30), name)).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;

    private static JsonObject Request(JsonArray steps, bool publish = false) => new()
    {
        ["plan"] = new JsonObject
        {
            ["version"] = 1, ["namespace"] = Namespace, ["changeset"] = new JsonObject { ["title"] = "Portraits" }, ["steps"] = steps, ["publish"] = publish,
        },
    };

    private static JsonObject Portrait(string sha, string key, string alt, string? name = "kari.jpg") => new()
    {
        ["create"] = "author",
        ["key"] = key,
        ["fields"] = new JsonObject { ["name"] = key, ["portrait"] = Asset(sha, name, alt) },
    };

    private static JsonObject Asset(string sha, string? name, string? alt = null, string? caption = null)
    {
        var value = new JsonObject { ["$asset"] = new JsonObject { ["sha256"] = sha } };
        if (name is not null)
        {
            value["$asset"]!["name"] = name;
        }
        if (alt is not null)
        {
            value["alt"] = alt;
        }
        if (caption is not null)
        {
            value["caption"] = caption;
        }
        return value;
    }

    private static JsonObject PortraitAsset(string sha, string key, JsonObject asset) => new()
    {
        ["create"] = "author",
        ["key"] = key,
        ["fields"] = new JsonObject { ["name"] = key, ["portrait"] = asset },
    };

    private static JsonObject Author(string key) => new() { ["create"] = "author", ["key"] = key, ["fields"] = new JsonObject { ["name"] = key } };

    private static JsonObject Kari(string sha, string field, JsonNode value, bool typed)
    {
        var portrait = new JsonObject { ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" }, [field] = value };
        if (typed)
        {
            portrait["type"] = "image";
        }
        return new() { ["create"] = "author", ["key"] = "kari", ["fields"] = new JsonObject { ["name"] = "Kari", ["portrait"] = portrait } };
    }

    private static JsonObject Key(string key) => new() { ["$key"] = key };

    private static JsonObject Nested(string sha) => new() { ["$asset"] = new JsonObject { ["sha256"] = sha } };

    private static Guid IdOf(string key) => DeterministicId.Create(Guid.Parse(Namespace), key);

    [Theory]
    [InlineData(false, false, "photographer")]
    [InlineData(false, true, "photographer")]
    [InlineData(true, false, "photographer")]
    [InlineData(true, true, "photographer")]
    [InlineData(false, true, "pictured")]
    [InlineData(true, false, "pictured")]
    public async Task A_key_in_an_assets_reference_field_names_the_plans_entry(bool inChunks, bool typed, string field)
    {
        await using var host = await StartAsync(inChunks);
        var sha = await UploadAsync(host);
        // Ola comes after the step that names them, and Nils is stored already.
        (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "author", ["id"] = IdOf("nils").ToString(), ["fields"] = new JsonObject { ["name"] = "nils" } }))
            .Expect(HttpStatusCode.Created);
        JsonNode value = field == "pictured" ? new JsonArray(Key("ola"), Key("nils")) : Key("ola");
        string[] expected = field == "pictured" ? [IdOf("ola").ToString(), IdOf("nils").ToString()] : [IdOf("ola").ToString()];
        JsonArray Steps() => [Kari(sha, field, value.DeepClone(), typed), Author("ola")];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps()))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)check["valid"]!, check.ToJsonString());

        string changeset;
        if (inChunks)
        {
            var run = (await host.Authoring.PostJson("plans/apply", Request(Steps()))).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!;
            await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
            var done = (await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json;
            Assert.True((string?)done["state"] == "succeeded", done.ToJsonString());
            changeset = (string)done["result"]!["changeset"]!;
        }
        else
        {
            (await host.Authoring.PostJson("plans/apply?dryRun=true", Request(Steps()))).Expect(HttpStatusCode.OK);
            changeset = (string)(await host.Authoring.PostJson("plans/apply", Request(Steps()))).Expect(HttpStatusCode.OK).Json["changeset"]!;
        }

        var entry = (await host.Authoring.GetJson($"entries/{IdOf("asset:" + sha)}?changeset={changeset}")).Expect(HttpStatusCode.OK).Json;
        var stored = entry["fields"]![field]!;
        Assert.Equal(expected, stored is JsonArray items ? items.Select(i => (string)i!["id"]!) : [(string)stored["id"]!]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blob_beside_an_asset_is_overwritten_by_apply_and_passed_by_check(bool typed)
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var blob = new JsonObject { ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.5 } };
        JsonArray Steps() => [Kari(sha, "blob", blob.DeepClone(), typed)];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps()))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)check["valid"]!, check.ToJsonString());
        (await host.Authoring.PostJson("plans/apply", Request(Steps()))).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_key_where_no_reference_goes_is_refused_by_check_and_apply_alike(bool inChunks, bool typed)
    {
        await using var host = await StartAsync(inChunks);
        var sha = await UploadAsync(host);
        var wrong = new List<string>();
        var cases = new List<(string Field, JsonNode Value)>
        {
            ("alt", Key("ola")), ("alt", Key("nobody")), ("alt", new JsonObject { ["$key"] = 5 }), ("$key", "ola"), ("$markdown", "x"),
            // An asset isn't made inside another's fields, wherever in them it stands.
            ("alt", Nested(sha)), ("photographer", Nested(sha)), ("pictured", new JsonArray(Nested(sha))), ("alt", new JsonObject { ["x"] = Nested(sha) }),
            ("photographer", new JsonObject { ["$asset"] = 5 }),
        };
        if (typed)
        {
            // Without a type, the check can't tell that the blob's type has the field.
            cases.AddRange([("photographer", new JsonObject { ["$key"] = 5 }), ("photographer", Key("nobody")), ("photographer", new JsonObject { ["$other"] = "x" })]);
        }
        foreach (var (field, value) in cases)
        {
            JsonArray Steps() => [Kari(sha, field, value.DeepClone(), typed), Author("ola")];
            var label = $"{field} = {value.ToJsonString()}";
            var check = (await host.Authoring.PostJson("plans/check", Request(Steps()))).Expect(HttpStatusCode.OK).Json;
            var problem = check["problems"]!.AsArray().FirstOrDefault();
            if ((bool)check["valid"]! || problem is null)
            {
                wrong.Add($"{label}: check passed {check.ToJsonString()}");
                continue;
            }
            foreach (var path in inChunks ? new[] { "plans/apply" } : ["plans/apply?dryRun=true", "plans/apply"])
            {
                var reply = await host.Authoring.PostJson(path, Request(Steps()));
                var reason = (string?)reply.Json["reason"];
                if (inChunks && reply.Status == HttpStatusCode.Accepted)
                {
                    var run = reply.Json["run"]!["id"]!;
                    await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
                    reason = (string?)(await host.Authoring.GetJson($"runs/{run}")).Expect(HttpStatusCode.OK).Json["problem"]?["reason"];
                }
                else if ((int)reply.Status is < 400 or >= 500)
                {
                    reason = null;
                }
                if (reason != (string?)problem["reason"])
                {
                    wrong.Add($"{label}, {path}: {(int)reply.Status} {reason}, check says {problem.ToJsonString()}");
                }
            }
        }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    private static async Task<JsonNode> ApplyAsync(AroniaTestHost host, JsonObject request, bool dryRun = false)
    {
        var body = new JsonObject { ["plan"] = request["plan"]!.DeepClone() };
        return (await host.Authoring.PostJson(dryRun ? "plans/apply?dryRun=true" : "plans/apply", body)).Expect(HttpStatusCode.OK).Json;
    }

    private static async Task<JsonObject> AssetFieldsAsync(AroniaTestHost host, string sha, string locale = "en")
    {
        var entry = (await host.Authoring.GetJson($"entries/{IdOf("asset:" + sha)}?locale={locale}")).Expect(HttpStatusCode.OK).Json;
        return (JsonObject)entry["fields"]!;
    }

    [Fact]
    public async Task Two_values_for_one_file_leave_no_changeset_or_history_when_applied_again()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var asset = IdOf("asset:" + sha);
        JsonArray Steps() => [Portrait(sha, "one", "One"), Portrait(sha, "two", "Two")];

        var firstDry = await ApplyAsync(host, Request(Steps(), publish: true), dryRun: true);
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        Assert.NotNull(first["changeset"]);
        Assert.Equal(first["steps"]!.ToJsonString(), firstDry["steps"]!.ToJsonString());
        var fields = await AssetFieldsAsync(host, sha);
        Assert.Equal("Two", (string?)fields["alt"]);
        Assert.Equal("kari.jpg", (string?)fields["blob"]!["name"]);
        var revision = await Database.ScalarAsync(host, "SELECT revision FROM aronia.entries WHERE id = $1", asset);
        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", asset);
        var events = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1", asset);
        var changesets = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets");

        var dry = await ApplyAsync(host, Request(Steps(), publish: true), dryRun: true);
        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        foreach (var result in new[] { dry, second })
        {
            Assert.False((bool)result["published"]!);
            Assert.Null(result["changeset"]);
            Assert.All(result["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        }
        Assert.Equal(second["steps"]!.ToJsonString(), dry["steps"]!.ToJsonString());
        Assert.Equal(second["warnings"]!.ToJsonString(), dry["warnings"]!.ToJsonString());
        Assert.Equal(changesets, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
        Assert.Equal(revision, await Database.ScalarAsync(host, "SELECT revision FROM aronia.entries WHERE id = $1", asset));
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", asset));
        Assert.Equal(events, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1", asset));
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
    }

    [Fact]
    public async Task A_plan_that_creates_the_asset_for_the_first_time_writes_the_last_value()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var asset = IdOf("asset:" + sha);
        JsonArray Steps() => [Portrait(sha, "one", "One"), Portrait(sha, "two", "Two")];
        var applied = await ApplyAsync(host, Request(Steps(), publish: false));
        Assert.NotNull(applied["changeset"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", asset));
        var fields = (await host.Authoring.GetJson($"entries/{asset}?locale=en&changeset={(string?)applied["changeset"]}")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Two", (string?)fields["alt"]);
    }

    [Fact]
    public async Task A_chunked_plan_with_two_values_in_different_chunks_leaves_no_history_on_the_asset()
    {
        await using var host = await StartAsync(inChunks: true);
        var sha = await UploadAsync(host);
        var asset = IdOf("asset:" + sha);
        JsonArray Steps() => [Portrait(sha, "one", "One"), Portrait(sha, "two", "Two")];

        var first = (await host.Authoring.PostJson("plans/apply", Request(Steps(), publish: true))).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var firstDone = (await host.Authoring.GetJson($"runs/{first["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)firstDone["state"]);
        Assert.True((bool)firstDone["result"]!["published"]!);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
        var revisions = await Database.ScalarAsync(host, "SELECT revision FROM aronia.entries WHERE id = $1", asset);
        var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", asset);
        var events = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1", asset);

        var second = (await host.Authoring.PostJson("plans/apply", Request(Steps(), publish: true))).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var secondDone = (await host.Authoring.GetJson($"runs/{second["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)secondDone["state"]);
        var result = secondDone["result"]!;
        Assert.False((bool)result["published"]!);
        Assert.Null(result["changeset"]);
        Assert.Equal(revisions, await Database.ScalarAsync(host, "SELECT revision FROM aronia.entries WHERE id = $1", asset));
        Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", asset));
        Assert.Equal(events, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1", asset));
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
    }

    [Fact]
    public async Task Three_values_and_an_earlier_only_field_end_at_the_last_value_and_keep_no_changeset()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        JsonArray Steps() =>
        [
            PortraitAsset(sha, "one", Asset(sha, "kari.jpg", "One", "First only")),
            PortraitAsset(sha, "two", Asset(sha, "kari.jpg", "Two")),
            PortraitAsset(sha, "three", Asset(sha, "kari.jpg", "One")),
        ];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps(), publish: true))).Expect(HttpStatusCode.OK).Json;
        var checkedWarning = Assert.Single(check["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
        Assert.Equal("/steps/2/fields/portrait", (string?)checkedWarning["path"]);
        Assert.Contains("/steps/1/fields/portrait", (string)checkedWarning["message"]!, StringComparison.Ordinal);
        Assert.Contains("/steps/2/fields/portrait", (string)checkedWarning["message"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("/steps/0/fields/portrait", (string)checkedWarning["message"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("caption", (string)checkedWarning["message"]!, StringComparison.Ordinal);

        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        var warning = Assert.Single(first["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
        Assert.Equal("/steps/2/fields/portrait", (string?)warning["path"]);
        Assert.Equal((string?)checkedWarning["message"], (string?)warning["message"]);
        var fields = await AssetFieldsAsync(host, sha);
        Assert.Equal("One", (string?)fields["alt"]);
        Assert.Equal("First only", (string?)fields["caption"]);
        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.Null(second["changeset"]);
        Assert.False((bool)second["published"]!);
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
        Assert.Equal("First only", (string?)(await AssetFieldsAsync(host, sha))["caption"]);
    }

    [Fact]
    public async Task Two_locales_for_one_file_keep_each_locales_last_value()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        JsonArray Steps() =>
        [
            new JsonObject
            {
                ["create"] = "author", ["key"] = "one", ["locale"] = "en",
                ["fields"] = new JsonObject { ["name"] = "one", ["portrait"] = Asset(sha, "kari.jpg", "One") },
            },
            new JsonObject
            {
                ["create"] = "author", ["key"] = "two", ["locale"] = "nb",
                ["fields"] = new JsonObject { ["name"] = "two", ["portrait"] = Asset(sha, "kari.jpg", "Two") },
            },
        ];
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha, "en"))["alt"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha, "nb"))["alt"]);
        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.Null(second["changeset"]);
        Assert.False((bool)second["published"]!);
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha, "en"))["alt"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha, "nb"))["alt"]);
    }

    [Fact]
    public async Task An_explicit_step_on_the_asset_between_two_uses_keeps_the_end_state_today()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var asset = IdOf("asset:" + sha);
        JsonArray Steps() =>
        [
            PortraitAsset(sha, "one", Asset(sha, "kari.jpg", "One", "First only")),
            new JsonObject { ["set"] = asset.ToString(), ["fields"] = new JsonObject { ["alt"] = "Middle", ["caption"] = "By hand" } },
            PortraitAsset(sha, "two", Asset(sha, "kari.jpg", "Two")),
        ];
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        var fields = await AssetFieldsAsync(host, sha);
        Assert.Equal("Two", (string?)fields["alt"]);
        Assert.Equal("By hand", (string?)fields["caption"]);
        // The same plan again ends at the same asset state.
        await ApplyAsync(host, Request(Steps(), publish: true));
        fields = await AssetFieldsAsync(host, sha);
        Assert.Equal("Two", (string?)fields["alt"]);
        Assert.Equal("By hand", (string?)fields["caption"]);
    }

    [Fact]
    public async Task An_explicit_step_on_one_file_leaves_another_file_in_the_plan_planned()
    {
        await using var host = await StartAsync(inChunks: false);
        var first = await UploadAsync(host);
        var second = await UploadAsync(host, "other.jpg");
        var firstAsset = IdOf("asset:" + first);
        JsonArray Steps() =>
        [
            Portrait(first, "one", "Same"),
            new JsonObject { ["set"] = firstAsset.ToString(), ["fields"] = new JsonObject { ["alt"] = "Same" } },
            Portrait(first, "two", "Same"),
            Portrait(second, "three", "One"),
            Portrait(second, "four", "Two"),
        ];
        var applied = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)applied["published"]!);
        Assert.Equal("Same", (string?)(await AssetFieldsAsync(host, first))["alt"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, second))["alt"]);
        var again = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.Null(again["changeset"]);
        Assert.False((bool)again["published"]!);
        Assert.All(again["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, second))["alt"]);
    }

    [Fact]
    public async Task A_file_used_once_behaves_as_before()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        JsonArray Steps() => [Portrait(sha, "one", "One")];
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.Null(second["changeset"]);
        Assert.False((bool)second["published"]!);
        Assert.All(second["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
    }

    [Fact]
    public async Task A_key_in_two_values_for_one_file_ends_at_the_last_value()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var ola = IdOf("ola");
        JsonObject WithRef(string key, string alt) => new()
        {
            ["create"] = "author", ["key"] = key,
            ["fields"] = new JsonObject
            {
                ["name"] = key,
                ["portrait"] = new JsonObject
                {
                    ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" },
                    ["alt"] = alt,
                    ["photographer"] = new JsonObject { ["$key"] = "ola" },
                },
            },
        };
        JsonArray Steps() =>
        [
            WithRef("one", "One"),
            WithRef("two", "Two"),
            new JsonObject { ["create"] = "author", ["key"] = "ola", ["fields"] = new JsonObject { ["name"] = "Ola" } },
        ];
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        var fields = await AssetFieldsAsync(host, sha);
        Assert.Equal("Two", (string?)fields["alt"]);
        Assert.Equal(ola.ToString(), (string?)fields["photographer"]!["id"]);
        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.Null(second["changeset"]);
        Assert.False((bool)second["published"]!);
    }

    [Fact]
    public async Task Two_values_naming_different_asset_types_keep_the_first_type()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        JsonArray Steps() =>
        [
            PortraitAsset(sha, "one", new JsonObject { ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" }, ["type"] = "image", ["alt"] = "One" }),
            PortraitAsset(sha, "two", new JsonObject { ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" }, ["type"] = "file", ["alt"] = "Two" }),
        ];
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        var entry = (await host.Authoring.GetJson($"entries/{IdOf("asset:" + sha)}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("image", (string?)entry["type"]);
        Assert.Equal("Two", (string?)entry["fields"]!["alt"]);
        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.Null(second["changeset"]);
        Assert.False((bool)second["published"]!);
    }

    [Fact]
    public async Task Values_for_one_file_that_differ_in_a_field_warn_once_in_check_and_apply()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        JsonArray Steps() => [Portrait(sha, "one", "One"), Portrait(sha, "two", "Two")];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps()))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)check["valid"]!, check.ToJsonString());
        var checkedWarning = Assert.Single(check["warnings"]!.AsArray())!;
        Assert.Equal("assetValueConflict", (string?)checkedWarning["code"]);
        Assert.Equal("assetValueConflict", (string?)checkedWarning["reason"]);
        Assert.Equal(1, (int?)checkedWarning["step"]);
        Assert.Equal("/steps/1/fields/portrait", (string?)checkedWarning["path"]);
        var checkedMessage = (string)checkedWarning["message"]!;
        Assert.Contains("/steps/0/fields/portrait", checkedMessage, StringComparison.Ordinal);
        Assert.Contains("/steps/1/fields/portrait", checkedMessage, StringComparison.Ordinal);
        Assert.Contains("alt", checkedMessage, StringComparison.Ordinal);
        Assert.Contains("last one counts", checkedMessage, StringComparison.Ordinal);
        Assert.False((bool?)checkedWarning["publishOnly"]);

        var dry = await ApplyAsync(host, Request(Steps()), dryRun: true);
        var dryWarning = Assert.Single(dry["warnings"]!.AsArray())!;
        Assert.Equal("assetValueConflict", (string?)dryWarning["code"]);
        Assert.Equal("/steps/1/fields/portrait", (string?)dryWarning["path"]);
        var dryMessage = (string)dryWarning["message"]!;
        Assert.Contains("/steps/0/fields/portrait", dryMessage, StringComparison.Ordinal);
        Assert.Contains("/steps/1/fields/portrait", dryMessage, StringComparison.Ordinal);
        Assert.Contains("last one counts", dryMessage, StringComparison.Ordinal);

        // A field one value leaves out is no conflict, and a different name for the same content alone is no conflict either.
        JsonArray LeavingOut() => [PortraitAsset(sha, "one", Asset(sha, "kari.jpg", "One")), PortraitAsset(sha, "two", Asset(sha, "kari.jpg"))];
        Assert.Empty((await host.Authoring.PostJson("plans/check", Request(LeavingOut()))).Expect(HttpStatusCode.OK).Json["warnings"]!.AsArray());
        Assert.Empty((await ApplyAsync(host, Request(LeavingOut()), dryRun: true))["warnings"]!.AsArray());
        JsonArray NamesOnly() => [PortraitAsset(sha, "one", Asset(sha, "one.jpg", "Same")), PortraitAsset(sha, "two", Asset(sha, "two.jpg", "Same"))];
        Assert.Empty((await host.Authoring.PostJson("plans/check", Request(NamesOnly()))).Expect(HttpStatusCode.OK).Json["warnings"]!.AsArray());
        Assert.Empty((await ApplyAsync(host, Request(NamesOnly()), dryRun: true))["warnings"]!.AsArray());
        // The name counts when another field differs too, and one file with more values still warns once.
        JsonArray Three() =>
        [
            PortraitAsset(sha, "one", Asset(sha, "one.jpg", "One")),
            PortraitAsset(sha, "two", Asset(sha, "two.jpg", "Two")),
            PortraitAsset(sha, "three", Asset(sha, "three.jpg", "Two")),
        ];
        var threeCheck = (await host.Authoring.PostJson("plans/check", Request(Three()))).Expect(HttpStatusCode.OK).Json;
        var threeWarning = Assert.Single(threeCheck["warnings"]!.AsArray())!;
        Assert.Equal("assetValueConflict", (string?)threeWarning["code"]);
        Assert.Contains("alt", (string)threeWarning["message"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("name", (string)threeWarning["message"]!, StringComparison.Ordinal);
        Assert.Contains("last one counts", (string)threeWarning["message"]!, StringComparison.Ordinal);
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_renamed_field_key_counts_as_the_same_field_in_both_values(bool firstOld, bool secondOld)
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        JsonArray Steps() =>
        [
            PortraitWith(sha, "one", null, FieldAsset(sha, firstOld ? "altText" : "alt", "One")),
            PortraitWith(sha, "two", null, FieldAsset(sha, secondOld ? "altText" : "alt", "Two")),
        ];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps(), publish: true))).Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(check["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
        Assert.Contains("'alt'", (string)warning["message"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("altText", (string)warning["message"]!, StringComparison.Ordinal);
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.Null(second["changeset"]);
        Assert.False((bool)second["published"]!);
        Assert.All(second["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
    }

    [Fact]
    public async Task A_computed_values_key_does_not_take_a_renamed_fields_old_key_in_asset_values()
    {
        await using var host = await StartAsync(inChunks: false, computed: true);
        var sha = await UploadAsync(host);
        var first = await ApplyAsync(host, Request([PortraitWith(sha, "one", null, FieldAsset(sha, "alt", "Old"))], publish: true));
        Assert.True((bool)first["published"]!);
        Assert.Equal("Old", (string?)(await AssetFieldsAsync(host, sha))["alt"]);

        JsonArray Steps() =>
        [
            PortraitWith(sha, "one", null, FieldAsset(sha, "alt", "New")),
            PortraitWith(sha, "two", null, FieldAsset(sha, "altText", "Computed value")),
        ];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps(), publish: true))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)check["valid"]!, check.ToJsonString());
        Assert.DoesNotContain(check["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict");

        var applied = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)applied["published"]!);
        Assert.DoesNotContain(applied["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict");
        var fields = await AssetFieldsAsync(host, sha);
        Assert.Equal("New", (string?)fields["alt"]);
        Assert.NotEqual("Computed value", (string?)fields["altText"]);
    }

    [Fact]
    public async Task A_path_inside_an_old_key_writes_while_the_whole_key_is_a_computed_value()
    {
        await using var host = await StartAsync(inChunks: false, computed: true);
        var sha = await UploadAsync(host);
        var applied = await ApplyAsync(host, Request(
            [PortraitWith(sha, "one", null, AssetOf(sha, "image", ("meta.title", JsonValue.Create("Nested"))))], publish: true));
        Assert.True((bool)applied["published"]!);
        Assert.Equal("Nested", (string?)(await AssetFieldsAsync(host, sha))["info"]!["title"]);

        await ApplyAsync(host, Request(
            [PortraitWith(sha, "one", null, AssetOf(sha, "image", ("meta", new JsonObject { ["title"] = "Computed value" })))], publish: true));
        Assert.Equal("Nested", (string?)(await AssetFieldsAsync(host, sha))["info"]!["title"]);
    }

    [Fact]
    public async Task Localized_values_over_two_locales_keep_each_locale_and_only_invariant_differences_warn()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        JsonObject With(string key, string locale, string alt, string note) => PortraitWith(sha, key, locale, new JsonObject
        {
            ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" },
            ["alt"] = alt,
            ["note"] = note,
        });
        JsonArray Steps() => [With("one", "en", "One", "X"), With("two", "nb", "Two", "Y")];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps(), publish: true))).Expect(HttpStatusCode.OK).Json;
        var checkedWarning = Assert.Single(check["warnings"]!.AsArray())!;
        Assert.Equal("assetValueConflict", (string?)checkedWarning["code"]);
        Assert.Contains("'note'", (string)checkedWarning["message"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("'alt'", (string)checkedWarning["message"]!, StringComparison.Ordinal);

        var dry = await ApplyAsync(host, Request(Steps(), publish: true), dryRun: true);
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        foreach (var result in new[] { dry, first })
        {
            var warning = Assert.Single(result["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
            Assert.Equal((string?)checkedWarning["path"], (string?)warning["path"]);
            Assert.Equal((string?)checkedWarning["message"], (string?)warning["message"]);
        }
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha, "en"))["alt"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha, "nb"))["alt"]);
        Assert.Equal("Y", (string?)(await AssetFieldsAsync(host, sha, "en"))["note"]);
        Assert.Equal("Y", (string?)(await AssetFieldsAsync(host, sha, "nb"))["note"]);

        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.Null(second["changeset"]);
        Assert.False((bool)second["published"]!);
        Assert.All(second["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha, "en"))["alt"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha, "nb"))["alt"]);
        Assert.Equal("Y", (string?)(await AssetFieldsAsync(host, sha, "en"))["note"]);

        // Same locale, localized field: the differing values warn.
        JsonArray SameLocale() =>
        [
            PortraitWith(sha, "one", "en", FieldAsset(sha, "alt", "One")),
            PortraitWith(sha, "two", "en", FieldAsset(sha, "alt", "Two")),
        ];
        var same = (await host.Authoring.PostJson("plans/check", Request(SameLocale(), publish: true))).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(same["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict" && ((string)w!["message"]!).Contains("'alt'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_chunked_plan_with_a_key_in_a_later_asset_value_applies_and_reapplies_cleanly()
    {
        await using var host = await StartAsync(inChunks: true);
        var sha = await UploadAsync(host);
        var ola = IdOf("ola");
        JsonArray Steps() =>
        [
            PortraitWith(sha, "one", null, FieldAsset(sha, "alt", "One")),
            Author("ola"),
            PortraitWith(sha, "two", null, new JsonObject
            {
                ["$asset"] = new JsonObject { ["sha256"] = sha, ["name"] = "kari.jpg" },
                ["alt"] = "Two",
                ["photographer"] = Key("ola"),
            }),
        ];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps(), publish: true))).Expect(HttpStatusCode.OK).Json;
        var checkedWarning = Assert.Single(check["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
        Assert.Equal("/steps/2/fields/portrait", (string?)checkedWarning["path"]);
        Assert.Contains("/steps/0/fields/portrait", (string)checkedWarning["message"]!, StringComparison.Ordinal);
        Assert.Contains("/steps/2/fields/portrait", (string)checkedWarning["message"]!, StringComparison.Ordinal);

        var first = await ApplyRunAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        var warning = Assert.Single(first["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
        Assert.Equal("/steps/2/fields/portrait", (string?)warning["path"]);
        Assert.Equal((string?)checkedWarning["message"], (string?)warning["message"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
        Assert.Equal(ola.ToString(), (string?)(await AssetFieldsAsync(host, sha))["photographer"]!["id"]);

        var second = await ApplyRunAsync(host, Request(Steps(), publish: true));
        Assert.False((bool)second["published"]!);
        Assert.Null(second["changeset"]);
        Assert.All(second["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        Assert.Single(second["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict");
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha))["alt"]);
        Assert.Equal(ola.ToString(), (string?)(await AssetFieldsAsync(host, sha))["photographer"]!["id"]);
    }

    [Fact]
    public async Task A_wrong_typed_value_in_the_second_asset_value_is_refused_at_its_own_step()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        JsonArray Steps() =>
        [
            PortraitWith(sha, "one", null, FieldAsset(sha, "alt", "One")),
            PortraitWith(sha, "two", null, FieldAsset(sha, "alt", JsonValue.Create(5))),
        ];
        var reply = await host.Authoring.PostJson("plans/apply", Request(Steps()));
        Assert.True((int)reply.Status >= 400 && (int)reply.Status < 500, reply.Body?.ToJsonString());
        Assert.StartsWith("Step 1 (", (string?)reply.Json["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_field_permission_in_the_second_asset_value_is_refused_at_its_own_step()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        using var writer = await WriterAsync(host);
        JsonArray Steps() =>
        [
            PortraitWith(sha, "one", null, FieldAsset(sha, "alt", "One")),
            PortraitWith(sha, "two", null, FieldAsset(sha, "special", "Secret")),
        ];
        var reply = await writer.PostJson("plans/apply", Request(Steps()));
        var problem = reply.Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.StartsWith("Step 1 (", (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_update_leaves_fields_out_by_the_entries_type_not_the_values_type(bool inChunks)
    {
        await using var host = await StartAsync(inChunks);
        var sha = await UploadAsync(host);
        JsonArray Steps() =>
        [
            PortraitWith(sha, "one", "en", FieldAsset(sha, "alt", "Base")),
            PortraitWith(sha, "two", "en", AssetOf(sha, "file", ("alt", JsonValue.Create("One")))),
            PortraitWith(sha, "three", "nb", FieldAsset(sha, "alt", "Two")),
        ];
        var first = inChunks ? await ApplyRunAsync(host, Request(Steps(), publish: true)) : await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha, "en"))["alt"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha, "nb"))["alt"]);
        var second = inChunks ? await ApplyRunAsync(host, Request(Steps(), publish: true)) : await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.False((bool)second["published"]!);
        Assert.Null(second["changeset"]);
        Assert.All(second["steps"]!.AsArray(), s => Assert.Equal("unchanged", (string?)s!["outcome"]));
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha, "en"))["alt"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha, "nb"))["alt"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Warnings_use_the_assets_entry_type_when_types_differ(bool inChunks)
    {
        await using var host = await StartAsync(inChunks);
        var sha = await UploadAsync(host);
        var setup = Request([PortraitWith(sha, "base", null, AssetOf(sha, "image", ("alt", JsonValue.Create("Base"))))], publish: true);
        _ = inChunks ? await ApplyRunAsync(host, setup) : await ApplyAsync(host, setup);
        JsonArray Steps() =>
        [
            PortraitWith(sha, "one", "en", AssetOf(sha, null, ("alt", JsonValue.Create("One")), ("note", JsonValue.Create("X")))),
            PortraitWith(sha, "two", "nb", AssetOf(sha, null, ("alt", JsonValue.Create("Two")), ("note", JsonValue.Create("Y")))),
        ];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps(), publish: true))).Expect(HttpStatusCode.OK).Json;
        var checkedWarning = Assert.Single(check["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
        Assert.Contains("'note'", (string)checkedWarning["message"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("'alt'", (string)checkedWarning["message"]!, StringComparison.Ordinal);
        if (!inChunks)
        {
            var dry = await ApplyAsync(host, Request(Steps(), publish: true), dryRun: true);
            var dryWarning = Assert.Single(dry["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
            Assert.Equal((string?)checkedWarning["message"], (string?)dryWarning["message"]);
        }
        var first = inChunks ? await ApplyRunAsync(host, Request(Steps(), publish: true)) : await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        var warning = Assert.Single(first["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
        Assert.Equal((string?)checkedWarning["path"], (string?)warning["path"]);
        Assert.Equal((string?)checkedWarning["message"], (string?)warning["message"]);
        Assert.Equal("One", (string?)(await AssetFieldsAsync(host, sha, "en"))["alt"]);
        Assert.Equal("Two", (string?)(await AssetFieldsAsync(host, sha, "nb"))["alt"]);
        Assert.Equal("Y", (string?)(await AssetFieldsAsync(host, sha, "en"))["note"]);
        var second = inChunks ? await ApplyRunAsync(host, Request(Steps(), publish: true)) : await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.False((bool)second["published"]!);
        Assert.Null(second["changeset"]);
    }

    [Fact]
    public async Task A_conflict_warning_compares_values_after_resolving_keys()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var ola = IdOf("ola");
        JsonArray Steps() =>
        [
            PortraitWith(sha, "one", null, AssetOf(sha, null, ("photographer", Key("ola")))),
            PortraitWith(sha, "two", null, AssetOf(sha, null, ("photographer", JsonValue.Create(ola.ToString())))),
            Author("ola"),
        ];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps(), publish: true))).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(check["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict");
        var dry = await ApplyAsync(host, Request(Steps(), publish: true), dryRun: true);
        Assert.DoesNotContain(dry["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict");
        var first = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.True((bool)first["published"]!);
        Assert.DoesNotContain(first["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict");
        Assert.Equal(ola.ToString(), (string?)(await AssetFieldsAsync(host, sha))["photographer"]!["id"]);
        var second = await ApplyAsync(host, Request(Steps(), publish: true));
        Assert.False((bool)second["published"]!);
        Assert.Null(second["changeset"]);
    }

    [Fact]
    public async Task A_file_whose_type_cannot_be_known_gives_no_conflict_warning()
    {
        await using var host = await StartAsync(inChunks: false);
        var missing = new string('a', 64);
        JsonArray Untyped() =>
        [
            PortraitWith(missing, "one", null, FieldAsset(missing, "alt", "One")),
            PortraitWith(missing, "two", null, FieldAsset(missing, "alt", "Two")),
        ];
        var check = (await host.Authoring.PostJson("plans/check", Request(Untyped(), publish: true))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)check["valid"]!, check.ToJsonString());
        Assert.DoesNotContain(check["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict");
        JsonArray Typed() =>
        [
            PortraitWith(missing, "one", null, AssetOf(missing, "image", ("alt", JsonValue.Create("One")))),
            PortraitWith(missing, "two", null, AssetOf(missing, "image", ("alt", JsonValue.Create("Two")))),
        ];
        var typed = (await host.Authoring.PostJson("plans/check", Request(Typed(), publish: true))).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(typed["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict");
    }

    [Fact]
    public async Task A_malformed_asset_value_does_not_hide_later_values_of_its_step_from_the_index()
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var step = new JsonObject
        {
            ["create"] = "author", ["key"] = "one",
            ["fields"] = new JsonObject
            {
                ["name"] = new JsonObject { ["$asset"] = new JsonObject { ["sha256"] = "bad" } },
                ["portrait"] = FieldAsset(sha, "alt", "One"),
                ["attachment"] = FieldAsset(sha, "alt", "Two"),
            },
        };
        var check = (await host.Authoring.PostJson("plans/check", Request([step], publish: true))).Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(check["warnings"]!.AsArray(), w => (string?)w!["code"] == "assetValueConflict")!;
        Assert.Contains("/steps/0/fields/portrait", (string)warning["message"]!, StringComparison.Ordinal);
        Assert.Contains("/steps/0/fields/attachment", (string)warning["message"]!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_set_to_an_asset_made_by_its_own_step_checks_and_applies(bool typed)
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var assetKey = "asset:" + sha;
        JsonArray Steps() =>
        [
            Kari(sha, "alt", JsonValue.Create("One"), typed),
            new JsonObject { ["set"] = new JsonObject { ["$key"] = assetKey }, ["fields"] = new JsonObject { ["alt"] = "Updated" } },
        ];
        var check = (await host.Authoring.PostJson("plans/check", Request(Steps()))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)check["valid"]!, check.ToJsonString());
        var request = Request(Steps());
        var empty = (await host.Authoring.PostJson("plans/check", new JsonObject
        {
            ["plan"] = request["plan"]!.DeepClone(),
            ["empty"] = true,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)empty["valid"]!, empty.ToJsonString());
        Assert.Empty(empty["unresolvedKeys"]!.AsArray());
        var applied = await ApplyAsync(host, request, dryRun: true);
        Assert.Equal("updated", (string?)applied["steps"]![1]!["outcome"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reference_to_an_asset_made_by_a_later_step_is_missing_only_with_empty(bool typed)
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var assetKey = "asset:" + sha;
        JsonArray Steps() =>
        [
            new JsonObject
            {
                ["create"] = "author", ["key"] = "one",
                ["fields"] = new JsonObject { ["name"] = "One", ["portrait"] = new JsonObject { ["$key"] = assetKey } },
            },
            Kari(sha, "alt", JsonValue.Create("Two"), typed),
        ];
        var normal = (await host.Authoring.PostJson("plans/check", Request(Steps()))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)normal["valid"]!, normal.ToJsonString());
        var request = Request(Steps());
        var empty = (await host.Authoring.PostJson("plans/check", new JsonObject
        {
            ["plan"] = request["plan"]!.DeepClone(),
            ["empty"] = true,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)empty["valid"]!, empty.ToJsonString());
        Assert.Contains(empty["problems"]!.AsArray(), p =>
            (int?)p!["step"] == 0 && ((string?)p["path"] ?? "").StartsWith("/steps/0/fields/portrait", StringComparison.Ordinal)
            && (string?)p["code"] == "validation" && (string?)p["reason"] == "fieldInvalid");
        Assert.Empty(empty["unresolvedKeys"]!.AsArray());
        var apply = await host.Authoring.PostJson("plans/apply?dryRun=true", Request(Steps()));
        apply.Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("unpublish")]
    public async Task Empty_check_refuses_taking_down_an_asset_made_by_the_plan_as_bad_input(string action)
    {
        await using var host = await StartAsync(inChunks: false);
        var sha = await UploadAsync(host);
        var assetKey = "asset:" + sha;
        JsonArray Steps() =>
        [
            Kari(sha, "alt", JsonValue.Create("One"), typed: false),
            new JsonObject { [action] = new JsonObject { ["$key"] = assetKey } },
        ];
        var request = Request(Steps());
        var empty = (await host.Authoring.PostJson("plans/check", new JsonObject
        {
            ["plan"] = request["plan"]!.DeepClone(),
            ["empty"] = true,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)empty["valid"]!, empty.ToJsonString());
        Assert.Contains(empty["problems"]!.AsArray(), p =>
            (int?)p!["step"] == 1 && (string?)p["path"] == $"/steps/1/{action}"
            && (string?)p["code"] == "usage" && (string?)p["reason"] == "badInput");
        Assert.DoesNotContain(empty["problems"]!.AsArray(), p => (string?)p!["reason"] == "entry");
        var apply = await host.Authoring.PostJson("plans/apply?dryRun=true", Request(Steps()));
        apply.Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

}
