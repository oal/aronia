using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Webhooks;
using static Aronia.IntegrationTests.RunningHostTests;

namespace Aronia.IntegrationTests;

/// <summary>
/// A host on an older model goes by both models' rules for a field (docs/spec/02-architecture.md#hosts-on-an-older-model):
/// <c>[PersonalData]</c> in either, the permission of each, and the minimum visibility of types only the newer one has. It
/// ran when the newer model was applied, or started beside it.
/// </summary>
public sealed class OlderHostFieldRuleTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "hooks",
            ["Aronia:Access:Roles:hooks:0"] = "content.read",
            ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
            ["Aronia:Access:Roles:hooks:2"] = "SeoPermission",
        });

    /// <summary>The host on the older model once the newer one is applied: the one that ran, or another that starts now.</summary>
    private static async Task<AroniaTestHost> OlderAsync(AroniaTestHost running, bool starting)
    {
        var host = starting ? await running.StartReplicaAsync() : running;
        await FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);
        return host;
    }

    private static Actor Withholding(AroniaTestHost host) =>
        Actor.ForUser(Kari, host.Services.GetRequiredService<AccessOptions>(), ["content:read", "content:write"], Actor.AssistantClient) with
        {
            Agent = true, Assistant = true, WithholdsPersonalData = true,
        };

    private static Task<T> AsAsync<T>(AroniaTestHost host, Actor actor, IOperation<T> operation) => host.Executor.ExecuteAsync(operation, new ExecutionOptions(actor), Ct);

    private static void Personal(JsonObject manifest, string key, string? placeholder = null)
    {
        Field(manifest, "author", key)["personalData"] = true;
        if (placeholder is not null)
        {
            Field(manifest, "author", key)["personalDataPlaceholder"] = placeholder;
        }
    }

    private static void Add(JsonObject manifest, string type, string from, string key, string rule, JsonNode value)
    {
        var added = (JsonObject)Field(manifest, type, from).DeepClone();
        added["key"] = key;
        added[rule] = value;
        Fields(manifest, type).Add((JsonNode)added);
    }

    private static async Task<string> AuthorAsync(AroniaTestHost host)
    {
        var id = (await host.ExecuteAsync(new CreateEntry
        {
            Type = "author", Target = "shared",
            Fields = new JsonObject { ["name"] = "Kari", ["bio"] = "Her bio", ["email"] = "Her email", ["handle"] = "Her handle", ["internalNote"] = "Her note" },
        })).Entry.Id;
        await host.PublishAsync(id);
        return id.ToString();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_field_is_personal_data_when_either_model_says_so(bool starting)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var first = await StartAsync();
        var id = await AuthorAsync(first);
        var author = new EntryRef(Guid.Parse(id));
        var before = await AsAsync(first, Withholding(first), new GetEntry { Entry = author, Locale = "en" });
        Assert.Equal(["email", "emailLine"], before.Withheld);

        // Nothing else changes between the models, for a first one; a rename comes with the rule in the next.
        await using var newer = await Versioned.StartAsync(first, "sha256:newer", m => Personal(m, "handle", "handle-{hash}"));
        Assert.Equal("sha256:newer", newer.Services.GetRequiredService<SchemaRegistry>().AppliedHash);
        await FollowAsync(first);
        Assert.Equal(["email", "emailLine", "handle"], (await AsAsync(first, Withholding(first), new GetEntry { Entry = author, Locale = "en" })).Withheld!.Order());

        await using var next = await Versioned.StartAsync(first, "sha256:next", m =>
        {
            Personal(m, "handle", "handle-{hash}");
            Field(m, "author", "email").Remove("personalData");
            Rename(m, "author", "bio", "about");
            Field(m, "author", "about")["personalData"] = true;
            Add(m, "author", "handle", "phone", "personalData", true);
        });
        var host = await OlderAsync(first, starting);
        try
        {
            Assert.Equal(HttpStatusCode.OK, await HealthAsync(host, "ready"));
            var actor = Withholding(host);
            var read = await AsAsync(host, actor, new GetEntry { Entry = author, Locale = "en" });
            Assert.Equal(["bio", "email", "emailLine", "handle"], read.Withheld!.Order());
            Assert.Equal("Her note", (string?)read.Fields["internalNote"]);
            Assert.DoesNotContain("Her bio", read.Fields.ToJsonString(), StringComparison.Ordinal);
            var versions = await AsAsync(host, actor, new ListVersions { Entry = author, Kind = "published" });
            foreach (var version in versions.Items)
            {
                var held = await AsAsync(host, actor, new GetVersion { Entry = author, Version = version.Id });
                Assert.Equal(version.Locale is null ? ["email", "handle"] : ["bio"], held.Withheld!.Order());
            }
            // Other readers get what they did.
            var person = await host.ExecuteAsync(new GetEntry { Entry = author, Locale = "en" });
            Assert.Null(person.Withheld);
            Assert.Equal(("Her bio", "Her handle"), ((string?)person.Fields["bio"], (string?)person.Fields["handle"]));

            // A write's result, and markers of conflicts, one of a field only the newer model has among them.
            var changeset = (await AsAsync(host, actor, new CreateChangeset { Title = "New handle" })).Id;
            var written = await AsAsync(host, actor, new UpdateEntry { Entry = author, Changeset = changeset, Set = new JsonObject { ["handle"] = "Another", ["internalNote"] = "Short" } });
            var change = written.Changes.Single(c => c.Path == "handle");
            Assert.Equal((true, null, null), (change.Withheld, change.Before, change.After));
            Assert.Equal(["handle"], written.Undo!.Withheld);
            await next.ExecuteAsync(new UpdateEntry { Entry = author, Changeset = changeset, Set = new JsonObject { ["phone"] = "Mine" } });
            await next.ExecuteAsync(new UpdateEntry { Entry = author, Target = "shared", Set = new JsonObject { ["phone"] = "Theirs", ["handle"] = "Theirs" } });
            await next.PublishAsync(author.Id);
            var markers = (await AsAsync(host, actor, new GetEntry { Entry = author, Changeset = changeset })).Sys.Conflicts!;
            Assert.Equal(["handle", "phone"], markers.Select(m => (string)m!["field"]!).Order());
            Assert.All(markers, m => Assert.Equal((true, null, null), ((bool)m!["withheld"]!, m["theirs"], m["mine"])));

            // Sync's scrubbing: the applied model's placeholder, where it declares one.
            async Task<SyncItem> ItemAsync(AroniaTestHost on, bool scrub) => (await on.ExecuteAsync(new GetSyncChanges { Entries = id, Scrub = scrub })).Items.Single();
            var scrubbed = await ItemAsync(host, true);
            Assert.Null(scrubbed.Variants!["en"]["bio"]);
            Assert.Null(scrubbed.Invariant!["email"]);
            Assert.Matches("^handle-[0-9a-f]{8}$", (string)scrubbed.Invariant["handle"]!);
            Assert.Equal((string?)(await ItemAsync(next, true)).Invariant!["handle"], (string?)scrubbed.Invariant["handle"]);
            Assert.Equal("Short", (string?)(await AsAsync(host, actor, new GetEntry { Entry = author, Changeset = changeset })).Fields["internalNote"]);
            Assert.Equal("Her bio", (string?)(await ItemAsync(host, false)).Variants!["en"]["bio"]);

            // The host on the applied model goes by that alone.
            Assert.Equal(["about", "emailLine", "handle", "phone"], (await AsAsync(next, Withholding(next), new GetEntry { Entry = author, Locale = "en" })).Withheld!.Order());
        }
        finally
        {
            if (starting)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_field_takes_the_permission_of_each_model()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        async Task<string[]> ReadOnlyAsync(string user)
        {
            var access = await AsAsync(host, Actor.ForUser(user, host.Services.GetRequiredService<AccessOptions>(), ["content:read", "content:write"]), new GetMyAccess());
            return [.. access.Sites.First().Types.Single(t => t.Type == "article").ReadOnlyFields.Order()];
        }
        Assert.Equal(["seo"], await ReadOnlyAsync(Kari));
        Assert.Empty(await ReadOnlyAsync(Ola));
        await using var newer = await Versioned.StartAsync(host, "sha256:newer", m =>
        {
            Rename(m, "article", "summary", "lead");
            Field(m, "article", "lead")["requiresPermission"] = "SeoPermission";
            Field(m, "article", "seo")["requiresPermission"] = "OtherPermission";
            Field(m, "article", "body")["requiresPermission"] = "OtherPermission";
        });
        await FollowAsync(host);
        Assert.Equal(["body", "seo", "summary"], await ReadOnlyAsync(Kari));
        Assert.Equal(["body", "seo"], await ReadOnlyAsync(Ola));
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOutdated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stored_delivery_is_shown_by_both_models(bool starting)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var first = await StartAsync();
        await using var newer = await Versioned.StartAsync(first, "sha256:newer", m => Add(m, "author", "handle", "phone", "requiresPermission", "OtherPermission"));
        var webhook = (string)(await newer.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "Authors", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"), ["include"] = "document",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var id = (await newer.ExecuteAsync(new CreateEntry { Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari", ["phone"] = "Her phone" } })).Entry.Id;
        await newer.PublishAsync(id);
        var host = await OlderAsync(first, starting);
        try
        {
            async Task<List<JsonNode?>> BodiesAsync(HttpClient client) =>
                [.. (await client.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                    .Select(d => d!["payload"]!["data"]!["document"]?["body"]?["fields"]).Where(f => f is not null)];
            for (var i = 0; i < 200 && (await BodiesAsync(newer.Authoring)).Count == 0; i++)
            {
                await newer.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
                await Task.Delay(25, Ct);
            }
            foreach (var on in new[] { newer, host })
            {
                Assert.All(await BodiesAsync(on.Authoring), f => Assert.Equal("Her phone", (string?)f!["phone"]));
                var viewer = on.CreateAuthoringClient(await on.Services.IssueUserTokenAsync(Ola, Ola, ["admin"], Ct));
                var bodies = await BodiesAsync(viewer);
                Assert.NotEmpty(bodies);
                Assert.All(bodies, f => Assert.Equal((true, false), (f!.AsObject().ContainsKey("name"), f.AsObject().ContainsKey("phone"))));
            }
        }
        finally
        {
            if (starting)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Pages_of_a_type_only_the_newer_model_has_keep_its_minimum_visibility()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        await using var newer = await Versioned.StartAsync(host, "sha256:newer", m =>
        {
            var type = (JsonObject)SchemaPlanTests.Type(m, "landingPage").DeepClone();
            type["key"] = "lounge";
            type["visibility"] = new JsonArray("members");
            type.Remove("renamedFrom");
            m["types"]!.AsArray().Add((JsonNode)type);
        });
        var top = await Entries.CreateAndPublishAsync(newer, Entries.LandingPage("home", site: "main"));
        var section = await Entries.CreateAndPublishAsync(newer, Entries.LandingPage("section", site: "main", parent: top));
        var lounge = Entries.LandingPage("lounge", site: "main", parent: section);
        lounge["type"] = "lounge";
        var page = await Entries.CreateAndPublishAsync(newer, lounge);
        await FollowAsync(host);

        Task<string?> VisibilityAsync() => Database.ScalarTextAsync(newer, "SELECT effective_visibility FROM aronia.entries WHERE id = $1", Guid.Parse(page));
        Assert.Equal("members", await VisibilityAsync());
        foreach (var (own, expected) in new[] { ("staff", "members&staff"), ("public", "members") })
        {
            (await host.Authoring.PostConfirmed($"entries/{section}/visibility", new JsonObject { ["visibility"] = new JsonArray(own) })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostConfirmed($"entries/{section}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
            Assert.Equal(expected, await VisibilityAsync());
        }
    }
}
