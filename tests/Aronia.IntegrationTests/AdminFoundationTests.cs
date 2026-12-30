using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NetVips;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Media.NetVips;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The operations the admin needs (M11-A, docs/spec/13-admin.md#new-operations-and-model-attributes): access.mine,
/// sites.list, users.setPreferences and an invitation's language, changesets.list's filters, and entries.find's sorts,
/// filters and per-locale statuses.
/// </summary>
public sealed class AdminFoundationTests : IDisposable
{
    private const string Editor = "editor@example.com";
    private const string Viewer = "viewer@example.com";

    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-admin-blobs-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Viewer}:Roles:0"] = "viewer",
        };
        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips().AddIdentity(),
            configuration: settings);
    }

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user, params string[] scopes) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, scopes.Length == 0 ? ["admin"] : scopes, Ct));

    private static List<string?> Ids(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string?)i!["id"])];

    // access.mine

    [Fact]
    public async Task Access_mine_shows_permissions_per_site_and_type_publishing_and_approving_through_the_executors_policy()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Types:0"] = "article" });
        var mine = (await host.Authoring.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("local-developer", (string?)mine["actor"]!["id"]);
        Assert.Contains("content.publish", JsonAssert.Strings(mine["permissions"]));
        // Concrete permissions, the model's field permissions included; never "*", nor what "*" doesn't stand for unless held.
        Assert.DoesNotContain("*", JsonAssert.Strings(mine["permissions"]));
        Assert.Contains("SeoPermission", JsonAssert.Strings(mine["permissions"]));
        Assert.True((bool)mine["publishDirectly"]!);
        Assert.True((bool)mine["approve"]!);
        Assert.Contains("entries.publish", JsonAssert.Strings(mine["operations"]));
        // No stored user: no preferences.
        Assert.Null(mine["preferences"]);
        var docs = mine["sites"]!.AsArray().Single(s => (string?)s!["site"] == "docs")!;
        var article = docs["types"]!.AsArray().Single(t => (string?)t!["type"] == "article")!;
        Assert.False((bool)article["publishDirectly"]!);
        Assert.Contains("article", (string?)article["publishApproval"], StringComparison.Ordinal);
        Assert.True((bool)docs["types"]!.AsArray().Single(t => (string?)t!["type"] == "author")!["publishDirectly"]!);
        // A type allowed only in the main site isn't listed in docs.
        Assert.DoesNotContain(docs["types"]!.AsArray(), t => (string?)t!["type"] == "legalPage");
        Assert.Contains(mine["sites"]!.AsArray().Single(s => (string?)s!["site"] == "main")!["types"]!.AsArray(), t => (string?)t!["type"] == "legalPage");

        // A viewer with an admin-scoped token: what its grants allow, the scope notwithstanding.
        using var viewer = await ClientAsync(host, Viewer);
        var theirs = (await viewer.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["content.read", "statistics.read"], JsonAssert.Strings(theirs["permissions"]));
        Assert.False((bool)theirs["publishDirectly"]!);
        Assert.False((bool)theirs["approve"]!);
        Assert.DoesNotContain("entries.update", JsonAssert.Strings(theirs["operations"]));
        Assert.Contains("entries.get", JsonAssert.Strings(theirs["operations"]));
        var author = theirs["sites"]!.AsArray().Single(s => (string?)s!["site"] == "main")!["types"]!.AsArray().Single(t => (string?)t!["type"] == "author")!;
        Assert.Equal(["content.read"], JsonAssert.Strings(author["permissions"]));
        Assert.False((bool)author["publishDirectly"]!);

        // An editor whose token carries content:read only: grants ∩ scopes.
        using var reading = await ClientAsync(host, Editor, "content:read");
        var narrowed = (await reading.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["content.read", "statistics.read"], JsonAssert.Strings(narrowed["permissions"]));
        Assert.Equal(["content:read"], JsonAssert.Strings(narrowed["scopes"]));
        Assert.False((bool)narrowed["approve"]!);
        // The editor lacks the SEO permission: the article's SEO field is read-only for them.
        using var editor = await ClientAsync(host, Editor);
        var editors = (await editor.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["seo"], JsonAssert.Strings(editors["sites"]!.AsArray().Single(s => (string?)s!["site"] == "docs")!["types"]!.AsArray()
            .Single(t => (string?)t!["type"] == "article")!["readOnlyFields"]));
    }

    // sites.list

    [Fact]
    public async Task Sites_list_shows_each_served_sites_locales_strategy_origin_aliases_and_indexable()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:docs:Origin"] = "https://docs.example.org/", ["Aronia:Sites:docs:Aliases:0"] = "docs.example.com", ["Aronia:Sites:docs:Aliases:1"] = "localhost:3000",
            ["Aronia:Sites:docs:Indexable"] = "true",
        });
        var sites = (await host.Authoring.GetJson("sites")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(["main", "docs"], sites.Select(s => (string?)s!["id"]));
        var docs = sites[1]!;
        Assert.Equal(["en", "nb"], JsonAssert.Strings(docs["locales"]));
        Assert.Equal("en", (string?)docs["defaultLocale"]);
        // The origin as front ends get it (no trailing slash), the aliases as configured.
        Assert.Equal("https://docs.example.org", (string?)docs["origin"]);
        Assert.Equal(["docs.example.com", "localhost:3000"], JsonAssert.Strings(docs["aliases"]));
        Assert.True((bool)docs["indexable"]!);
        Assert.NotNull((string?)docs["urlStrategy"]);
        // A site with nothing configured: no origin, no aliases, and not indexable outside production.
        Assert.Null((string?)sites[0]!["origin"]);
        JsonAssert.Empty(sites[0]!["aliases"]);
        Assert.False((bool)sites[0]!["indexable"]!);
        Assert.Null(sites[0]!["hosts"]);
    }

    // users.setPreferences and the invitation's language

    [Fact]
    public async Task A_person_sets_their_language_an_invitation_sets_the_invitees_and_actors_without_a_user_are_refused()
    {
        await using var host = await StartAsync();
        // The invitation's language becomes the person's.
        var invited = (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Editor, ["language"] = "nb" })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("nb", (string?)invited["user"]!["preferences"]!["language"]);
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com", ["language"] = "sv" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Null((string?)(await host.Authoring.PostJson("users", new JsonObject { ["email"] = "kari@example.com" })).Expect(HttpStatusCode.Created).Json["user"]!["preferences"]!["language"]);

        using var editor = await ClientAsync(host, Editor);
        Assert.Equal("nb", (string?)(await editor.GetJson("access")).Expect(HttpStatusCode.OK).Json["preferences"]!["language"]);
        Assert.Equal("en", (string?)(await editor.PutJson("users/me/preferences", new JsonObject { ["language"] = "en" })).Expect(HttpStatusCode.OK).Json["language"]);
        Assert.Equal("en", (string?)(await host.Authoring.GetJson($"users/{Editor}")).Expect(HttpStatusCode.OK).Json["preferences"]!["language"]);
        (await editor.PutJson("users/me/preferences", new JsonObject { ["language"] = "de" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        // Null clears it: the browser's language counts again.
        (await editor.PutJson("users/me/preferences", new JsonObject { ["language"] = null })).Expect(HttpStatusCode.OK);
        Assert.Null((string?)(await editor.GetJson("access")).Expect(HttpStatusCode.OK).Json["preferences"]!["language"]);
        // Each change is an audit event (setting the same language again changes nothing).
        (await editor.PutJson("users/me/preferences", new JsonObject { ["language"] = null })).Expect(HttpStatusCode.OK);
        Assert.Equal(2, await Database.CountEventsAsync(host, "user.preferencesChanged"));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'user.preferencesChanged' AND payload ->> 'user' = $1 AND payload ->> 'language' = 'en'", Editor));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'user.preferencesChanged' AND payload ->> 'user' = $1 AND (payload ->> 'language') IS NULL", Editor));

        // An agent acting for the person reads their preferences but can't change them.
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        var agentToken = await host.Services.GetRequiredService<Aronia.Operations.OperationExecutor>().ExecuteAsync(
            new Aronia.Operations.Tokens.CreateToken { Name = "Claude", Client = "Claude", Agent = true, Scopes = ["admin"] },
            new Aronia.Operations.ExecutionOptions(Aronia.Operations.Actor.ForUser(Editor, access, ["admin"])), Ct);
        using var agent = host.CreateAuthoringClient(agentToken.Secret);
        (await agent.PutJson("users/me/preferences", new JsonObject { ["language"] = "nb" })).Problem(HttpStatusCode.Forbidden, "refused", "personRequired");
        var agentsView = (await agent.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.True(agentsView["preferences"]!.AsObject().ContainsKey("language"));
        Assert.Null((string?)agentsView["preferences"]!["language"]);
        Assert.Equal(2, await Database.CountEventsAsync(host, "user.preferencesChanged"));

        // Deleting the person leaves the events under a pseudonym.
        (await host.Authoring.PostJson($"users/{Editor}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'user.preferencesChanged' AND payload ->> 'user' = $1", Editor));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'user.preferencesChanged' AND payload ->> 'user' LIKE 'deleted-user:%'"));

        // The local developer has no stored user until it signs in on the host's pages; a service has none at all.
        (await host.Authoring.PutJson("users/me/preferences", new JsonObject { ["language"] = "nb" })).Problem(HttpStatusCode.Forbidden, "refused", "userRequired");
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', now())");
        Assert.Equal("nb", (string?)(await host.Authoring.PutJson("users/me/preferences", new JsonObject { ["language"] = "nb" })).Expect(HttpStatusCode.OK).Json["language"]);
        Assert.Equal("nb", (string?)(await host.Authoring.GetJson("access")).Expect(HttpStatusCode.OK).Json["preferences"]!["language"]);
    }

    // changesets.list's filters

    [Fact]
    public async Task Changesets_list_filters_by_kind_owner_author_and_what_awaits_my_review()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        using var editor = await ClientAsync(host, Editor);
        using var viewer = await ClientAsync(host, Viewer);

        // Mine (the local developer's), and the editor's, which I also write to.
        var mine = await Cs.CreateAsync(host, "Mine");
        var theirs = (string)(await editor.PostJson("changesets", new JsonObject { ["title"] = "Theirs" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var shared = (string)(await editor.PostJson("changesets", new JsonObject { ["title"] = "Shared" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await editor.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = theirs, ["set"] = new JsonObject { ["name"] = "Kari N." } })).Expect(HttpStatusCode.OK);
        (await editor.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = shared, ["set"] = new JsonObject { ["name"] = "Kari Nordmann" } })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, shared, new JsonObject { ["name"] = "K. Nordmann" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, mine, new JsonObject { ["name"] = "Kari" })).Expect(HttpStatusCode.OK);

        async Task<List<string?>> List(HttpClient client, string query) => [.. Ids((await client.GetJson($"changesets?{query}")).Expect(HttpStatusCode.OK).Json).Order()];
        Assert.Equal([mine], await List(host.Authoring, "owner=me"));
        Assert.Equal([.. new[] { shared, theirs }.Order()], await List(host.Authoring, $"owner={Editor}"));
        Assert.Equal([.. new[] { mine, shared }.Order()], await List(host.Authoring, "author=me"));
        Assert.Equal([.. new[] { shared, theirs }.Order()], await List(editor, "author=me"));
        Assert.Equal(3, Ids((await host.Authoring.GetJson("changesets?kind=named")).Expect(HttpStatusCode.OK).Json).Count);
        JsonAssert.Empty((await host.Authoring.GetJson("changesets?kind=migration")).Expect(HttpStatusCode.OK).Json["items"]);
        (await host.Authoring.GetJson("changesets?kind=nope")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // In review: the editor's own and the shared one. Waiting for my review: in review, not written to by me, and I may
        // approve; the editor wrote to both, and the viewer may not approve.
        (await editor.PostJson($"changesets/{theirs}/request-review")).Expect(HttpStatusCode.OK);
        (await editor.PostJson($"changesets/{shared}/request-review")).Expect(HttpStatusCode.OK);
        Assert.Equal([theirs], Ids((await host.Authoring.GetJson("changesets?awaitingMyReview=true")).Expect(HttpStatusCode.OK).Json));
        JsonAssert.Empty((await editor.GetJson("changesets?awaitingMyReview=true")).Expect(HttpStatusCode.OK).Json["items"]);
        JsonAssert.Empty((await viewer.GetJson("changesets?awaitingMyReview=true")).Expect(HttpStatusCode.OK).Json["items"]);
        (await host.Authoring.GetJson("changesets?awaitingMyReview=true&state=open")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    // entries.find

    [Fact]
    public async Task Entries_find_filters_by_status_and_locale_and_rows_carry_each_locales_status()
    {
        await using var host = await StartAsync();
        // A minute apart, so newest first is the order they were made in.
        var published = await Entries.CreateAndPublishAsync(host, Entries.Author("Anna"));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var draft = await Entries.CreateAsync(host, Entries.Author("Bjørn"));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changed = await Entries.CreateAndPublishAsync(host, Entries.Author("Cecilie"));
        (await Cs.PatchAsync(host, changed, null, new JsonObject { ["name"] = "Cecilie H." })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        // Published in English, drafted in Norwegian.
        var both = await Entries.CreateAndPublishAsync(host, Entries.Author("Dag"));
        (await host.Authoring.PostJson($"entries/{both}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Hei" } })).Expect(HttpStatusCode.Created);

        async Task<List<string?>> Find(string query) => Ids((await host.Authoring.GetJson($"entries?type=author&{query}")).Expect(HttpStatusCode.OK).Json);
        Assert.Equal([both, draft], await Find("status=draft"));
        Assert.Equal([both, published], await Find("status=published"));
        Assert.Equal([changed], await Find("status=changed"));
        // In a locale: Dag is published in English and a draft in Norwegian; only he has Norwegian at all.
        Assert.Equal([draft], await Find("status=draft&locale=en"));
        Assert.Equal([both], await Find("status=draft&locale=nb"));
        Assert.Equal([both], await Find("locale=nb"));
        (await host.Authoring.GetJson("entries?locale=fr")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        var row = (await host.Authoring.GetJson("entries?type=author&q=Dag")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal("published", (string?)row["status"]);
        Assert.Equal(["en", "nb"], JsonAssert.Strings(row["locales"]));
        var statuses = row["statuses"]!.AsArray();
        Assert.Equal("published", (string?)statuses.Single(s => (string?)s!["locale"] == "en")!["status"]);
        Assert.Equal("unpublished", (string?)statuses.Single(s => (string?)s!["locale"] == "nb")!["status"]);
        Assert.Equal("local-developer", (string?)row["lastEdit"]!["by"]!["id"]);
        // A type without variants has one status, under no locale.
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var pageRow = (await host.Authoring.GetJson("entries?type=landingPage")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal(page, (string?)pageRow["id"]);
        Assert.Null(pageRow["statuses"]![0]!["locale"]);
        Assert.Equal("published", (string?)pageRow["statuses"]![0]!["status"]);
        Assert.Equal("/", (string?)pageRow["url"]);

        // Scheduled: a scheduled changeset changes it.
        var cs = await Cs.CreateAsync(host, "Later");
        (await Cs.PatchAsync(host, published, cs, new JsonObject { ["name"] = "Anna B." })).Expect(HttpStatusCode.OK);
        var at = host.Clock.GetUtcNow().AddDays(2);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = at.ToString("O") })).Expect(HttpStatusCode.OK);
        Assert.Equal([published], await Find("status=scheduled"));
        var scheduled = (await host.Authoring.GetJson("entries?type=author&status=scheduled")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal(at, DateTimeOffset.Parse((string)scheduled["scheduledAt"]!, System.Globalization.CultureInfo.InvariantCulture));

        // Deleted.
        (await host.Authoring.PostJson($"entries/{draft}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal([draft], await Find("status=deleted"));
        Assert.True((bool)(await host.Authoring.GetJson("entries?status=deleted")).Expect(HttpStatusCode.OK).Json["items"]![0]!["deleted"]!);
        (await host.Authoring.GetJson("entries?deleted=true&status=draft")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("entries?status=nope")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Entries_find_says_whether_the_layer_holds_edits_of_an_entry()
    {
        await using var host = await StartAsync();
        var created = await Entries.CreateAsync(host, Entries.Author("Anna"));
        var moved = await Entries.CreateAsync(host, Entries.Author("Bjørn"));
        var live = await Entries.CreateAndPublishAsync(host, Entries.Author("Cecilie"));
        var edited = await Entries.CreateAndPublishAsync(host, Entries.Author("Dag"));
        (await Cs.PatchAsync(host, edited, null, new JsonObject { ["name"] = "Dag H." })).Expect(HttpStatusCode.OK);
        var down = await Entries.CreateAndPublishAsync(host, Entries.Author("Eva"));
        (await host.Authoring.PostConfirmed($"entries/{down}/unpublish")).Expect(HttpStatusCode.OK);

        async Task<bool> Holds(string entry, string query = "")
        {
            var items = (await host.Authoring.GetJson($"entries?type=author{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return (bool)items.Single(i => (string?)i!["id"] == entry)!["hasDraftChanges"]!;
        }
        Assert.True(await Holds(created));
        Assert.True(await Holds(moved));
        Assert.False(await Holds(live));
        Assert.True(await Holds(edited));
        Assert.False(await Holds(down));

        // Moved into a changeset: still listed as not live, with nothing of it in the shared draft.
        var cs = await Cs.CreateAsync(host, "Later");
        (await host.Authoring.PostJson($"changesets/{cs}/entries", new JsonObject { ["entry"] = moved, ["move"] = true })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/entries", new JsonObject { ["entry"] = edited, ["move"] = true })).Expect(HttpStatusCode.OK);
        Assert.False(await Holds(moved, "&status=draft"));
        Assert.False(await Holds(edited));
        Assert.True(await Holds(moved, $"&changeset={cs}"));
        Assert.True(await Holds(edited, $"&changeset={cs}"));
        Assert.True(await Holds(created, "&status=draft"));
        // Edited again in the shared draft, it is back.
        (await Cs.PatchAsync(host, moved, null, new JsonObject { ["name"] = "Bjørn H." })).Expect(HttpStatusCode.OK);
        Assert.True(await Holds(moved, "&status=draft"));
    }

    [Fact]
    public async Task Entries_find_sorts_by_title_and_last_edit_pages_with_the_sorts_cursor_and_filters_by_editor()
    {
        await using var host = await StartAsync();
        using var editor = await ClientAsync(host, Editor);
        var names = new[] { "Dag", "anna", "Cecilie", "Bjørn" };
        var ids = new Dictionary<string, string>();
        foreach (var name in names)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            ids[name] = await Entries.CreateAndPublishAsync(host, Entries.Author(name));
        }
        // The editor edits Cecilie last.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await editor.PatchJson($"entries/{ids["Cecilie"]}", new JsonObject { ["set"] = new JsonObject { ["bio"] = "Writes" } })).Expect(HttpStatusCode.OK);

        async Task<List<string?>> All(string query)
        {
            var result = new List<string?>();
            string? cursor = null;
            do
            {
                var page = (await host.Authoring.GetJson($"entries?type=author&limit=1&{query}{(cursor is null ? "" : "&cursor=" + cursor)}")).Expect(HttpStatusCode.OK).Json;
                result.AddRange(Ids(page));
                cursor = (string?)page["next"];
            }
            while (cursor is not null);
            return result;
        }

        // Title, case-insensitively, a page at a time.
        Assert.Equal([ids["anna"], ids["Bjørn"], ids["Cecilie"], ids["Dag"]], await All("sort=title"));
        Assert.Equal([ids["Dag"], ids["Cecilie"], ids["Bjørn"], ids["anna"]], await All("sort=-title"));
        // The last edit: Cecilie's, then the order they were made in.
        Assert.Equal([ids["Cecilie"], ids["Bjørn"], ids["anna"], ids["Dag"]], await All("sort=-updatedAt"));
        Assert.Equal([ids["Dag"], ids["anna"], ids["Bjørn"], ids["Cecilie"]], await All("sort=updatedAt"));
        // Created, oldest first; the default is newest first.
        Assert.Equal([ids["Dag"], ids["anna"], ids["Cecilie"], ids["Bjørn"]], await All("sort=createdAt"));
        Assert.Equal([ids["Bjørn"], ids["Cecilie"], ids["anna"], ids["Dag"]], await All(""));

        // A cursor belongs to its sort.
        var first = (await host.Authoring.GetJson("entries?type=author&limit=1&sort=title")).Expect(HttpStatusCode.OK).Json;
        (await host.Authoring.GetJson($"entries?type=author&limit=1&sort=-updatedAt&cursor={first["next"]}")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("entries?sort=heading")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // Who edited: the editor's draft of Cecilie; the rest were published by the local developer.
        Assert.Equal([ids["Cecilie"]], Ids((await editor.GetJson("entries?type=author&editedBy=me")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([ids["Cecilie"]], Ids((await host.Authoring.GetJson($"entries?type=author&editedBy={Editor}")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(4, Ids((await host.Authoring.GetJson("entries?type=author&editedBy=me")).Expect(HttpStatusCode.OK).Json).Count);
        var cecilie = (await host.Authoring.GetJson("entries?type=author&sort=-updatedAt&limit=1")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
        Assert.Equal(Editor, (string?)cecilie["lastEdit"]!["by"]!["id"]);
        Assert.Equal(host.Clock.GetUtcNow(), DateTimeOffset.Parse((string)cecilie["lastEdit"]!["at"]!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Entries_find_keys_follow_every_write_put_untitled_entries_last_and_scheduled_in_a_locale_needs_a_variant_there()
    {
        await using var host = await StartAsync();
        var ids = new Dictionary<string, string>();
        foreach (var name in new[] { "Bjørn", "anna" })
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            ids[name] = await Entries.CreateAndPublishAsync(host, Entries.Author(name));
        }
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        ids["Cecilie"] = await Entries.CreateAsync(host, Entries.Author("Cecilie"));
        // A draft without its (required) name has no title: last in either direction (the untitled by id, in the same direction).
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var untitled = await Entries.CreateAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["bio"] = "Anonymous" } });

        async Task<List<string?>> All(string query, HttpClient? client = null)
        {
            var result = new List<string?>();
            string? cursor = null;
            do
            {
                var page = (await (client ?? host.Authoring).GetJson($"entries?type=author&limit=1&{query}{(cursor is null ? "" : "&cursor=" + cursor)}")).Expect(HttpStatusCode.OK).Json;
                result.AddRange(Ids(page));
                cursor = (string?)page["next"];
            }
            while (cursor is not null);
            return result;
        }

        Assert.Equal([ids["anna"], ids["Bjørn"], ids["Cecilie"], untitled], await All("sort=title"));
        Assert.Equal([ids["Cecilie"], ids["Bjørn"], ids["anna"], untitled], await All("sort=-title"));
        Assert.Equal([ids["Cecilie"], untitled], await All("status=draft&sort=title"));
        Assert.Equal([ids["anna"], ids["Bjørn"]], await All("status=published&sort=-updatedAt"));

        // A shared draft: changed, edited last, and titled as the draft has it.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Cs.PatchAsync(host, ids["anna"], null, new JsonObject { ["name"] = "Zoe" })).Expect(HttpStatusCode.OK);
        Assert.Equal([ids["anna"]], await All("status=changed&sort=-updatedAt"));
        Assert.Equal(ids["anna"], (await All("sort=-updatedAt"))[0]);
        Assert.Equal([ids["Bjørn"], ids["Cecilie"], ids["anna"], untitled], await All("sort=title"));
        // A variant: in its locale only, by its own title there.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PostJson($"entries/{ids["Bjørn"]}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Hei" } })).Expect(HttpStatusCode.Created);
        Assert.Equal([ids["Bjørn"]], await All("locale=nb&sort=title"));
        Assert.Equal([ids["Bjørn"]], await All("status=draft&locale=nb&sort=updatedAt"));
        Assert.Equal([ids["Bjørn"], untitled, ids["Cecilie"]], await All("status=draft&sort=-updatedAt"));
        // Publishing, deleting and restoring.
        (await host.Authoring.PostJson($"entries/{ids["anna"]}/publish")).Expect(HttpStatusCode.OK);
        Assert.Empty(await All("status=changed&sort=title"));
        (await host.Authoring.PostJson($"entries/{ids["Cecilie"]}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal([ids["Cecilie"]], await All("deleted=true&sort=title"));
        Assert.DoesNotContain(ids["Cecilie"], await All("sort=title"));
        (await host.Authoring.PostJson($"entries/{ids["Cecilie"]}/restore")).Expect(HttpStatusCode.OK);
        Assert.Contains(ids["Cecilie"], await All("sort=title"));

        // Scheduled in a locale: a scheduled changeset changes it there (or its invariant part), and it has a variant there.
        var later = await Cs.CreateAsync(host, "Later");
        (await Cs.PatchAsync(host, ids["Bjørn"], later, new JsonObject { ["name"] = "Bjørn B." })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, ids["anna"], later, new JsonObject { ["name"] = "Zoe A." })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{later}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") })).Expect(HttpStatusCode.OK);
        Assert.Equal([ids["Bjørn"], ids["anna"]], await All("status=scheduled&sort=title"));
        Assert.Equal([ids["Bjørn"]], await All("status=scheduled&locale=nb&sort=title"));
        Assert.Equal([ids["Bjørn"]], await All("status=scheduled&locale=nb"));
        Assert.Equal([ids["anna"], ids["Bjørn"]], await All("status=scheduled&locale=en"));

        // As a changeset has them, a never-published entry the changeset holds no draft of reads from its shared draft
        // (M15-A, layer "shared"): Cecilie by her draft's name, the untitled draft last in either direction.
        var view = await Cs.CreateAsync(host, "View");
        Assert.Equal([ids["Bjørn"], ids["Cecilie"], ids["anna"], untitled], await All($"changeset={view}&sort=title"));
        Assert.Equal([ids["anna"], ids["Cecilie"], ids["Bjørn"], untitled], await All($"changeset={view}&sort=-title"));

        // The changeset's own entries (a draft of a published entry, an entry made in it) as it has them, among the
        // others as published, across pages; the shared drafts don't see them.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Cs.PatchAsync(host, ids["Bjørn"], view, new JsonObject { ["name"] = "Aaron" })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var made = Entries.Author("Ola");
        made["changeset"] = view;
        var ola = await Entries.CreateAsync(host, made);
        Assert.Equal([ids["Bjørn"], ids["Cecilie"], ola, ids["anna"], untitled], await All($"changeset={view}&sort=title"));
        Assert.Equal([ids["anna"], ola, ids["Cecilie"], ids["Bjørn"], untitled], await All($"changeset={view}&sort=-title"));
        Assert.Equal([ola, ids["Bjørn"]], (await All($"changeset={view}&sort=-updatedAt")).Take(2));
        Assert.Equal([ids["Bjørn"]], await All($"changeset={view}&status=changed&sort=title"));
        Assert.Equal([ids["anna"]], await All($"changeset={view}&status=published&sort=updatedAt"));
        // The shared drafts' variants aren't the changeset's: there, a never-published entry has no variant to have a status.
        Assert.Equal([ola], await All($"changeset={view}&status=draft&sort=title"));
        Assert.Equal([ids["Bjørn"], ids["Cecilie"], ids["anna"], untitled], await All("sort=title"));
    }

    [Fact]
    public async Task Entries_find_over_the_keys_finds_what_a_walk_over_every_entry_finds_in_every_view_and_order()
    {
        await using var host = await StartAsync();
        // Takes what to start, not a task: a request already running when the clock moves gets the time before or after, by chance.
        async Task<string> Step(Func<Task<string>> make)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            return await make();
        }
        var anna = await Step(() => Entries.CreateAndPublishAsync(host, Entries.Author("Anna")));
        var bjorn = await Step(() => Entries.CreateAndPublishAsync(host, Entries.Author("Bjørn")));
        var cecilie = await Step(() => Entries.CreateAsync(host, Entries.Author("Cecilie")));
        await Step(() => Entries.CreateAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["bio"] = "Anonymous" } }));
        var erik = await Step(() => Entries.CreateAndPublishAsync(host, Entries.Author("Erik")));
        var frida = await Step(() => Entries.CreateAndPublishAsync(host, Entries.Author("frida")));
        var gro = await Step(() => Entries.CreateAndPublishAsync(host, Entries.Author("Gro")));
        // An article titled apart in each locale.
        var home = await Step(() => Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", anna)));
        (await host.Authoring.PostJson($"entries/{home}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{home}/publish")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Cs.PatchAsync(host, bjorn, null, new JsonObject { ["name"] = "Ålesund" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{erik}/delete")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PostJson($"entries/{frida}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Frida N." } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{frida}/publish")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await host.Authoring.PostJson($"entries/{gro}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Gro N." } })).Expect(HttpStatusCode.Created);
        // Articles in Norwegian only (not the default locale): one published, one drafted.
        JsonObject Norwegian(string slug, string heading)
        {
            var article = Entries.Article(slug, heading, anna, parent: home);
            article["locale"] = "nb";
            return article;
        }
        var fjell = await Step(() => Entries.CreateAndPublishAsync(host, Norwegian("fjell", "Fjell")));
        await Step(() => Entries.CreateAsync(host, Norwegian("dal", "Dal")));
        // A changeset with a draft of a published entry, a variant's, an entry made in it and a delete; a scheduled one.
        var view = await Cs.CreateAsync(host, "View");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        (await Cs.PatchAsync(host, anna, view, new JsonObject { ["name"] = "Zelda" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, frida, view, new JsonObject { ["bio"] = "Aase" }, "nb")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, home, view, new JsonObject { ["heading"] = "Aaa" }, "nb")).Expect(HttpStatusCode.OK);
        var made = Entries.Author("Hilde");
        made["changeset"] = view;
        await Step(() => Entries.CreateAsync(host, made));
        var elv = Norwegian("elv", "Elv");
        elv["changeset"] = view;
        await Step(() => Entries.CreateAsync(host, elv));
        (await Cs.PatchAsync(host, fjell, view, new JsonObject { ["heading"] = "Ås" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{gro}/delete", new JsonObject { ["changeset"] = view })).Expect(HttpStatusCode.OK);
        var later = await Cs.CreateAsync(host, "Later");
        (await Cs.PatchAsync(host, bjorn, later, new JsonObject { ["name"] = "Bjørn B." })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{later}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") })).Expect(HttpStatusCode.OK);
        // Another editor: a shared draft of a variant (the entry's other parts keep their writers), and an edit in the changeset.
        using (var editor = await ClientAsync(host, Editor))
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            (await editor.PatchJson($"entries/{frida}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["bio"] = "Frida E." } })).Expect(HttpStatusCode.OK);
            (await editor.PatchJson($"entries/{cecilie}", new JsonObject { ["changeset"] = view, ["set"] = new JsonObject { ["bio"] = "In the view" } })).Expect(HttpStatusCode.OK);
        }

        var schema = host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().Schema;
        // The entries by number, in the order they were made.
        var numbers = new Dictionary<Guid, int>();
        await using var database = await TestDb.OpenAsync(host);
        await using (var command = database.Command("SELECT id FROM aronia.entries ORDER BY created_at, id"))
        await using (var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                numbers[reader.GetGuid(0)] = numbers.Count + 1;
            }
        }
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(TestContext.Current.CancellationToken);

        // Pages of two: as the store answers, or by the statement that walks every entry (Postgres's, which the find keys replaced).
        async Task<List<(Guid Id, DateTimeOffset At, string? Title)>> PageAsync(EntryFindQuery query, bool walk)
        {
            if (!walk)
            {
                return [.. (await session.Content.FindEntriesAsync(query, TestContext.Current.CancellationToken)).Select(r => (r.Id, query.Sort == EntrySorts.CreatedAt ? r.CreatedAt : r.LastEditAt, r.TitleKey))];
            }
            var rows = new List<(Guid Id, DateTimeOffset At, string? Title)>();
            await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString + ";Search Path=aronia");
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new Npgsql.NpgsqlCommand(Aronia.Postgres.PostgresContentStore.FindByEntriesSql(query), connection);
            command.Parameters.AddRange(Aronia.Postgres.PostgresContentStore.FindParameters(query));
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                rows.Add((reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(2), reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
            return rows;
        }
        async Task<List<Guid>> All(EntryFindQuery first, bool walk)
        {
            var found = new List<Guid>();
            for (var query = first; ;)
            {
                var rows = await PageAsync(query, walk);
                found.AddRange(rows.Take(2).Select(r => r.Id));
                // A cursor that doesn't move on would page forever.
                Assert.True(found.Count < 100, "the pages don't end");
                if (rows.Count <= 2)
                {
                    return found;
                }
                query = query with { After = new EntryFindPosition(rows[1].At, rows[1].Title ?? "", rows[1].Id) };
            }
        }

        var compared = 0;
        var nonEmpty = 0;
        var answers = new System.Text.StringBuilder();
        foreach (var changeset in new Guid?[] { null, Guid.Parse(view) })
        foreach (var sort in new[] { EntrySorts.UpdatedAt, EntrySorts.Title })
        foreach (var descending in new[] { false, true })
        foreach (var status in new string?[] { null, "draft", "published", "changed", "scheduled" })
        foreach (var locale in new string?[] { null, "en", "nb" })
        foreach (var types in new IReadOnlyCollection<string>?[] { ["author"], null })
        foreach (var deleted in new[] { false, true })
        foreach (var editedBy in new string?[] { null, Aronia.Operations.Actor.LocalDeveloperId, Editor })
        {
            var query = new EntryFindQuery(changeset, 3)
            {
                EditedBy = editedBy,
                Types = types,
                Deleted = deleted,
                Status = status,
                Locale = locale,
                VariantTypes = [.. schema.Types.Where(t => t.HasVariants).Select(t => t.Key)],
                SitesWithLocale = locale is null ? [] : [.. schema.Sites.Where(s => s.Locales.Contains(locale)).Select(s => s.Id)],
                Sort = sort,
                Descending = descending,
                TitleLocale = locale,
                DefaultLocales = schema.Sites.ToDictionary(s => s.Id, s => s.DefaultLocale, StringComparer.Ordinal),
                SharedDefaultLocale = schema.Sites.First().DefaultLocale,
            };
            var keyed = await All(query, walk: false);
            var asked = $"{(changeset is null ? "shared" : "changeset")} {(descending ? "-" : "")}{sort} status={status ?? "any"} locale={locale ?? "any"} types={(types is null ? "any" : "author")}"
                + $"{(deleted ? " deleted" : "")} editedBy={(editedBy is null ? "any" : editedBy == Editor ? "editor" : "developer")}";
            if (!SqliteTestStorage.Selected)
            {
                var walked = await All(query, walk: true);
                Assert.True(walked.SequenceEqual(keyed), $"{asked}: walk [{string.Join(", ", walked.Select(id => numbers[id]))}], keys [{string.Join(", ", keyed.Select(id => numbers[id]))}]");
            }
            compared++;
            if (keyed.Count > 0)
            {
                nonEmpty++;
                answers.Append(asked).Append(": ").AppendJoin(' ', keyed.Select(id => numbers[id])).Append('\n');
            }
        }
        Assert.Equal(1440, compared);
        Assert.True(nonEmpty > 400, $"only {nonEmpty} of the queries found anything");
        // Both storages answer each the same (ARONIA_UPDATE_SNAPSHOTS=1 rewrites it, on Postgres).
        var path = Path.Combine(CompleteModelTests.RepositoryRoot(), "tests", "fixtures", "entries-find", "answers.txt");
        if (!SqliteTestStorage.Selected && Environment.GetEnvironmentVariable("ARONIA_UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, answers.ToString(), TestContext.Current.CancellationToken);
        }
        // Titles sort by the stored key's bytes on both storages, so both answer alike.
        Assert.Equal(await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken),
            answers.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Entries_find_filters_assets_by_their_files_media_type()
    {
        await using var host = await StartAsync();
        async Task<string> ImageAsync(byte[] bytes, string name, string mediaType)
        {
            var upload = (await MediaTests.UploadAsync(host, bytes, name, mediaType)).Expect(HttpStatusCode.Created).Json;
            return await Entries.CreateAsync(host, new JsonObject
            {
                ["type"] = "image",
                ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = (string)upload["blob"]!["sha256"]! }, ["alt"] = name },
            });
        }
        var jpeg = await ImageAsync(MediaTests.Jpeg(64, 48), "a.jpg", "image/jpeg");
        // A minute apart, so newest first is the order they were made in (not their ids' random bits).
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        using var image = Image.Black(32, 32);
        var png = await ImageAsync(image.PngsaveBuffer(), "b.png", "image/png");
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));

        Assert.Equal([png], Ids((await host.Authoring.GetJson("entries?mediaType=image/png")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([png, jpeg], Ids((await host.Authoring.GetJson($"entries?mediaType={Uri.EscapeDataString("image/*")}")).Expect(HttpStatusCode.OK).Json));
        JsonAssert.Empty((await host.Authoring.GetJson("entries?mediaType=video/mp4")).Expect(HttpStatusCode.OK).Json["items"]);
        (await host.Authoring.GetJson("entries?mediaType=png")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }
}
