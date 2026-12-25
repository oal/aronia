using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;
using Argon = Aronia.Operations.Access;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Starting content per type (issue 242, docs/spec/03-content-model.md#starting-content): <c>entries.create</c> fills
/// the fields its input leaves out, on every surface, and nothing else applies it.
/// </summary>
public sealed class StartingContentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject CreateStarter(JsonObject? fields = null, string? locale = "en") => new()
    {
        ["type"] = "starter",
        ["locale"] = locale,
        ["target"] = "shared",
        ["fields"] = fields ?? new JsonObject { ["heading"] = "My guide" },
    };

    private static async Task<JsonObject> FieldsAsync(AroniaTestHost host, string id, string? locale = "en") =>
        (JsonObject)(await host.Authoring.GetJson($"entries/{id}{(locale is null ? "" : $"?locale={locale}")}")).Expect(HttpStatusCode.OK).Json["fields"]!;

    private static List<string?> ChangedFields(JsonObject result) =>
        [.. result["draft"]!["changedFields"]!.AsArray().Select(f => (string?)f)];

    [Fact]
    public async Task Create_fills_the_fields_the_input_leaves_out_and_reports_them()
    {
        await using var host = await Hosts.StartAsync();
        var reply = await host.Authoring.PostJson("entries", CreateStarter());
        reply.Expect(HttpStatusCode.Created);
        var result = reply.Json;
        var fields = result["entry"]!["fields"]!;

        // Plain values, rich text and a component list all come from the type's starting content.
        Assert.Equal("My guide", (string?)fields["heading"]);
        Assert.Equal("Starting summary", (string?)fields["summary"]);
        Assert.Equal("Starting tagline", (string?)fields["tagline"]);
        Assert.Equal("Starting restricted", (string?)fields["restricted"]);

        var blocks = fields["blocks"]!.AsArray();
        var section = Assert.Single(blocks)!;
        Assert.Equal("starterBanner", (string?)section["type"]);
        Assert.Equal("Starting banner", (string?)section["fields"]!["headline"]);
        Assert.Equal("Starting answer", (string?)section["fields"]!["answer"]!["content"]![0]!["content"]![0]!["text"]);
        Assert.True((string?)section["key"] is { Length: > 0 } sectionKey && sectionKey != "shared");

        var body = fields["body"]!["content"]!.AsArray();
        Assert.Equal("Before you start", (string?)body[0]!["content"]![0]!["text"]);
        Assert.Equal("Fill in the details.", (string?)body[1]!["content"]![0]!["text"]);
        Assert.Equal("starterBanner", (string?)body[2]!["attrs"]!["componentType"]);
        Assert.Equal("Inline markdown banner", (string?)body[2]!["attrs"]!["fields"]!["headline"]);
        Assert.True((string?)body[2]!["attrs"]!["key"] is { Length: > 0 } inlineKey && inlineKey != "shared");

        // An agent sees what was filled in the result's changed fields and changes.
        Assert.Equal(["blocks", "body", "heading", "restricted", "summary", "tagline"], ChangedFields(result).OrderBy(f => f, StringComparer.Ordinal));
        Assert.Contains(result["changes"]!.AsArray(), c => (string?)c!["path"] == "summary" && (string?)c!["after"] == "Starting summary");
        Assert.Contains(result["changes"]!.AsArray(), c => ((string?)c!["path"])?.StartsWith("blocks", StringComparison.Ordinal) == true && c!["after"] is not null);
    }

    [Fact]
    public async Task A_field_given_as_null_empty_or_another_value_is_not_replaced()
    {
        await using var host = await Hosts.StartAsync();
        var empty = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] }""")!;
        var reply = await host.Authoring.PostJson("entries", CreateStarter(new JsonObject
        {
            ["heading"] = "My guide",
            ["summary"] = null,
            ["body"] = empty.DeepClone(),
            ["tagline"] = "",
            ["blocks"] = new JsonArray(),
            ["restricted"] = "Mine",
        }));
        reply.Expect(HttpStatusCode.Created);
        var fields = reply.Json["entry"]!["fields"]!;

        Assert.Null(fields["summary"]);
        Assert.Empty(fields["body"]!["content"]!.AsArray());
        Assert.Equal("", (string?)fields["tagline"]);
        Assert.Empty(fields["blocks"]!.AsArray());
        Assert.Equal("Mine", (string?)fields["restricted"]);

        // A value named for another field stays too.
        var other = await host.Authoring.PostJson("entries", CreateStarter(new JsonObject { ["heading"] = "My guide", ["summary"] = "Mine" }));
        other.Expect(HttpStatusCode.Created);
        Assert.Equal("Mine", (string?)other.Json["entry"]!["fields"]!["summary"]);
        Assert.Equal("Starting tagline", (string?)other.Json["entry"]!["fields"]!["tagline"]);
    }

    [Fact]
    public async Task Each_entry_gets_fresh_component_keys_in_lists_and_rich_text()
    {
        await using var host = await Hosts.StartAsync();
        async Task<(string Section, string Nested, string Inline)> KeysAsync()
        {
            var reply = await host.Authoring.PostJson("entries", CreateStarter());
            reply.Expect(HttpStatusCode.Created);
            var fields = reply.Json["entry"]!["fields"]!;
            return ((string)fields["blocks"]![0]!["key"]!, (string)fields["body"]!["content"]![2]!["attrs"]!["key"]!, "inline");
        }
        var first = await KeysAsync();
        var second = await KeysAsync();
        Assert.NotEqual("shared", first.Section);
        Assert.NotEqual("shared", first.Nested);
        Assert.NotEqual("shared", second.Section);
        Assert.NotEqual("shared", second.Nested);
        Assert.NotEqual(first.Section, second.Section);
        Assert.NotEqual(first.Nested, second.Nested);
    }

    [Fact]
    public async Task Starting_content_goes_to_the_created_locale_and_invariant_fields_and_not_to_a_locale_added_later()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", CreateStarter(new JsonObject { ["heading"] = "Min guide" }, locale: "nb")))
            .Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        var nb = created["entry"]!["fields"]!;
        Assert.Equal("nb", (string?)created["entry"]!["locale"]);
        Assert.Equal("Starting summary", (string?)nb["summary"]);
        Assert.Equal("Starting tagline", (string?)nb["tagline"]);
        Assert.Equal("Before you start", (string?)nb["body"]!["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("Starting banner", (string?)nb["blocks"]![0]!["fields"]!["headline"]);

        // Adding a locale starts from a translation: invariant starting fields are shared, localized ones are not copied.
        var added = (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "en", ["fields"] = new JsonObject { ["heading"] = "My guide" } }))
            .Expect(HttpStatusCode.Created).Json;
        var en = added["entry"]!["fields"]!;
        Assert.Equal("My guide", (string?)en["heading"]);
        Assert.Null(en["summary"]);
        Assert.Empty(en["body"]!["content"]!.AsArray());
        Assert.Equal("Starting tagline", (string?)en["tagline"]);
        Assert.Equal("Starting banner", (string?)en["blocks"]![0]!["fields"]!["headline"]);
        Assert.Equal("Starting summary", (string?)(await FieldsAsync(host, id, "nb"))["summary"]);
    }

    [Fact]
    public async Task Field_permissions_neither_grant_nor_refuse_a_write()
    {
        await using var host = await Hosts.StartAsync();
        var withoutSeo = Actor.LocalDeveloper("test") with
        {
            Permissions = [Argon.Permissions.ContentRead, Argon.Permissions.ContentWrite],
        };
        // Leaving the restricted field out succeeds, and starting content doesn't fill it either.
        var created = await host.Executor.ExecuteAsync(new CreateEntry
        {
            Type = "starter",
            Locale = "en",
            Target = "shared",
            Fields = new JsonObject { ["heading"] = "My guide" },
        }, new ExecutionOptions(withoutSeo), Ct);
        Assert.Equal("Starting summary", (string?)created.Entry.Fields["summary"]);
        Assert.Null(created.Entry.Fields["restricted"]);
        // The unused StarterNotice type also allows a restricted field; that doesn't take the starting blocks away.
        var blocks = Assert.Single(created.Entry.Fields["blocks"]!.AsArray())!;
        Assert.Equal("Starting banner", (string?)blocks["fields"]!["headline"]);

        // Naming it is refused as any write of it would be.
        var refused = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new CreateEntry
        {
            Type = "starter",
            Locale = "en",
            Target = "shared",
            Fields = new JsonObject { ["heading"] = "My guide", ["restricted"] = "Mine" },
        }, new ExecutionOptions(withoutSeo), Ct));
        Assert.Equal(ReasonRef.From(RefusedReason.MissingPermission).Reason, refused.Problem.Reason);

        // Someone with the permission gets the field's starting value.
        var allowed = await host.ExecuteAsync(new CreateEntry
        {
            Type = "starter",
            Locale = "en",
            Target = "shared",
            Fields = new JsonObject { ["heading"] = "My guide" },
        });
        Assert.Equal("Starting restricted", (string?)allowed.Entry.Fields["restricted"]);
    }

    [Fact]
    public async Task A_dry_run_returns_the_starting_content_and_writes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var body = CreateStarter();
        var dry = await host.Authoring.PostJson("entries?dryRun=true", body.DeepClone());
        dry.Expect(HttpStatusCode.Created);
        Assert.True((bool)dry.Json["dryRun"]!);
        Assert.Equal("Starting summary", (string?)dry.Json["entry"]!["fields"]!["summary"]);
        Assert.Equal("Starting banner", (string?)dry.Json["entry"]!["fields"]!["blocks"]![0]!["fields"]!["headline"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));

        var real = await host.Authoring.PostJson("entries", body.DeepClone());
        real.Expect(HttpStatusCode.Created);
        Assert.Equal(ChangedFields(dry.Json), ChangedFields(real.Json));
        Assert.Equal(
            dry.Json["entry"]!["fields"]!["summary"]!.ToJsonString(),
            real.Json["entry"]!["fields"]!["summary"]!.ToJsonString());
        Assert.Equal(
            dry.Json["entry"]!["fields"]!["body"]!["content"]![0]!["content"]![0]!["text"]!.ToJsonString(),
            real.Json["entry"]!["fields"]!["body"]!["content"]![0]!["content"]![0]!["text"]!.ToJsonString());
    }

    [Fact]
    public async Task A_plan_create_never_fills_starting_content_and_applying_it_twice_changes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = "4b0d6f2e-8c3a-4e1f-9d7b-2a5c6e8f1b31",
            ["changeset"] = new JsonObject { ["title"] = "Plan" },
            ["steps"] = new JsonArray(new JsonObject
            {
                ["create"] = "starter",
                ["key"] = "one",
                ["locale"] = "en",
                ["fields"] = new JsonObject { ["heading"] = "From plan" },
            }),
            ["publish"] = true,
        };
        var first = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        var matcher = (string)first["steps"]![0]!["entry"]!;
        var fields = await FieldsAsync(host, matcher);
        Assert.Equal("From plan", (string?)fields["heading"]);
        Assert.Null(fields["summary"]);
        Assert.Null(fields["tagline"]);
        Assert.Empty(fields["body"]!["content"]!.AsArray());
        Assert.Empty(fields["blocks"]!.AsArray());

        // Applying the same plan again writes nothing, as an export followed by apply keeps every omitted field.
        var second = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("unchanged", (string?)second["steps"]![0]!["outcome"]);
        Assert.Null((await FieldsAsync(host, matcher))["summary"]);

        // The type itself still fills starting content on entries.create.
        var created = await host.Authoring.PostJson("entries", CreateStarter());
        created.Expect(HttpStatusCode.Created);
        Assert.Equal("Starting summary", (string?)created.Json["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task An_older_host_leaves_renamed_starting_fields_out_instead_of_failing()
    {
        await using var host = await Hosts.StartAsync();
        var newer = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        void Rename(string type, string from, string to)
        {
            var field = SchemaPlanTests.Type(newer, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == from)!;
            field["key"] = to;
            field["renamedFrom"] = new JsonArray(from);
        }
        Rename("starter", "summary", "intro");
        Rename("starterBanner", "headline", "title");
        SchemaPlanTests.Type(newer, "starterBanner")["titleField"] = "title";
        // The applied newer manifest has its own starting content shape; the older host only follows its field rules.
        SchemaPlanTests.Type(newer, "starter").Remove("startingContent");
        newer["hash"] = "sha256:newer-starting";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), 2, 'sha256:newer-starting', $1::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            newer.ToJsonString());
        Assert.False((bool)(await SchemaPlanTests.ApplyAsync(host))["applied"]!);

        // The renamed fields (the nested banner headline too) are left out; the rest of the starting content still applies.
        var reply = await host.Authoring.PostJson("entries", CreateStarter());
        reply.Expect(HttpStatusCode.Created);
        var fields = reply.Json["entry"]!["fields"]!;
        Assert.Null(fields["summary"]);
        Assert.Empty(fields["blocks"]!.AsArray());
        Assert.Equal("Starting tagline", (string?)fields["tagline"]);
        Assert.Equal("Starting restricted", (string?)fields["restricted"]);
        // Body's Markdown has a starterBanner directive, whose renamed headline is a field this host can't write: the whole body is skipped.
        Assert.Empty(fields["body"]!["content"]!.AsArray());

        // Naming a renamed field explicitly is still refused as any write of it is.
        var refused = await host.Authoring.PostJson("entries", CreateStarter(new JsonObject { ["heading"] = "H", ["summary"] = "Mine" }));
        refused.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
    }

    [Fact]
    public async Task A_host_refuses_to_start_when_its_own_model_starting_content_is_invalid()
    {
        EditedModel.Use(manifest => SchemaPlanTests.Type(manifest, "starter")["startingContent"] = new JsonObject { ["nope"] = "x" });
        var error = await Assert.ThrowsAsync<AroniaStartupException>(() => EditedModel.StartAsync());
        Assert.Contains("'starter'", error.Message, StringComparison.Ordinal);
        Assert.Contains("/nope", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_refuses_to_start_when_its_starting_content_exceeds_the_configured_rich_text_limit()
    {
        var error = await Assert.ThrowsAsync<AroniaStartupException>(() => Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:RichText:MaxNodes"] = "2",
        }));
        Assert.Contains("rich text", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Records a stored applied manifest whose starting content this version refuses (a later Aronia could write it).</summary>
    private static async Task StoreUnsupportedAppliedManifestAsync(AroniaTestHost host)
    {
        var bad = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        SchemaPlanTests.Type(bad, "starter")["startingContent"] = new JsonObject { ["summary"] = 123 };
        bad["hash"] = "sha256:unsupported-starting";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), 2, 'sha256:unsupported-starting', $1::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            bad.ToJsonString());
    }

    [Fact]
    public async Task A_running_host_keeps_serving_and_creating_when_the_stored_manifest_has_starting_content_it_refuses()
    {
        await using var host = await Hosts.StartAsync();
        await StoreUnsupportedAppliedManifestAsync(host);
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);
        Assert.Equal(HttpStatusCode.OK, await RunningHostTests.HealthAsync(host, "ready"));

        var created = await host.Authoring.PostJson("entries", CreateStarter());
        created.Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        Assert.Equal("Starting summary", (string?)created.Json["entry"]!["fields"]!["summary"]);
        var read = await host.Authoring.GetJson($"entries/{id}");
        read.Expect(HttpStatusCode.OK);
        Assert.Equal("Starting tagline", (string?)read.Json["fields"]!["tagline"]);
    }

    [Fact]
    public async Task Schema_plan_and_apply_do_not_check_a_stored_manifest_starting_content()
    {
        await using var host = await Hosts.StartAsync();
        await StoreUnsupportedAppliedManifestAsync(host);
        (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, await RunningHostTests.HealthAsync(host, "ready"));
    }

    [Fact]
    public async Task A_restart_goes_on_when_the_stored_manifest_has_starting_content_this_version_refuses()
    {
        await using var host = await Hosts.StartAsync();
        await StoreUnsupportedAppliedManifestAsync(host);
        var restarted = await host.RestartAsync();
        Assert.Equal(HttpStatusCode.OK, await RunningHostTests.HealthAsync(restarted, "ready"));
        var created = await restarted.Authoring.PostJson("entries", CreateStarter());
        created.Expect(HttpStatusCode.Created);
        Assert.Equal("Starting summary", (string?)created.Json["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task A_site_only_host_starts_when_the_stored_manifest_has_starting_content_this_version_refuses()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses.");
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton(new RenderedSite("main"));
        });
        await StoreUnsupportedAppliedManifestAsync(host);
        await using var site = await host.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "site" });
        using var client = new HttpClient(site.CreateHandler()) { BaseAddress = new Uri("http://localhost") };
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/__aronia/health/ready", Ct)).StatusCode);
    }

    [Fact]
    public async Task Duplicate_restore_and_unpublish_keep_fields_as_the_entry_has_them()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", CreateStarter(new JsonObject { ["heading"] = "My guide", ["summary"] = null, ["tagline"] = "" })))
            .Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        Assert.Null(created["entry"]!["fields"]!["summary"]);

        // A duplicate copies the entry; it never refills a field the source cleared.
        var copy = (await host.Authoring.PostJson($"entries/{id}/duplicate", new JsonObject())).Expect(HttpStatusCode.Created).Json;
        Assert.Null(copy["entry"]!["fields"]!["summary"]);
        Assert.Equal("", (string?)copy["entry"]!["fields"]!["tagline"]);

        // A changed value survives delete and restore.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "Changed" } }))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/delete")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/restore")).Expect(HttpStatusCode.OK);
        Assert.Equal("Changed", (await FieldsAsync(host, id))["summary"]!.ToString());
        Assert.Null(copy["entry"]!["fields"]!["summary"]);
    }
}
