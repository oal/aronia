using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.PackageModel;
using Aronia.Hosting;
using Aronia.Schema;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Content types from packages change between versions like a site's own model (docs/spec/04-schema.md#schema-migrations):
/// renaming, retiring and removing a field is an ordinary schema plan, and removing a package whose content is stored is
/// refused as removing the site's own type is. Each test starts on the manifest of one version of the test package and
/// moves to another, on whichever storage the suite runs on.
/// </summary>
public sealed class PackageUpdateTests
{
    private sealed class VersionedPackageModel : IContentModel
    {
        private static readonly AsyncLocal<ContentModel?> Current = new();

        public static ContentModel Model => Current.Value ?? PackageSiteModel.Model;

        public static void Use(Action<JsonObject> edit)
        {
            var manifest = JsonNode.Parse(PackageSiteModel.Model.ManifestJson)!.AsObject();
            edit(manifest);
            Current.Value = Build(manifest, keepTypes: null, keepObjects: null);
        }

        public static void UseWithoutPackage()
        {
            var manifest = JsonNode.Parse(PackageSiteModel.Model.ManifestJson)!.AsObject();
            WithoutPackage(manifest);
            Current.Value = Build(manifest, keepTypes: keys => keys == "surveyNote", keepObjects: _ => false);
        }

        public static void UsePackage()
        {
            Current.Value = null;
        }

        public static void UseWithoutTextComponent()
        {
            var manifest = JsonNode.Parse(PackageSiteModel.Model.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            types.Remove(types.Single(t => (string?)t!["key"] == "surveyText")!);
            var inputs = Type(manifest, "surveyForm")["fields"]!.AsArray().Single(f => (string?)f!["key"] == "inputs")!;
            inputs["components"] = new JsonArray("surveyNote");
            var iface = manifest["interfaces"]!.AsArray().Single(i => (string?)i!["name"] == "ISurveyInput")!;
            iface["types"] = new JsonArray("surveyNote");
            if (manifest["labels"] is JsonObject labels)
            {
                foreach (var language in labels.ToList())
                {
                    var map = language.Value!.AsObject();
                    foreach (var key in map.Select(p => p.Key).Where(k => k.StartsWith("surveyText", StringComparison.Ordinal)).ToList())
                    {
                        map.Remove(key);
                    }
                }
            }
            Current.Value = Build(manifest, keepTypes: null, keepObjects: null);
        }

        private static ContentModel Build(JsonObject manifest, Func<string, bool>? keepTypes, Func<string, bool>? keepObjects)
        {
            manifest.Remove("hash");
            var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
            manifest["hash"] = hash;
            var types = PackageSiteModel.Model.Types.Where(t => keepTypes is null || keepTypes(t.Key)).ToList();
            var objects = PackageSiteModel.Model.PackageObjects.Where(o => keepObjects is null || keepObjects(o.ClrType.Name)).ToList();
            return new ContentModel(manifest.ToJsonString(), hash, types, PackageSiteModel.Model.Sites, objects);
        }

        private static void WithoutPackage(JsonObject manifest)
        {
            static bool IsPackage(JsonNode? type) => (string?)type!["key"] is "surveyForm" or "surveyText";
            var types = manifest["types"]!.AsArray();
            foreach (var type in types.Where(IsPackage).ToList())
            {
                types.Remove(type);
            }
            manifest["objects"] = new JsonArray();
            manifest["enums"] = new JsonArray();
            manifest["interfaces"] = new JsonArray();
            manifest.Remove("labels");
        }
    }

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<VersionedPackageModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

    private static JsonObject Type(JsonObject manifest, string key) =>
        (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == key)!;

    private static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static async Task PretendAppliedAsync(AroniaTestHost host, JsonObject manifest)
    {
        manifest["hash"] = "sha256:older";
        ContentSchema.Parse(manifest.ToJsonString());
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
    }

    private static async Task<JsonObject> CreateSurveyAsync(AroniaTestHost host, JsonObject? fields = null)
    {
        var reply = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "surveyForm",
            ["site"] = "main",
            ["fields"] = fields ?? new JsonObject { ["name"] = "Survey" },
        })).Expect(HttpStatusCode.Created);
        return reply.Json;
    }

    private static async Task<JsonObject> PlanAsync(AroniaTestHost host) =>
        (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!.AsObject();

    [Fact]
    public async Task A_package_version_renaming_a_field_plans_a_rename_and_keeps_the_values()
    {
        VersionedPackageModel.Use(m =>
        {
            var hint = Field(m, "surveyForm", "hint");
            hint["key"] = "message";
            hint["renamedFrom"] = new JsonArray("hint");
        });
        await using var host = await StartAsync();
        var created = await CreateSurveyAsync(host, new JsonObject { ["name"] = "Survey", ["message"] = "Say it plainly" });
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        var old = JsonNode.Parse(PackageSiteModel.Model.ManifestJson)!.AsObject();
        await PretendAppliedAsync(host, old);
        foreach (var table in new[] { "versions", "drafts" })
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.{table} SET data = (data - 'message') || jsonb_build_object('hint', data -> 'message') WHERE entry_id = $1::uuid AND data ? 'message'", id);
        }
        foreach (var table in new[] { "published_documents", "draft_documents" })
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.{table} SET doc = jsonb_set(doc, '{{fields}}', ((doc -> 'fields') - 'message') || jsonb_build_object('hint', doc -> 'fields' -> 'message')) WHERE entry_id = $1::uuid AND doc -> 'fields' ? 'message'", id);
        }
        var plan = await PlanAsync(host);
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "rename" && (string?)s!["field"] == "message")!;
        Assert.Equal("hint", (string?)step["from"]);
        Assert.True((bool)step["consumerSafe"]!);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal("Say it plainly", (string?)(await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["fields"]!["message"]);
        Assert.Equal("Say it plainly", (string?)(await host.Query.GetJson($"entries/{id}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!["message"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND data ? 'hint'", id));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en' AND doc -> 'fields' ? 'message' AND NOT doc -> 'fields' ? 'hint'", id));
    }

    [Fact]
    public async Task A_package_version_retiring_a_field_plans_a_retire_and_keeps_it_read_only()
    {
        VersionedPackageModel.Use(m => Field(m, "surveyForm", "rounds")["retired"] = true);
        await using var host = await StartAsync();
        var created = await CreateSurveyAsync(host);
        var id = (string)created["entry"]!["id"]!;
        var old = JsonNode.Parse(PackageSiteModel.Model.ManifestJson)!.AsObject();
        await PretendAppliedAsync(host, old);
        await Database.ExecuteAsync(host,
            $"UPDATE aronia.drafts SET data = data || '{{\"rounds\":5}}', changed_fields = {TestDb.Either("array_append(changed_fields, 'rounds')", "json_insert(changed_fields, '$[#]', 'rounds')")} WHERE entry_id = $1::uuid", id);
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"rounds\":5}' WHERE entry_id = $1::uuid", id);

        var plan = await PlanAsync(host);
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "retire" && (string?)s!["field"] == "rounds")!;
        Assert.DoesNotContain(plan["steps"]!.AsArray(), s => (string?)s!["kind"] == "retire" && (string?)s!["field"] == "rounds" && (bool?)s!["destructive"] == true);
        Assert.True((bool)step["consumerSafe"]!);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Expect(HttpStatusCode.OK);

        Assert.Equal(5, (int)(await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["fields"]!["rounds"]!);
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["rounds"] = 7 } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
    }

    [Fact]
    public async Task A_package_version_removing_a_field_plans_a_destructive_prune()
    {
        VersionedPackageModel.Use(m =>
        {
            var fields = Type(m, "surveyForm")["fields"]!.AsArray();
            fields.Remove(fields.Single(f => (string?)f!["key"] == "hint")!);
        });
        await using var host = await StartAsync();
        var reply = await CreateSurveyAsync(host);
        var id = (string)reply["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var old = JsonNode.Parse(PackageSiteModel.Model.ManifestJson)!.AsObject();
        await PretendAppliedAsync(host, old);
        await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"hint\":\"Old\"}' WHERE entry_id = $1::uuid", id);
        await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET data = data || '{\"hint\":\"Old\"}' WHERE entry_id = $1::uuid", id);
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,hint}', '\"Old\"') WHERE entry_id = $1::uuid", id);

        var plan = await PlanAsync(host);
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "prune" && (string?)s!["field"] == "hint")!;
        Assert.True((bool)step["destructive"]!);
        Assert.False((bool)step["consumerSafe"]!);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND data ? 'hint'", id));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND doc -> 'fields' ? 'hint'", id));
    }

    [Fact]
    public async Task Leaving_out_a_component_type_with_stored_content_is_planned_as_removing_it()
    {
        VersionedPackageModel.UseWithoutTextComponent();
        await using var host = await StartAsync();
        var created = await CreateSurveyAsync(host, new JsonObject
        {
            ["name"] = "Survey",
            ["inputs"] = new JsonArray(new JsonObject { ["type"] = "surveyNote", ["key"] = "a", ["fields"] = new JsonObject { ["text"] = "Note" } }),
        });
        var id = (string)created["entry"]!["id"]!;
        var old = JsonNode.Parse(PackageSiteModel.Model.ManifestJson)!.AsObject();
        await PretendAppliedAsync(host, old);
        await Database.ExecuteAsync(host,
            "UPDATE aronia.drafts SET data = jsonb_set(data, '{inputs}', '[{\"type\":\"surveyText\",\"key\":\"a\",\"fields\":{\"prompt\":\"P\"}}]') WHERE entry_id = $1::uuid", id);
        var plan = await PlanAsync(host);
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "prune" && (string?)s!["type"] == "surveyText" && s["field"] is null)!;
        Assert.False((bool)step["consumerSafe"]!);
        Assert.StartsWith("Remove type 'surveyText'", (string?)step["description"], StringComparison.Ordinal);
        Assert.True((bool)plan["canApply"]!);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Removing_a_package_with_content_stored_is_refused()
    {
        VersionedPackageModel.UsePackage();
        var host = await StartAsync();
        try
        {
            var created = await CreateSurveyAsync(host);
            var id = (string)created["entry"]!["id"]!;
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

            VersionedPackageModel.UseWithoutPackage();
            var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => host.RestartAsync());
            Assert.Contains("surveyForm", refused.Message, StringComparison.Ordinal);
            Assert.Contains("still has entries", refused.Message, StringComparison.Ordinal);
            await host.DisposeAsync();
        }
        finally
        {
            VersionedPackageModel.UsePackage();
        }
    }

    [Fact]
    public async Task Removing_a_package_without_content_stored_plans_its_types_away()
    {
        VersionedPackageModel.UsePackage();
        var host = await StartAsync();
        try
        {
            VersionedPackageModel.UseWithoutPackage();
            var next = await host.RestartAsync();
            await host.DisposeAsync();
            await using var removed = next;
            var schema = (await removed.Authoring.GetJson("schema")).Expect(HttpStatusCode.OK).Json;
            Assert.DoesNotContain(schema["manifest"]!["types"]!.AsArray(), t => (string?)t!["key"] is "surveyForm" or "surveyText");
            Assert.Contains(schema["manifest"]!["types"]!.AsArray(), t => (string?)t!["key"] == "surveyNote");
        }
        finally
        {
            VersionedPackageModel.UsePackage();
        }
    }


    [Fact]
    public async Task An_entry_stays_served_in_a_site_its_type_is_no_longer_allowed_in()
    {
        VersionedPackageModel.Use(m => Type(m, "surveyForm")["allowedSites"] = new JsonArray("main", "docs"));
        var host = await StartAsync();
        await using var _ = host;
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "surveyForm",
            ["site"] = "docs",
            ["fields"] = new JsonObject { ["name"] = "Docs survey" },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        VersionedPackageModel.Use(m => Type(m, "surveyForm")["allowedSites"] = new JsonArray("main"));
        var next = await host.RestartAsync();
        await host.DisposeAsync();
        await using var restarted = next;

        var served = (await restarted.Query.GetJson($"entries/{id}?site=docs")).Expect(HttpStatusCode.OK);
        Assert.Equal("Docs survey", (string?)served.Json["fields"]!["name"]);

        var refused = (await restarted.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "surveyForm",
            ["site"] = "docs",
            ["fields"] = new JsonObject { ["name"] = "Another" },
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("'surveyForm' entries belong to the site 'main', not 'docs'.", (string?)refused["detail"]);
    }
}
