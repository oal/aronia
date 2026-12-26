using System.Net;
using System.Text.Json.Nodes;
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

        public static ContentModel Model { get; } = Make();

        private static ContentModel Make()
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            var fields = SchemaPlanTests.Type(manifest, "image")["fields"]!.AsArray();
            foreach (var (key, kind) in new[] { ("photographer", "ref"), ("pictured", "refs") })
            {
                fields.Add(new JsonObject
                {
                    ["key"] = key, ["kind"] = kind, ["format"] = null, ["required"] = false, ["nullable"] = kind == "ref",
                    ["localized"] = false, ["default"] = kind == "ref" ? null : new JsonArray(), ["constraints"] = new JsonObject(), ["builtIn"] = false,
                    ["targets"] = new JsonArray("author"),
                });
            }
            manifest["hash"] = Hash;
            var model = TestModel.TestModel.Model;
            return new ContentModel(manifest.ToJsonString(), Hash, model.Types, model.Sites);
        }
    }

    private Task<AroniaTestHost> StartAsync(bool inChunks) =>
        AroniaTestHost.StartAsync<PhotographerModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips(),
            configuration: inChunks ? new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "1", ["Aronia:Plans:ChunkSize"] = "1" } : null);

    private static async Task<string> UploadAsync(AroniaTestHost host) =>
        (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(40, 30), "kari.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;

    private static JsonObject Request(JsonArray steps) => new()
    {
        ["plan"] = new JsonObject { ["version"] = 1, ["namespace"] = Namespace, ["changeset"] = new JsonObject { ["title"] = "Portraits" }, ["steps"] = steps },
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
}
