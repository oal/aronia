using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// An entry's original publish time (docs/spec/03-content-model.md#original-publish-time, issue 72): content brought in
/// from elsewhere keeps the time it was first published there, which its first publish records as firstPublishedAt and
/// publishedAt. Later publishes record their own moment; a time to come is refused; it needs content.backdate, which
/// <c>*</c> doesn't give; plans upsert it.
/// </summary>
public sealed class OriginalPublishTimeTests
{
    private const string Original = "2019-05-14T08:00:00Z";
    private const string Admin = "ada@example.com";
    private const string Importer = "ivar@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(JsonNode? value) => DateTimeOffset.Parse((string)value!, CultureInfo.InvariantCulture);

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Admin}:Roles:0"] = "admin",
            [$"Aronia:Access:Grants:{Importer}:Roles:0"] = "importer",
            ["Aronia:Access:Roles:importer:0"] = "content.read",
            ["Aronia:Access:Roles:importer:1"] = "content.write",
            ["Aronia:Access:Roles:importer:2"] = "content.publish",
            ["Aronia:Access:Roles:importer:3"] = "content.backdate",
        });

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write", "content:publish"], Ct));

    /// <summary>A landing page under <paramref name="parent"/> (the site's root without one).</summary>
    private static JsonObject Page(string slug, string? publishedAt = Original, string? parent = null)
    {
        var body = Entries.LandingPage(slug, slug, site: "main", parent: parent);
        if (publishedAt is not null)
        {
            body["publishedAt"] = publishedAt;
        }
        return body;
    }

    private static async Task<JsonObject> SysAsync(AroniaTestHost host, string id) =>
        (JsonObject)(await host.Query.GetJson($"entries/{id}?site=main")).Expect(HttpStatusCode.OK).Json["sys"]!;

    [Fact]
    public async Task The_first_publish_records_the_original_time_and_later_publishes_their_own()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Page("home", publishedAt: null));
        var newer = await Entries.CreateAndPublishAsync(host, Page("newer", publishedAt: null, parent: home));
        var imported = await Entries.CreateAsync(host, Page("imported", parent: home));

        // Before it publishes, nothing says it was published.
        var draft = (await host.Authoring.GetJson($"entries/{imported}")).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)draft["sys"]!["firstPublishedAt"]);

        host.Clock.Advance(TimeSpan.FromMinutes(5));
        var publishedNow = host.Clock.GetUtcNow();
        (await host.Authoring.PostJson($"entries/{imported}/publish")).Expect(HttpStatusCode.OK);
        var sys = await SysAsync(host, imported);
        Assert.Equal(DateTimeOffset.Parse(Original, CultureInfo.InvariantCulture), At(sys["publishedAt"]));
        Assert.Equal(DateTimeOffset.Parse(Original, CultureInfo.InvariantCulture), At(sys["firstPublishedAt"]));

        // Listings sort by it: the imported page is older than the one published before it here.
        var listing = (await host.Query.GetJson($"entries?site=main&where[parent]={home}&sort=-publishedAt")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([newer, imported], listing["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList());
        var filtered = (await host.Query.GetJson("entries?site=main&where[publishedAt][lt]=2020-01-01T00:00:00Z")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([imported], filtered["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList());

        // The event log keeps the moment it really published.
        var logged = await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE entry_id = $1::uuid AND type = 'entry.published' AND at >= $2", imported, publishedNow);
        Assert.Equal(1, logged);

        // A later publish records its own moment and keeps the first.
        host.Clock.Advance(TimeSpan.FromHours(1));
        (await host.Authoring.PatchJson($"entries/{imported}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{imported}/publish")).Expect(HttpStatusCode.OK);
        sys = await SysAsync(host, imported);
        Assert.Equal(host.Clock.GetUtcNow(), At(sys["publishedAt"]));
        Assert.Equal(DateTimeOffset.Parse(Original, CultureInfo.InvariantCulture), At(sys["firstPublishedAt"]));
    }

    [Fact]
    public async Task A_time_to_come_is_refused_and_content_backdate_is_named_not_given_by_everything()
    {
        await using var host = await StartAsync();
        var future = host.Clock.GetUtcNow().AddDays(1).ToString("O", CultureInfo.InvariantCulture);
        var refused = (await host.Authoring.PostJson("entries", Page("later", future))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/publishedAt", (string?)refused["errors"]![0]!["pointer"]);

        // An admin (*) may create entries, but not backdate them; a role that names content.backdate may.
        var admin = await ClientAsync(host, Admin);
        (await admin.PostJson("entries", Page("by-admin"))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await admin.PostJson("entries", Page("by-admin", publishedAt: null))).Expect(HttpStatusCode.Created);
        var importer = await ClientAsync(host, Importer);
        var id = (string)(await importer.PostJson("entries", Page("by-importer"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await importer.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(DateTimeOffset.Parse(Original, CultureInfo.InvariantCulture), At((await SysAsync(host, id))["firstPublishedAt"]));
    }

    [Fact]
    public async Task An_entry_created_in_a_changeset_takes_it_when_the_changeset_publishes()
    {
        await using var host = await StartAsync();
        var cs = await Cs.CreateAsync(host, "Import");
        var body = Page("imported");
        body["changeset"] = cs;
        var id = await Entries.CreateAsync(host, body);
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        var sys = await SysAsync(host, id);
        Assert.Equal(DateTimeOffset.Parse(Original, CultureInfo.InvariantCulture), At(sys["publishedAt"]));
        Assert.Equal(DateTimeOffset.Parse(Original, CultureInfo.InvariantCulture), At(sys["firstPublishedAt"]));
    }

    [Fact]
    public async Task A_variant_published_later_records_its_own_first_publish()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var body = Entries.Article("home", "Home", author);
        body["publishedAt"] = Original;
        var id = await Entries.CreateAndPublishAsync(host, body);
        host.Clock.Advance(TimeSpan.FromDays(3));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" } }))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var nb = (JsonObject)(await host.Query.GetJson($"entries/{id}?site=docs&locale=nb")).Expect(HttpStatusCode.OK).Json["sys"]!;
        Assert.Equal(host.Clock.GetUtcNow(), At(nb["firstPublishedAt"]));
        var en = (JsonObject)(await host.Query.GetJson($"entries/{id}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["sys"]!;
        Assert.Equal(DateTimeOffset.Parse(Original, CultureInfo.InvariantCulture), At(en["firstPublishedAt"]));
    }

    [Fact]
    public async Task A_plan_gives_it_on_create_steps_and_applying_it_again_changes_nothing()
    {
        await using var host = await StartAsync();
        JsonObject Plan(string publishedAt, string action = "create") => new()
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1,
                ["namespace"] = "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c",
                ["changeset"] = new JsonObject { ["title"] = "Import" },
                ["publish"] = true,
                ["steps"] = new JsonArray(action == "create"
                    ? new JsonObject
                    {
                        ["create"] = "landingPage", ["key"] = "old", ["site"] = "main", ["publishedAt"] = publishedAt,
                        ["fields"] = new JsonObject { ["slug"] = "old", ["heading"] = "Old", ["publishedOn"] = "2019-05-14" },
                    }
                    : new JsonObject { ["set"] = new JsonObject { ["$key"] = "old" }, ["publishedAt"] = publishedAt, ["fields"] = new JsonObject { ["heading"] = "Old" } }),
            },
        };

        var applied = (await host.Authoring.PostJson("plans/apply", Plan(Original))).Expect(HttpStatusCode.OK).Json;
        var id = (string)applied["steps"]![0]!["entry"]!;
        Assert.Equal(DateTimeOffset.Parse(Original, CultureInfo.InvariantCulture), At((await SysAsync(host, id))["firstPublishedAt"]));

        // The same time again: nothing drifted, so nothing is written (the stored time may carry another offset's form).
        var again = (await host.Authoring.PostJson("plans/apply", Plan("2019-05-14T10:00:00+02:00"))).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)again["changeset"]);
        Assert.Equal("unchanged", (string?)again["steps"]![0]!["outcome"]);

        // Another time for an entry published already is refused, naming the step; publishedAt on a set step too.
        var other = (await host.Authoring.PostJson("plans/apply", Plan("2018-01-01T00:00:00Z"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/steps/0/publishedAt", (string?)other["errors"]![0]!["pointer"]);
        (await host.Authoring.PostJson("plans/apply", Plan(Original, "set"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // A time finer than the database keeps (microseconds) is kept as it stores it: applying it again changes nothing.
        var fine = Plan("2019-05-14T08:00:00.1234567Z");
        fine["plan"]!["steps"]![0]!["key"] = "fine";
        fine["plan"]!["steps"]![0]!["fields"]!["slug"] = "fine";
        fine["plan"]!["steps"]![0]!["parent"] = id;
        (await host.Authoring.PostJson("plans/apply", fine.DeepClone())).Expect(HttpStatusCode.OK);
        var fineAgain = (await host.Authoring.PostJson("plans/apply", fine)).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)fineAgain["changeset"]);

        // An entry outside the plan's changeset that was never published (a shared draft) takes no time from a plan: it
        // would change outside the changeset's review.
        var shared = await Entries.CreateAsync(host, Page("shared", publishedAt: null, parent: id));
        var onShared = Plan(Original);
        onShared["plan"]!["steps"]![0]!.AsObject().Remove("key");
        onShared["plan"]!["steps"]![0]!["id"] = shared;
        onShared["plan"]!["steps"]![0]!["fields"]!["slug"] = "shared";
        onShared["plan"]!["steps"]![0]!["parent"] = id;
        var refused = (await host.Authoring.PostJson("plans/apply", onShared)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/steps/0/publishedAt", (string?)refused["errors"]![0]!["pointer"]);
        Assert.Null(await Database.ScalarTextAsync(host, "SELECT original_published_at::text FROM aronia.entries WHERE id = $1::uuid", shared));

        // An admin may apply the plan without publishedAt, but not with it.
        var admin = await ClientAsync(host, Admin);
        (await admin.PostJson("plans/apply", Plan(Original))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    [Fact]
    public async Task Two_create_steps_giving_one_entry_different_publishedAt_are_refused_before_writing()
    {
        await using var host = await StartAsync();
        var plan = new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1,
                ["namespace"] = "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c",
                ["changeset"] = new JsonObject { ["title"] = "Import" },
                ["publish"] = false,
                ["steps"] = new JsonArray
                {
                    new JsonObject { ["create"] = "landingPage", ["key"] = "old", ["site"] = "main", ["publishedAt"] = Original,
                        ["fields"] = new JsonObject { ["slug"] = "old", ["heading"] = "Old", ["publishedOn"] = "2019-05-14" } },
                    new JsonObject { ["create"] = "landingPage", ["key"] = "old", ["site"] = "main", ["publishedAt"] = "2018-01-01T00:00:00Z",
                        ["fields"] = new JsonObject { ["slug"] = "old", ["heading"] = "Old", ["publishedOn"] = "2019-05-14" } },
                },
            },
        };
        var refused = (await host.Authoring.PostJson("plans/apply", plan)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var detail = (string?)refused["detail"];
        Assert.Contains("Step 0 (create 'old')", detail, StringComparison.Ordinal);
        Assert.Contains("Step 1 (create 'old')", detail, StringComparison.Ordinal);
        Assert.Contains("2019-05-14T08:00:00", detail, StringComparison.Ordinal);
        Assert.Contains("2018-01-01T00:00:00", detail, StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs"));
    }

    [Fact]
    public async Task Create_steps_for_an_entrys_locales_may_give_the_same_publishedAt_however_it_is_written()
    {
        await using var host = await StartAsync();
        JsonObject Step(string locale, string? at) => new()
        {
            ["create"] = "landingPage", ["key"] = "old", ["site"] = "docs", ["locale"] = locale, ["publishedAt"] = at,
            ["fields"] = new JsonObject { ["slug"] = $"old-{locale}", ["heading"] = $"Old {locale}", ["publishedOn"] = "2019-05-14" },
        };
        var plan = new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1,
                ["namespace"] = "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c",
                ["publish"] = false,
                ["steps"] = new JsonArray { Step("en", "2019-05-14T08:00:00Z"), Step("nb", "2019-05-14T10:00:00+02:00"), Step("nb", null) },
            },
        };
        (await host.Authoring.PostJson("plans/apply", plan)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Two_create_steps_in_different_chunks_giving_one_entry_different_publishedAt_are_refused_before_writing()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Plans:DryRunStepLimit"] = "2",
                ["Aronia:Plans:ChunkSize"] = "2",
            });
        var plan = new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1,
                ["namespace"] = "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c",
                ["changeset"] = new JsonObject { ["title"] = "Import" },
                ["publish"] = false,
                ["steps"] = new JsonArray
                {
                    new JsonObject { ["create"] = "landingPage", ["key"] = "old", ["site"] = "main", ["publishedAt"] = Original,
                        ["fields"] = new JsonObject { ["slug"] = "old", ["heading"] = "Old", ["publishedOn"] = "2019-05-14" } },
                    new JsonObject { ["create"] = "author", ["key"] = "kari", ["fields"] = new JsonObject { ["name"] = "Kari" } },
                    new JsonObject { ["create"] = "landingPage", ["key"] = "old", ["site"] = "main", ["publishedAt"] = "2018-01-01T00:00:00Z",
                        ["fields"] = new JsonObject { ["slug"] = "old", ["heading"] = "Old", ["publishedOn"] = "2019-05-14" } },
                },
            },
        };
        var refused = (await host.Authoring.PostJson("plans/apply", plan)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var detail = (string?)refused["detail"];
        Assert.Contains("Step 0 (create 'old')", detail, StringComparison.Ordinal);
        Assert.Contains("Step 2 (create 'old')", detail, StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs"));
    }
}
