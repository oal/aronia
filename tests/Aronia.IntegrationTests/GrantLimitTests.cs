using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Plans;
using Aronia.Operations.Tokens;
using Aronia.TestStorage;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// M21-A's done-when (docs/spec/12-roadmap.md, docs/spec/09-security.md#grant-limits-m21): an author limited to /blog
/// writes, moves and publishes there and in a collection mounted under it; is refused moving a page out, publishing or
/// approving a changeset that holds a page outside, and giving a wider grant; a site limit narrows reading too.
/// </summary>
public sealed class GrantLimitTests
{
    private const string Blogger = "blogger@example.com";
    private const string Lead = "lead@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            // Reading everywhere from configuration (so a token can be made); the limited grants are stored ones.
            [$"Aronia:Access:Grants:{Blogger}:Roles:0"] = "viewer",
            ["Aronia:Access:Roles:manager:0"] = "roles.manage",
            ["Aronia:Access:Roles:manager:1"] = "users.manage",
            ["Aronia:Access:Roles:manager:2"] = "content.read",
            [$"Aronia:Access:Grants:{Lead}:Roles:0"] = "manager",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: configuration);
    }

    internal static async Task<string> TokenForAsync(AroniaTestHost host, string user)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        await using var read = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var grants = (await AccessGrants.LoadAsync(read.Identity, access, user, null, Ct)).Grants;
        var created = await host.Executor.ExecuteAsync(new CreateToken { Name = user + "'s laptop", Scopes = ["admin"] },
            new ExecutionOptions(Actor.ForUser(user, access, ["*"]).WithGrants(grants, access)), Ct);
        return created.Secret!;
    }

    private static JsonObject Grant(string role, string? site = null, string? subtree = null, string[]? types = null)
    {
        var grant = new JsonObject { ["role"] = role };
        if (site is not null)
        {
            grant["site"] = site;
        }
        if (subtree is not null)
        {
            grant["subtree"] = subtree;
        }
        if (types is not null)
        {
            grant["types"] = new JsonArray([.. types.Select(t => (JsonNode)t)]);
        }
        return grant;
    }

    private sealed record Site(string Home, string Blog, string About, string Post, string Settings);

    private static async Task<Site> SiteAsync(AroniaTestHost host)
    {
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var blog = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("blog", site: "main", parent: home));
        var about = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", site: "main", parent: home));
        var post = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("first", site: "main", parent: blog));
        var settings = await Routes.SettingsAsync(host, blog);
        return new Site(home, blog, about, post, settings);
    }

    private static async Task<HttpClient> BloggerAsync(AroniaTestHost host, Site site)
    {
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Blogger,
            ["grants"] = new JsonArray(Grant("editor", site: "main", subtree: site.Blog)),
        })).Expect(HttpStatusCode.Created);
        return host.CreateAuthoringClient(await TokenForAsync(host, Blogger));
    }

    private static void RefusedFor(Reply reply, params string[] entries)
    {
        var problem = reply.Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        var named = problem["errors"]!.AsArray().Select(e => (string?)e!["entry"]).ToHashSet();
        foreach (var entry in entries)
        {
            Assert.Contains(entry, named);
        }
    }

    [Fact]
    public async Task A_writer_who_may_not_publish_is_told_what_stops_the_writing()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Access:Roles:writer:0"] = "content.read",
            ["Aronia:Access:Roles:writer:1"] = "content.write",
            ["Aronia:Access:Grants:ingrid@example.com:Roles:0"] = "writer",
        });
        var id = await Entries.CreateAsync(host, new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["summary"] = "Only a summary" } });
        using var writer = host.CreateAuthoringClient(await TokenForAsync(host, "ingrid@example.com"));

        (await writer.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.Forbidden);
        var found = (await writer.PostJson($"entries/{id}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)found["valid"]!);
        Assert.Equal(1, (int)found["problemCount"]!);
        Assert.Equal(id, (string?)found["problems"]![0]!["entry"]);
        Assert.Equal(["/fields/slug", "/fields/heading", "/fields/publishedOn"], found["problems"]![0]!["problem"]!["errors"]!.AsArray().Select(e => (string?)e!["pointer"]));

        (await writer.PatchJson($"entries/{id}", new JsonObject
        {
            ["set"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-03-01" },
        })).Expect(HttpStatusCode.OK);
        Assert.True((bool)(await writer.PostJson($"entries/{id}/validate")).Expect(HttpStatusCode.OK).Json["valid"]!);
        // It only looked.
        Assert.Null((await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["sys"]!["publishedAt"]);
    }

    [Fact]
    public async Task A_singleton_of_a_site_the_actor_does_not_read_answers_as_a_missing_one()
    {
        await using var host = await StartAsync();
        const string Only = "only@example.com";
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Only, ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        using var person = host.CreateAuthoringClient(await TokenForAsync(host, Only));
        (await host.Authoring.PutJson($"users/{Only}/roles", new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(Grant("editor", site: "main")) })).Expect(HttpStatusCode.OK);

        async Task<string> AnswerAsync(string url)
        {
            var problem = (await person.GetJson(url)).Problem(HttpStatusCode.NotFound, "not_found", "singleton");
            problem.AsObject().Remove("traceId");
            return problem.ToJsonString();
        }

        const string Url = "singletons/settings?site=docs";
        var missing = await AnswerAsync(Url);
        var id = (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "settings", ["site"] = "docs", ["fields"] = new JsonObject() }))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!.GetValue<string>();

        Assert.Equal(missing, await AnswerAsync(Url));
        Assert.DoesNotContain(id, missing, StringComparison.Ordinal);
        Assert.Equal(id, (string?)(await host.Authoring.GetJson(Url)).Expect(HttpStatusCode.OK).Json["id"]);
    }

    [Fact]
    public async Task Someone_limited_to_a_site_is_told_of_no_other()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com",
            ["Aronia:Sites:docs:Origin"] = "https://docs.example.org",
            ["Aronia:Sites:docs:Aliases:0"] = "help.example.org",
            ["Aronia:Sites:docs:PreviewUrl"] = "https://preview.example.org/{token}",
        });
        const string Only = "only@example.com";
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Only, ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        using var person = host.CreateAuthoringClient(await TokenForAsync(host, Only));
        (await host.Authoring.PutJson($"users/{Only}/roles", new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(Grant("editor", site: "main")) })).Expect(HttpStatusCode.OK);

        var seen = (await person.GetJson("sites")).Expect(HttpStatusCode.OK);
        Assert.Equal(["main"], seen.Json["items"]!.AsArray().Select(s => (string)s!["id"]!));
        Assert.True((bool)seen.Json["limited"]!);
        Assert.DoesNotContain("example.org", seen.Json.ToJsonString(), StringComparison.Ordinal);

        // Hints that list the sites, whichever operation gives them.
        foreach (var reply in new[]
        {
            await person.GetJson("sites/nowhere/tree"),
            await person.GetJson("entries?site=nowhere"),
            await person.GetJson("changesets?site=nowhere"),
            await person.PostJson("preview-tokens", new JsonObject { ["site"] = "nowhere" }),
            await person.PostJson("entries", new JsonObject { ["type"] = "landingPage", ["site"] = "nowhere", ["fields"] = new JsonObject { ["slug"] = "x" } }),
            await person.PostJson("entries", new JsonObject { ["type"] = "landingPage", ["fields"] = new JsonObject { ["slug"] = "x" } }),
            await person.GetJson("singletons/settings"),
        })
        {
            var hint = (string?)reply.Json["hint"];
            Assert.True(hint is not null && hint.Contains("main", StringComparison.Ordinal), reply.Json.ToJsonString());
            Assert.DoesNotContain("docs", hint, StringComparison.Ordinal);
        }

        // Without a limit, as before: every site, and nothing said of a limit.
        var all = (await host.Authoring.GetJson("sites")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["docs", "main"], all["items"]!.AsArray().Select(s => (string)s!["id"]!).Order(StringComparer.Ordinal));
        Assert.Null(all["limited"]);
        Assert.Contains("docs", (string?)(await host.Authoring.GetJson("sites/nowhere/tree")).Json["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_a_rule_in_a_handler_refuses_is_recorded_too_once_a_minute()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        Task<long> RecordedAsync(string entry) => Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'operation.refused' AND entry_id = $1 AND actor ->> 'id' = 'blogger@example.com' AND payload ->> 'operation' = 'entries.update' AND payload ->> 'reason' = 'missingPermission'",
            Guid.Parse(entry));
        async Task EditAsync(string entry) =>
            RefusedFor(await blogger.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "No" } }), entry);

        await EditAsync(site.About);
        await EditAsync(site.About);
        await EditAsync(site.Home);
        Assert.Equal(1, await RecordedAsync(site.About));
        Assert.Equal(1, await RecordedAsync(site.Home));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await EditAsync(site.About);
        Assert.Equal(2, await RecordedAsync(site.About));

        // What the policy refuses is recorded once, not by the policy and the operation both.
        using var reader = host.CreateAuthoringClient((await host.Executor.ExecuteAsync(new CreateToken { Name = "Reader", Scopes = ["content:read"] },
            new ExecutionOptions(Actor.ForUser(Blogger, host.Services.GetRequiredService<AccessOptions>(), ["*"])), Ct)).Secret!);
        (await reader.PatchJson($"entries/{site.Post}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "No" } })).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'operation.refused' AND entry_id = $1", Guid.Parse(site.Post)));
    }

    [Fact]
    public async Task An_actor_records_so_many_refusals_a_minute_and_no_more()
    {
        await using var host = await StartAsync();
        var limit = new RefusalLimit(host.Clock);
        Assert.Equal(RefusalLimit.PerActor, Enumerable.Range(0, 100).Count(_ => limit.Takes("a", "entries.update", "missingPermission", Guid.NewGuid(), null)));
        Assert.True(limit.Takes("b", "entries.update", "missingPermission", null, null));
        Assert.False(limit.Takes("b", "entries.update", "missingPermission", null, null));
        Assert.True(limit.Takes("b", "entries.update", "selfApproval", null, null));
        Assert.Equal(RefusalLimit.Total - RefusalLimit.PerActor - 2, Enumerable.Range(0, 10_000).Count(i => limit.Takes("c" + i, "entries.update", null, null, null)));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(limit.Takes("a", "entries.update", "missingPermission", null, null));
    }

    [Theory]
    // As users.list shows a grant's limits, the CLI's word for ownOnly, and a misspelt limit.
    [InlineData("limits", """{ "site": "docs" }""")]
    [InlineData("own", "true")]
    [InlineData("subTree", "\"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90\"")]
    public async Task A_grant_with_a_property_it_does_not_take_is_refused_and_gives_nothing(string property, string value)
    {
        await using var host = await StartAsync();
        JsonObject Grants() => new()
        {
            ["roles"] = new JsonArray(),
            ["grants"] = new JsonArray(Grant("viewer", site: "main"), new JsonObject { ["role"] = "editor", [property] = JsonNode.Parse(value) }),
        };
        void Refused(Reply reply)
        {
            var problem = reply.Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            var error = Assert.Single(problem["errors"]!.AsArray())!;
            Assert.Equal($"/grants/1/{property}", (string?)error["pointer"]);
            Assert.Equal($"'{property}' isn't a property here (properties: role, site, subtree, types, locales, ownOnly)", (string?)error["message"]);
            Assert.Contains((string)error["message"]!, (string)problem["detail"]!, StringComparison.Ordinal);
        }

        var invitation = Grants();
        invitation["email"] = Blogger;
        Refused(await host.Authoring.PostJson("users", invitation));
        (await host.Authoring.GetJson($"users/{Blogger}")).Problem(HttpStatusCode.NotFound, "not_found", "user");

        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Blogger })).Expect(HttpStatusCode.Created);
        Refused(await host.Authoring.PutJson($"users/{Blogger}/roles", Grants()));
        var roles = (await host.Authoring.GetJson($"users/{Blogger}")).Expect(HttpStatusCode.OK).Json["roles"]!.AsArray();
        Assert.DoesNotContain(roles, r => (string?)r!["source"] == "assigned");
    }

    [Theory]
    [InlineData("users", "POST")]
    [InlineData("users/{user}/roles", "PUT")]
    public async Task A_grant_with_an_empty_site_is_refused_rather_than_given_everywhere(string path, string method)
    {
        await using var host = await StartAsync();
        var input = new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(new JsonObject { ["role"] = "editor", ["site"] = "" }) };
        if (method == "POST")
        {
            input["email"] = Blogger;
        }
        else
        {
            (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Blogger })).Expect(HttpStatusCode.Created);
        }
        var problem = (await host.Authoring.SendJsonAsync(new HttpMethod(method), path.Replace("{user}", Blogger, StringComparison.Ordinal), input))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/grants/0/site", (string?)problem["errors"]![0]!["pointer"]);
        Assert.Contains("leave site out", (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Site", "", "Aronia:Access:Grants:ops:Site is empty, which would give the role without that limit. Set it, or leave it out.")]
    [InlineData("Subtree", "", "Aronia:Access:Grants:ops:Subtree is empty")]
    [InlineData("OwnOnly", "", "Aronia:Access:Grants:ops:OwnOnly is empty")]
    [InlineData("Limits:Site", "docs", "Aronia:Access:Grants:ops:Limits isn't a setting of a grant. A grant takes User, Roles, Site, Subtree, Types, Locales, OwnOnly.")]
    [InlineData("Own", "true", "Aronia:Access:Grants:ops:Own isn't a setting of a grant.")]
    [InlineData("Types", "article", "Aronia:Access:Grants:ops:Types is a list: set Aronia:Access:Grants:ops:Types:0 (as an environment variable, Aronia__Access__Grants__ops__Types__0).")]
    [InlineData("Site:0", "docs", "Aronia:Access:Grants:ops:Site is one value, not a list or a section.")]
    public async Task A_configured_grant_with_a_setting_it_does_not_take_stops_the_host(string setting, string value, string message)
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(new()
        {
            ["Aronia:Access:Grants:ops:User"] = "ops@example.com",
            ["Aronia:Access:Grants:ops:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:ops:{setting}"] = value,
        }));
        Assert.Contains(message, failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_author_limited_to_the_blog_writes_moves_and_publishes_there_and_in_the_collection_mounted_under_it()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);

        // Inside the subtree: edits, creates, publishes, moves.
        (await blogger.PatchJson($"entries/{site.Post}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited" } })).Expect(HttpStatusCode.OK);
        (await blogger.PostJson($"entries/{site.Post}/publish")).Expect(HttpStatusCode.OK);
        var second = (string)(await blogger.PostJson("entries", Entries.LandingPage("second", site: "main", parent: site.Blog)))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await blogger.PostConfirmed($"entries/{second}/move", new JsonObject { ["parent"] = site.Post })).Expect(HttpStatusCode.OK);
        (await blogger.PostJson($"entries/{second}/publish")).Expect(HttpStatusCode.OK);

        // The collection mounted under /blog (stories, through the site settings' news page) is in the subtree.
        var story = (string)(await blogger.PostJson("entries", Routes.Story("hello"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await blogger.PostJson($"entries/{story}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(story, await Routes.EntryAtAsync(host, "/blog/2027/hello"));

        // Outside it: refused, naming the entry, as a dry run and for real.
        var patch = new JsonObject { ["set"] = new JsonObject { ["heading"] = "Not mine" } };
        RefusedFor(await blogger.PatchJson($"entries/{site.About}?dryRun=true", patch), site.About);
        RefusedFor(await blogger.PatchJson($"entries/{site.About}", patch), site.About);
        RefusedFor(await blogger.PostJson($"entries/{site.About}/publish"), site.About);
        RefusedFor(await blogger.PostJson("entries", Entries.LandingPage("outside", site: "main", parent: site.About)));
        // The page /blog's subtree hangs from is outside it, and so are the site settings that mount the stories.
        RefusedFor(await blogger.PatchJson($"entries/{site.Home}", patch), site.Home);
        RefusedFor(await blogger.PatchJson($"entries/{site.Settings}", new JsonObject { ["set"] = new JsonObject { ["newsPage"] = site.About } }), site.Settings);

        // Moving a page out of the subtree, published or not, in the shared draft or in a changeset: refused.
        RefusedFor(await blogger.PostConfirmed($"entries/{site.Post}/move", new JsonObject { ["parent"] = site.About }), site.Post);
        var draftOnly = (string)(await blogger.PostJson("entries", Entries.LandingPage("draft-only", site: "main", parent: site.Blog)))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        RefusedFor(await blogger.PostConfirmed($"entries/{draftOnly}/move", new JsonObject { ["parent"] = site.About }), draftOnly);
        var changeset = await Cs.CreateAsync(host);
        RefusedFor(await blogger.PostJson($"entries/{site.Post}/move", new JsonObject { ["parent"] = site.About, ["changeset"] = changeset }), site.Post);
        // And into it from outside.
        RefusedFor(await blogger.PostConfirmed($"entries/{site.About}/move", new JsonObject { ["parent"] = site.Blog }), site.About);
    }

    private const string MainOnly = "main-only@example.com";

    private static async Task<HttpClient> InAsync(AroniaTestHost host, string user, JsonObject grant)
    {
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = user, ["grants"] = new JsonArray(grant) })).Expect(HttpStatusCode.Created);
        return host.CreateAuthoringClient(await TokenForAsync(host, user));
    }

    private sealed record Docs(string Home, string Settings, string Panel);

    private static async Task<Docs> DocsAsync(AroniaTestHost host)
    {
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "docs"));
        var settings = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "docs", ["fields"] = new JsonObject() });
        var panel = await Entries.CreateAsync(host, Panel("drafted"));
        var changeset = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Panel("changeset").With("changeset", changeset));
        return new Docs(home, settings, panel);
    }

    private static JsonObject Panel(string key, string site = "docs") =>
        new() { ["type"] = "panel", ["site"] = site, ["fields"] = new JsonObject { ["key"] = key, ["heading"] = "Panel" } };

    /// <summary>What a refusal says, to compare one with another.</summary>
    private static string Said(Reply reply)
    {
        var problem = reply.Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        // A plan names the step by its key or id first.
        var detail = (string)problem["detail"]!;
        detail = detail.StartsWith("Step ", StringComparison.Ordinal) ? detail[(detail.IndexOf("): ", StringComparison.Ordinal) + 3)..] : detail;
        return $"{detail} | {problem["hint"]} | {problem["errors"]?.ToJsonString()}";
    }

    [Fact]
    public async Task Every_create_in_a_site_the_actor_may_not_create_in_gets_the_same_refusal()
    {
        await using var host = await StartAsync();
        var docs = await DocsAsync(host);
        using var person = await InAsync(host, MainOnly, Grant("editor", site: "main"));
        var mine = (string)(await person.PostJson("changesets", new JsonObject { ["title"] = "Mine" })).Expect(HttpStatusCode.Created).Json["id"]!;

        JsonObject Under(string parent) => Entries.LandingPage("child", site: "docs", parent: parent);
        JsonObject WithId(string id) => Entries.LandingPage("chosen", site: "docs").With("id", id);
        var unknown = Guid.CreateVersion7().ToString();
        var bodies = new Dictionary<string, Func<JsonObject>>
        {
            ["a published singleton"] = () => new JsonObject { ["type"] = "settings", ["site"] = "docs" },
            ["a drafted keyed singleton"] = () => Panel("drafted"),
            ["a keyed singleton in a changeset"] = () => Panel("changeset"),
            ["no such singleton"] = () => Panel("none"),
            ["a parent"] = () => Under(docs.Home),
            ["a parent that takes no such child"] = () => Under(docs.Settings),
            ["no such parent"] = () => Under(unknown),
            ["a taken id"] = () => WithId(docs.Home),
            ["an id of nothing"] = () => WithId(unknown),
            ["a plain page"] = () => Entries.LandingPage("plain", site: "docs"),
        };
        var said = new Dictionary<string, string>();
        foreach (var (name, body) in bodies)
        {
            foreach (var path in new[] { "entries?dryRun=true", "entries" })
            {
                said[$"{name}, {path}, shared"] = Said(await person.PostJson(path, body()));
                said[$"{name}, {path}, changeset"] = Said(await person.PostJson(path, body().With("changeset", mine)));
            }
        }
        var first = said.Values.First();
        Assert.All(said, s => Assert.True(s.Value == first, $"{s.Key}: {s.Value} isn't {first}"));
        Assert.Contains("in the site 'docs'", first, StringComparison.Ordinal);

        // A taken id from another site says so to one who may create in the site named.
        (await person.PostJson("entries", Entries.LandingPage("taken", site: "main").With("id", docs.Home))).Problem(HttpStatusCode.Conflict, "conflict", "entryExists");
        // A shared entry has no site: judged as ever, by where it is.
        Assert.Contains("/entries/", Said(await person.PostJson("entries", Entries.Author("Kari"))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_grant_that_reaches_a_site_in_part_keeps_its_own_refusals_there()
    {
        await using var host = await StartAsync();
        var docs = await DocsAsync(host);
        var section = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("section", site: "docs", parent: docs.Home));
        using var person = await InAsync(host, MainOnly, Grant("editor", site: "docs", subtree: section));
        using var owner = await InAsync(host, "own-only@example.com", new JsonObject { ["role"] = "editor", ["site"] = "docs", ["ownOnly"] = true });

        (await person.PostJson("entries", Entries.LandingPage("in", site: "docs", parent: section))).Expect(HttpStatusCode.Created);
        var outside = await person.PostJson("entries", Entries.LandingPage("out", site: "docs", parent: docs.Home));
        Assert.Contains("/entries/", Said(outside), StringComparison.Ordinal);
        (await person.PostJson("entries", new JsonObject { ["type"] = "settings", ["site"] = "docs" })).Problem(HttpStatusCode.Conflict, "conflict", "singletonExists");
        (await person.PostJson("entries", Entries.LandingPage("taken", site: "docs", parent: section).With("id", docs.Home))).Problem(HttpStatusCode.Conflict, "conflict", "entryExists");

        (await owner.PostJson("entries", Entries.LandingPage("own", site: "docs", parent: docs.Home))).Expect(HttpStatusCode.Created);
        (await owner.PostJson("entries", new JsonObject { ["type"] = "settings", ["site"] = "docs" })).Problem(HttpStatusCode.Conflict, "conflict", "singletonExists");
    }

    private static JsonObject Plan(JsonArray steps) => new()
    {
        ["plan"] = new JsonObject { ["version"] = 1, ["namespace"] = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", ["changeset"] = new JsonObject { ["title"] = "Planned" }, ["steps"] = steps },
    };

    private static JsonObject Step(string type, JsonObject? fields = null, string? site = "docs", JsonNode? parent = null, string? id = null, string? mode = null, string? key = null)
    {
        var step = new JsonObject { ["create"] = type, ["fields"] = fields ?? new JsonObject { ["slug"] = "planned", ["heading"] = "Planned", ["publishedOn"] = "2027-03-01" } };
        foreach (var (name, value) in new (string, JsonNode?)[] { ("site", site), ("parent", parent), ("id", id), ("mode", mode), ("key", key) })
        {
            if (value is not null)
            {
                step[name] = value;
            }
        }
        return step;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plans_create_in_a_site_the_actor_may_not_create_in_is_refused_before_the_site_is_looked_at(bool inChunks)
    {
        await using var host = await StartAsync(inChunks ? new() { ["Aronia:Plans:DryRunStepLimit"] = "1", ["Aronia:Plans:ChunkSize"] = "1" } : null);
        var docs = await DocsAsync(host);
        using var person = await InAsync(host, MainOnly, Grant("editor", site: "main"));
        var unknown = Guid.CreateVersion7().ToString();

        JsonObject Path(string path) => new() { ["path"] = path };
        JsonObject Key(string key) => new() { ["key"] = key, ["heading"] = "Panel" };
        var cases = new Dictionary<string, Func<JsonArray>>
        {
            ["a singleton"] = () => [Step("settings", new JsonObject(), key: "a")],
            ["a drafted keyed singleton"] = () => [Step("panel", Key("drafted"), key: "a")],
            ["a keyed singleton in a changeset"] = () => [Step("panel", Key("changeset"), key: "a")],
            ["no such singleton"] = () => [Step("panel", Key("none"), key: "a")],
            ["a parent by path"] = () => [Step("landingPage", parent: Path("/en"), key: "a")],
            ["no page at the path"] = () => [Step("landingPage", parent: Path("/en/none"), key: "a")],
            ["a parent by id"] = () => [Step("landingPage", parent: docs.Home, key: "a")],
            ["no such parent"] = () => [Step("landingPage", parent: unknown, key: "a")],
            ["a taken id, mode create"] = () => [Step("landingPage", id: docs.Home, mode: "create")],
            ["a taken id"] = () => [Step("landingPage", id: docs.Home)],
            ["a taken id of another type"] = () => [Step("landingPage", id: docs.Settings)],
            ["an id in a changeset"] = () => [Step("panel", Key("changeset"), id: docs.Panel)],
            ["an id of nothing"] = () => [Step("landingPage", id: unknown)],
            ["a parent the plan makes"] = () => [Step("landingPage", parent: new JsonObject { ["$key"] = "a" }, key: "b"), Step("landingPage", key: "a")],
        };
        var said = new Dictionary<string, string>();
        foreach (var (name, steps) in cases)
        {
            if (!inChunks)
            {
                said[name + ", dry"] = Said(await person.PostJson("plans/apply?dryRun=true", Plan(steps())));
                said[name] = Said(await person.PostJson("plans/apply", Plan(steps())));
                continue;
            }
            // Over the dry run's step limit the plan runs in chunks: a step in the actor's own site first, so the one under test is in a later chunk.
            JsonArray longer = [Step("landingPage", site: "main"), .. steps().Select(s => s!.DeepClone())];
            var started = (await person.PostJson("plans/apply", Plan(longer))).Expect(HttpStatusCode.Accepted).Json;
            await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
            var run = (await person.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
            Assert.True((string?)run["state"] == "failed", $"{name}: {run.ToJsonString()}");
            said[name] = run.ToJsonString().Replace("\\u0027", "'", StringComparison.Ordinal);
        }
        if (inChunks)
        {
            Assert.All(said, s => Assert.True(s.Value.Contains("in the site 'docs'", StringComparison.Ordinal), s.Value));
        }
        else
        {
            var first = said.Values.First();
            Assert.All(said, s => Assert.True(s.Value == first, $"{s.Key}: {s.Value} isn't {first}"));
            Assert.Contains("in the site 'docs'", first, StringComparison.Ordinal);
        }
    }

    /// <summary>What an answer to a plan or a check says, with each of the ids named put as one.</summary>
    private static string Answered(Reply reply, params string[] ids) => Normalized(
        (int)reply.Status < 300
            ? $"{(int)reply.Status} {string.Join(",", reply.Json["steps"]!.AsArray().Select(s => (string?)s!["outcome"]))}"
            : ProblemSaid(reply.Json), ids);

    private static string ProblemSaid(JsonNode problem) =>
        $"{problem["code"]}/{problem["reason"]} {problem["detail"]} | {problem["hint"]} | {problem["errors"]?.ToJsonString()}";

    private static string Normalized(string text, params string[] ids) =>
        ids.Aggregate(text.Replace("\\u0027", "'", StringComparison.Ordinal), (t, id) => t.Replace(id, "<id>", StringComparison.Ordinal));

    /// <summary>
    /// Applies the steps as a run, a step a chunk, after one in the actor's own <paramref name="site"/>, so the step under test is
    /// in a later chunk: what the run says it failed with, or that it succeeded.
    /// </summary>
    private static async Task<string> RanAsync(AroniaTestHost host, HttpClient person, string site, JsonObject step, params string[] ids)
    {
        var first = Step("landingPage", site: site);
        first["fields"]!["slug"] = $"first-{Guid.NewGuid():n}";
        var started = (await person.PostJson("plans/apply", Plan([first, step]))).Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var run = (await person.GetJson($"runs/{started["run"]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        var said = (string)run["state"]! == "succeeded" ? "succeeded" : ProblemSaid(run["problem"]!);
        // The run's steps are counted with the one put first.
        return Normalized(said, ids).Replace("Step 1 (", "Step 0 (", StringComparison.Ordinal);
    }

    private static Task<AroniaTestHost> StartPlansAsync(bool inChunks, Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>(extra ?? []);
        if (inChunks)
        {
            configuration["Aronia:Plans:DryRunStepLimit"] = "1";
            configuration["Aronia:Plans:ChunkSize"] = "1";
        }
        return StartAsync(configuration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plans_step_that_names_an_entry_of_a_site_the_actor_doesnt_read_finds_no_entry(bool inChunks)
    {
        await using var host = await StartPlansAsync(inChunks);
        var docs = await DocsAsync(host);
        var changeset = await Cs.CreateAsync(host);
        var elsewhere = await Entries.CreateAsync(host, Panel("elsewhere").With("changeset", changeset));
        using var person = await InAsync(host, MainOnly, Grant("editor", site: "main"));
        var mine = (string)(await person.PostJson("changesets", new JsonObject { ["title"] = "Mine" })).Expect(HttpStatusCode.Created).Json["id"]!;

        var steps = new Dictionary<string, Func<string, JsonObject>>
        {
            ["a set"] = id => new() { ["set"] = id, ["fields"] = new JsonObject { ["heading"] = "No" } },
            ["a set of nothing"] = id => new() { ["set"] = id },
            ["a set of visibility"] = id => new() { ["set"] = id, ["visibility"] = new JsonArray("public") },
            ["a move"] = id => new() { ["move"] = id },
            ["a delete"] = id => new() { ["delete"] = id },
            ["an unpublish"] = id => new() { ["unpublish"] = id },
            ["an update"] = id => Step("landingPage", site: "main", id: id, mode: "update"),
            ["an update of nothing"] = id => Step("landingPage", new JsonObject(), site: "main", id: id, mode: "update"),
        };
        var creates = new Dictionary<string, Func<string, JsonObject>>
        {
            ["a create"] = id => Step("landingPage", site: "main", id: id),
            ["a create of nothing"] = id => Step("landingPage", new JsonObject(), site: "main", id: id),
            ["a create, mode create"] = id => Step("landingPage", site: "main", id: id, mode: "create"),
        };

        async Task<string> CheckedAsync(JsonObject step, string id) =>
            Normalized((await person.PostJson("plans/check", Plan([step]))).Expect(HttpStatusCode.OK).Json.ToJsonString(), id);

        // What a step is answered with, every way it can be applied.
        async Task<List<(string How, string Said)>> AppliedAsync(Func<string, JsonObject> step, string id)
        {
            if (inChunks)
            {
                return [("run", await RanAsync(host, person, "main", step(id), id))];
            }
            var answers = new List<(string, string)>();
            foreach (var (how, path, into) in new[] { ("dry run", "plans/apply?dryRun=true", null), ("real", "plans/apply", null), ("in a changeset", "plans/apply", mine) })
            {
                var plan = Plan([step(id)]);
                if (into is not null)
                {
                    plan["plan"]!["changeset"] = new JsonObject { ["title"] = "Mine", ["id"] = into };
                }
                answers.Add((how, Answered(await person.PostJson(path, plan), id)));
            }
            return answers;
        }

        var wrong = new List<string>();
        foreach (var hidden in new[] { docs.Home, docs.Settings, docs.Panel, elsewhere })
        {
            // As for an id no entry has.
            foreach (var (name, step) in steps)
            {
                var unknown = Guid.CreateVersion7().ToString();
                var none = await AppliedAsync(step, unknown);
                wrong.AddRange((await AppliedAsync(step, hidden)).Zip(none).Where(a => a.First.Said != a.Second.Said)
                    .Select(a => $"{name}, {a.First.How}, {hidden}: {a.First.Said} isn't {a.Second.Said}"));
            }
            // A create is one of the taken id, refused as entries.create refuses it, with nothing else about the entry.
            var refused = (await person.PostJson("entries", Entries.LandingPage("taken", site: "main").With("id", hidden)))
                .Problem(HttpStatusCode.Conflict, "conflict", "entryExists");
            var expected = Normalized($"conflict/entryExists Step 0 (create '{hidden}'): {refused["detail"]} | {refused["hint"]} | []", hidden);
            foreach (var (name, step) in creates)
            {
                wrong.AddRange((await AppliedAsync(step, hidden)).Where(a => a.Said != expected)
                    .Select(a => $"{name}, {a.How}, {hidden}: {a.Said} isn't {expected}"));
                // plans.check writes nothing, and says of the taken id what it says of one no entry has.
                var unknown = Guid.CreateVersion7().ToString();
                var (one, other) = (await CheckedAsync(step(hidden), hidden), await CheckedAsync(step(unknown), unknown));
                if (one != other)
                {
                    wrong.Add($"{name}, check, {hidden}: {one} isn't {other}");
                }
            }
            if (!inChunks)
            {
                foreach (var (name, step) in steps)
                {
                    var unknown = Guid.CreateVersion7().ToString();
                    var (one, other) = (await CheckedAsync(step(hidden), hidden), await CheckedAsync(step(unknown), unknown));
                    if (one != other)
                    {
                        wrong.Add($"{name}, check, {hidden}: {one} isn't {other}");
                    }
                }
            }
        }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plans_path_is_looked_up_in_the_sites_the_actor_reads(bool inChunks)
    {
        await using var host = await StartPlansAsync(inChunks, new() { ["Aronia:Access:Roles:writer:0"] = "content.write" });
        var docs = await DocsAsync(host);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("only-main", site: "main", parent: home));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("only-docs", site: "docs", parent: docs.Home));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("mine", site: "main", parent: home));
        using var inMain = await InAsync(host, MainOnly, Grant("editor", site: "main"));
        // Writes everywhere and reads docs, so nothing asks about the site before the path is looked up.
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = "reads-docs@example.com",
            ["grants"] = new JsonArray(Grant("writer"), Grant("viewer", site: "docs")),
        })).Expect(HttpStatusCode.Created);
        using var readsDocs = host.CreateAuthoringClient(await TokenForAsync(host, "reads-docs@example.com"));

        async Task<string[]> SaidAsync(HttpClient person, string own, Func<JsonObject, JsonObject> step, string path)
        {
            JsonObject At() => new() { ["path"] = path };
            string[] said = inChunks
                ? [await RanAsync(host, person, own, step(At()), page)]
                :
                [
                    Answered(await person.PostJson("plans/apply?dryRun=true", Plan([step(At())])), page),
                    Answered(await person.PostJson("plans/apply", Plan([step(At())])), page),
                ];
            return [.. said.Select(s => s.Replace(path, "<path>", StringComparison.Ordinal))];
        }

        // A move in a site the actor doesn't read.
        Func<JsonObject, JsonObject> move = at => new() { ["move"] = page, ["site"] = "docs", ["parent"] = at };
        var taken = await SaidAsync(inMain, "main", move, "/en/only-docs");
        Assert.Equal(await SaidAsync(inMain, "main", move, "/en/nowhere"), taken);
        Assert.All(taken, s => Assert.StartsWith("usage/badInput Step 0 (move '<id>'): This host doesn't serve a site 'docs'.", s, StringComparison.Ordinal));

        // A create that names no site: the path is looked up in the site the actor reads, not in the first the host serves.
        Func<JsonObject, JsonObject> create = at => Step("landingPage", site: null, parent: at, key: "a");
        var elsewhere = await SaidAsync(readsDocs, "docs", create, "/only-main");
        Assert.Equal(await SaidAsync(readsDocs, "docs", create, "/en/nowhere"), elsewhere);
        Assert.All(elsewhere, s => Assert.True(s.Contains("in 'docs'", StringComparison.Ordinal), s));
    }

    [Fact]
    public async Task A_plans_move_step_says_the_same_of_a_site_the_actor_doesnt_read_as_of_one_that_isnt_there()
    {
        await using var host = await StartAsync();
        var docs = await DocsAsync(host);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("mine", site: "main", parent: home));
        using var person = await InAsync(host, MainOnly, Grant("editor", site: "main"));

        async Task<string[]> SaidAsync(string site, JsonNode? parent)
        {
            var step = new JsonObject { ["move"] = page, ["site"] = site, ["parent"] = parent?.DeepClone() };
            string[] said =
            [
                Answered(await person.PostJson("plans/apply?dryRun=true", Plan([step.DeepClone()])), page),
                Answered(await person.PostJson("plans/apply", Plan([step.DeepClone()])), page),
                (await person.PostJson("plans/check", Plan([step.DeepClone()]))).Expect(HttpStatusCode.OK).Json.ToJsonString(),
            ];
            return [.. said.Select(s => s.Replace("\\u0027", "'", StringComparison.Ordinal).Replace($"'{site}'", "'<site>'", StringComparison.Ordinal))];
        }

        foreach (var parent in new JsonNode?[] { null, home, docs.Home, new JsonObject { ["path"] = "/en" } })
        {
            var unknown = await SaidAsync("nope", parent);
            Assert.Equal(unknown, await SaidAsync("docs", parent));
            Assert.All(unknown, s => Assert.Contains("This host doesn't serve a site '<site>'.", s, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_version_of_a_draft_is_saved_only_where_the_grant_covers_the_parts_it_keeps()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        foreach (var page in new[] { site.Post, site.About })
        {
            (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Draft" } })).Expect(HttpStatusCode.OK);
        }
        (await blogger.PostJson($"entries/{site.Post}/checkpoints")).Expect(HttpStatusCode.Created);
        RefusedFor(await blogger.PostJson($"entries/{site.About}/checkpoints?dryRun=true"), site.About);
        RefusedFor(await blogger.PostJson($"entries/{site.About}/checkpoints"), site.About);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE kind = 'checkpoint' AND entry_id = $1", Guid.Parse(site.About)));
    }

    [Fact]
    public async Task A_changeset_holding_a_page_outside_the_subtree_is_neither_published_nor_approved_by_the_limited_author()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        var changeset = await Cs.CreateAsync(host);
        (await blogger.PatchJson($"entries/{site.Post}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "In the campaign" } }))
            .Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, site.About, changeset, new JsonObject { ["heading"] = "About, edited" })).Expect(HttpStatusCode.OK);

        RefusedFor(await blogger.PostJson($"changesets/{changeset}/publish"), site.About);
        RefusedFor(await blogger.PostJson($"changesets/{changeset}/publish?dryRun=true"), site.About);

        // Approving: a person who stepped up, limited to /blog, can't approve a changeset reaching outside it.
        var approver = await ApproverAsync(host, site.Blog);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var hash = (string)(await Cs.GetAsync(host, changeset))["contentHash"]!;
        var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => host.Executor.ExecuteAsync(
            new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash }, new ExecutionOptions(approver), Ct));
        Assert.True(refused.Problem.Reason == "missingPermission", $"{refused.Problem.Reason}: {refused.Problem.Detail}");

        // Without the page outside, both work.
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{site.About}/remove")).Expect(HttpStatusCode.OK);
        if ((string?)(await Cs.GetAsync(host, changeset))["state"] == "open")
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        }
        hash = (string)(await Cs.GetAsync(host, changeset))["contentHash"]!;
        await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash }, new ExecutionOptions(approver), Ct);
        (await blogger.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// Where each entry is decides whether a limited approver's approval counts. That is read for all of them at once, wherever approvals are counted, so
    /// neither a view, a list, a schedule nor a publish asks the database more for a changeset, or a list, that holds more.
    /// </summary>
    [Fact]
    public async Task Counting_a_limited_approvers_approval_does_not_read_for_each_entry_or_changeset()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read is decided in the core, for both storages.");
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        var approvals = host.Services.GetRequiredService<IApprovalPolicy>().Options;
        var approver = await ApproverAsync(host, site.Blog);
        var sets = 0;
        async Task<string> ApprovedAsync(int size)
        {
            sets++;
            var changeset = await Cs.CreateAsync(host);
            approvals.Required = false;
            for (var i = 0; i < size; i++)
            {
                // A publish goes by the entries' ids, and how many of its deferred writes leave as one batch depends on what comes between them. Ids
                // in the order the entries are made give every changeset the same order, where the fake clock's ids would be in a random one.
                JsonObject With(JsonObject body)
                {
                    body["id"] = $"01900000-0000-7000-8000-{sets:x4}{i:x8}";
                    return body;
                }
                // New pages in the tree, pages moved further down in it, and stories, which hang under the blog through the site's settings.
                switch (i % 3)
                {
                    case 0:
                        await Entries.CreateAsync(host, With(Entries.LandingPage($"new-{size}-{sets}-{i}", $"Page {i}", "main", site.Post)).With("changeset", changeset));
                        break;
                    case 1:
                        var page = await Entries.CreateAndPublishAsync(host, With(Entries.LandingPage($"moved-{size}-{sets}-{i}", $"Page {i}", "main", site.Blog)));
                        (await host.Authoring.PostJson($"entries/{page}/move", new JsonObject { ["parent"] = site.Post, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
                        break;
                    default:
                        await Entries.CreateAsync(host, With(Routes.Story($"story-{size}-{sets}-{i}")).With("changeset", changeset));
                        break;
                }
            }
            approvals.Required = true;
            (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
            var hash = (string)(await Cs.GetAsync(host, changeset))["contentHash"]!;
            await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash }, new ExecutionOptions(approver), Ct);
            return changeset;
        }
        async Task<long> ListAsync() => await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
        {
            var items = (await host.Authoring.GetJson("changesets?state=approved")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.All(items, c => Assert.Equal("approved", (string?)c!["state"]));
            Assert.NotEmpty(items);
        });

        async Task<long[]> DecideAsync(HttpClient who, string changeset)
        {
            var at = new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") };
            return
            [
                await DerivedDraftRouteTests.RoundTripsAsync(host, async () => (await who.PostConfirmed($"changesets/{changeset}/schedule", at)).Expect(HttpStatusCode.OK)),
                await DerivedDraftRouteTests.RoundTripsAsync(host, async () => (await who.PostJson($"changesets/{changeset}/unschedule")).Expect(HttpStatusCode.OK)),
                await DerivedDraftRouteTests.RoundTripsAsync(host, async () => (await who.PostConfirmed($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK)),
            ];
        }

        var trips = new List<long[]>();
        foreach (var size in new[] { 6, 66 })
        {
            var changeset = await ApprovedAsync(size);
            long[] shown =
            [
                await DerivedDraftRouteTests.RoundTripsAsync(host, async () => Assert.True((bool)(await Cs.GetAsync(host, changeset))["review"]!["approved"]!)),
                await ListAsync(),
            ];
            // What scheduling, unscheduling and publishing it ask more for a limited publisher and an approval to count than without either.
            var limited = await DecideAsync(blogger, changeset);
            changeset = await ApprovedAsync(size);
            approvals.Required = false;
            var without = await DecideAsync(host.Authoring, changeset);
            trips.Add([.. shown, .. limited.Zip(without, (l, w) => l - w)]);
        }
        Assert.Equal(trips[0][..2], trips[1][..2]);
        // A read for each of the 60 entries more would add 60; the few left over are for a connection opened while one is counted.
        Assert.All(trips[0][2..].Zip(trips[1][2..], (few, many) => many - few), more => Assert.True(more <= 5, $"a changeset of 66 entries asked {more} round trips more than one of 6"));

        // A list of more changesets asks no more either.
        await ApprovedAsync(3);
        var one = await ListAsync();
        await ApprovedAsync(4);
        await ApprovedAsync(5);
        Assert.Equal(one, await ListAsync());
    }

    /// <summary>The blogger as a person who stepped up, whose right to approve holds under /blog alone.</summary>
    private static async Task<Actor> ApproverAsync(AroniaTestHost host, string blog)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, $2, $3, 'passkey', $4, $4, $5, $4, 'passkey')
            """, session, Blogger, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        var access = host.Services.GetRequiredService<AccessOptions>();
        return Actor.ForUser(Blogger, access, ["admin"])
            .WithGrants([new GrantedRole("viewer", GrantLimits.None), new GrantedRole("editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(blog) })], access)
            with { SessionId = session };
    }

    [Fact]
    public async Task A_field_permission_from_a_limited_grant_holds_only_where_the_grant_does()
    {
        const string Seo = "seo-limited@example.com";
        await using var host = await StartAsync(new()
        {
            ["Aronia:Access:Roles:seoOnly:0"] = "SeoPermission",
            [$"Aronia:Access:Grants:{Seo}:Roles:0"] = "editor",
        });
        var (author, root) = await Entries.DocsRootAsync(host);
        var inside = await Entries.CreateAndPublishAsync(host, Entries.Article("inside", "Inside", author, parent: root));
        var outside = await Entries.CreateAndPublishAsync(host, Entries.Article("outside", "Outside", author, parent: root));
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Seo,
            ["grants"] = new JsonArray(Grant("seoOnly", site: "docs", subtree: inside)),
        })).Expect(HttpStatusCode.Created);
        using var seo = host.CreateAuthoringClient(await TokenForAsync(host, Seo));
        JsonObject Patch(string title) => new() { ["locale"] = "en", ["set"] = new JsonObject { ["seo.title"] = title } };

        (await seo.PatchJson($"entries/{inside}", Patch("Found here"))).Expect(HttpStatusCode.OK);
        // The editor role writes the article outside, but the field's permission comes only from the limited grant.
        RefusedFor(await seo.PatchJson($"entries/{outside}?dryRun=true", Patch("Not here")), outside);
        RefusedFor(await seo.PatchJson($"entries/{outside}", Patch("Not here")), outside);
        (await seo.PatchJson($"entries/{outside}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Other fields are fine" } }))
            .Expect(HttpStatusCode.OK);
        // Nor in a version of the draft with that value.
        JsonObject Checkpoint(string title) => new() { ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["seo.title"] = title } };
        RefusedFor(await seo.PostJson($"entries/{outside}/checkpoints?dryRun=true", Checkpoint("Not here")), outside);
        RefusedFor(await seo.PostJson($"entries/{outside}/checkpoints", Checkpoint("Not here")), outside);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE kind = 'checkpoint' AND reason = 'save' AND entry_id = $1", Guid.Parse(outside)));
        (await seo.PostJson($"entries/{outside}/checkpoints", new JsonObject { ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["heading"] = "Fine" } })).Expect(HttpStatusCode.Created);
        (await seo.PostJson($"entries/{inside}/checkpoints", Checkpoint("Kept here"))).Expect(HttpStatusCode.Created);
        // Nor at birth outside it.
        RefusedFor(await seo.PostJson("entries", Entries.Article("born", "Born", author, parent: root,
            extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "At birth" } })));
        (await seo.PostJson("entries", Entries.Article("born-inside", "Born", author, parent: inside,
            extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "At birth" } }))).Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Nobody_gives_a_grant_wider_than_one_they_hold()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Lead,
            ["grants"] = new JsonArray(Grant("editor", site: "main", subtree: site.Blog)),
        })).Expect(HttpStatusCode.Created);
        using var lead = host.CreateAuthoringClient(await TokenForAsync(host, Lead));

        // The same grant, and a narrower one (a page under /blog), are the lead's to give.
        (await lead.PutJson($"users/{Blogger}/roles", new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(Grant("editor", "main", site.Blog)) }))
            .Expect(HttpStatusCode.OK);
        var narrowed = (await lead.PutJson($"users/{Blogger}/roles", new JsonObject
        {
            ["roles"] = new JsonArray(),
            ["grants"] = new JsonArray(Grant("editor", "main", site.Post), Grant("editor", "main", site.Blog, types: ["landingPage"])),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(narrowed["roles"]!.AsArray(), r => (string?)r!["limits"]?["subtree"] == site.Post);

        // Wider: the whole site, every site, another subtree, or a role the lead holds nowhere.
        foreach (var wider in new[]
        {
            new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(Grant("editor", "main")) },
            new JsonObject { ["roles"] = new JsonArray("editor") },
            new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(Grant("editor", "main", site.About)) },
            new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(Grant("admin", "main", site.Post)) },
        })
        {
            (await lead.PutJson($"users/{Blogger}/roles", wider)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        }
        // The blogger's grants are as the lead left them.
        var roles = (await host.Authoring.GetJson($"users/{Blogger}")).Expect(HttpStatusCode.OK).Json["roles"]!.AsArray();
        Assert.Contains(roles, r => (string?)r!["role"] == "editor" && (string?)r["limits"]?["subtree"] == site.Post);
        Assert.DoesNotContain(roles, r => (string?)r!["role"] == "editor" && r["limits"] is null);

        // A limit that names something the model doesn't have is bad input.
        (await host.Authoring.PutJson($"users/{Blogger}/roles", new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(Grant("editor", "nowhere")) }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PutJson($"users/{Blogger}/roles", new JsonObject { ["roles"] = new JsonArray(), ["grants"] = new JsonArray(Grant("editor", "main", site.Settings)) }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_site_limit_narrows_reading_and_access_mine_shows_the_limits()
    {
        await using var host = await StartAsync(new()
        {
            [$"Aronia:Access:Grants:{Blogger}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Blogger}:Site"] = "main",
        });
        var site = await SiteAsync(host);
        var (author, docsRoot) = await Entries.DocsRootAsync(host);
        using var blogger = host.CreateAuthoringClient(await TokenForAsync(host, Blogger));

        (await blogger.GetJson($"entries/{site.About}")).Expect(HttpStatusCode.OK);
        // An entry of no site is readable; one of another site isn't there at all.
        (await blogger.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK);
        (await blogger.GetJson($"entries/{docsRoot}")).Expect(HttpStatusCode.NotFound);
        (await blogger.GetJson("sites/docs/tree")).Expect(HttpStatusCode.NotFound);
        var found = (await blogger.GetJson("entries?limit=100")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(found, e => (string?)e!["id"] == docsRoot);
        Assert.Contains(found, e => (string?)e!["id"] == site.About);

        // Writing an entry of no site needs a grant without a site limit.
        RefusedFor(await blogger.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Ada" } }), author);

        var mine = (await blogger.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["main"], mine["sites"]!.AsArray().Select(s => (string?)s!["site"]));
        var pages = mine["sites"]![0]!["types"]!.AsArray().First(t => (string?)t!["type"] == "landingPage")!;
        Assert.Contains("content.write", JsonAssert.Strings(pages["permissions"]));
        Assert.DoesNotContain("users.manage", JsonAssert.Strings(mine["permissions"]));
    }

    [Fact]
    public async Task Access_mine_lists_subtree_grants_per_type()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        var mine = (await blogger.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        var pages = mine["sites"]!.AsArray().First(s => (string?)s!["site"] == "main")!["types"]!.AsArray().First(t => (string?)t!["type"] == "landingPage")!;
        Assert.DoesNotContain("content.write", JsonAssert.Strings(pages["permissions"]));
        var limited = Assert.Single(pages["limited"]!.AsArray());
        Assert.Equal(site.Blog, (string?)limited!["subtree"]);
        Assert.Contains("content.write", JsonAssert.Strings(limited["permissions"]));
    }

    [Fact]
    public async Task Entries_get_and_the_tree_say_what_a_limited_reader_may_change_where_each_page_is()
    {
        // M21-B: the admin shows pages outside an actor's limits read-only from these answers (docs/spec/13-admin.md).
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);

        var post = (await blogger.GetJson($"entries/{site.Post}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!;
        Assert.Contains("content.write", JsonAssert.Strings(post["variant"]));
        Assert.Contains("content.publish", JsonAssert.Strings(post["invariant"]));
        var about = (await blogger.GetJson($"entries/{site.About}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!;
        Assert.Empty(JsonAssert.Strings(about["variant"]));
        Assert.Empty(JsonAssert.Strings(about["invariant"]));

        var tree = (await blogger.GetJson("sites/main/tree?depth=5")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        JsonNode Rights(string id) => tree.First(i => (string?)i!["id"] == id)!["rights"]!;
        Assert.Contains("content.write", JsonAssert.Strings(Rights(site.Blog)["variant"]));
        Assert.Contains("content.write", JsonAssert.Strings(Rights(site.Post)["variant"]));
        Assert.Empty(JsonAssert.Strings(Rights(site.About)["variant"]));
        Assert.Empty(JsonAssert.Strings(Rights(site.Home)["variant"]));

        // In a changeset that moves the post out of /blog, it is outside there (the layer read decides).
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"entries/{site.Post}/move", new JsonObject { ["parent"] = site.About, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        var moved = (await blogger.GetJson($"entries/{site.Post}?changeset={changeset}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!;
        Assert.Empty(JsonAssert.Strings(moved["variant"]));

        // Without a limited grant nothing is said (access.mine's permissions hold everywhere).
        Assert.Null((await host.Authoring.GetJson($"entries/{site.About}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]);
        Assert.DoesNotContain((await host.Authoring.GetJson("sites/main/tree")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray(), i => i!["rights"] is not null);
    }

    [Fact]
    public async Task Access_mine_and_rights_say_where_a_new_entry_and_a_copy_can_be_made_as_the_operations_decide()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        var otherPost = await Entries.CreateAsync(host, Entries.LandingPage("second", "Letters", site: "main", parent: site.Post));

        async Task<JsonNode> CreateAsync(HttpClient client, string? of, string type)
        {
            var mine = (await client.GetJson("access")).Expect(HttpStatusCode.OK).Json;
            var types = of is null ? mine["unsited"]! : mine["sites"]!.AsArray().First(s => (string?)s!["site"] == of)!["types"]!;
            return types.AsArray().First(t => (string?)t!["type"] == type)!["create"]!;
        }
        static string Of(JsonNode create) => (bool)create["anywhere"]! ? "anywhere" : string.Join(' ', JsonAssert.Strings(create["under"])) is { Length: > 0 } under ? under : "nowhere";
        async Task<bool> MakesAsync(HttpClient client, JsonObject entry) => (await client.PostJson("entries?dryRun=true", entry)).Status != HttpStatusCode.Forbidden;
        static JsonObject Story() => new() { ["type"] = "story", ["site"] = "main", ["fields"] = new JsonObject { ["heading"] = "News", ["slug"] = "news", ["publishedOn"] = "2027-03-01" } };

        // An editor of one section: pages under it, and what is mounted there. Nothing that belongs to no site.
        Assert.Equal(site.Blog, Of(await CreateAsync(blogger, "main", "landingPage")));
        Assert.Equal("anywhere", Of(await CreateAsync(blogger, "main", "story")));
        Assert.Equal("nowhere", Of(await CreateAsync(blogger, null, "author")));
        Assert.True(await MakesAsync(blogger, Entries.LandingPage("new", site: "main", parent: site.Post)));
        Assert.False(await MakesAsync(blogger, Entries.LandingPage("new", site: "main", parent: site.About)));
        Assert.True(await MakesAsync(blogger, Story()));
        Assert.False(await MakesAsync(blogger, Entries.Author("Kari")));

        // A copy goes beside its original: not of the section's own top page, which hangs outside it.
        foreach (var (entry, may) in new[] { (site.Post, true), (site.Blog, false), (site.About, false), (site.Settings, false) })
        {
            Assert.Equal(may, (bool)(await blogger.GetJson($"entries/{entry}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!["duplicate"]!);
            Assert.Equal(may, (await blogger.PostJson($"entries/{entry}/duplicate?dryRun=true")).Status == HttpStatusCode.Created);
        }

        // The pages to choose among: the section and all under it, drafts too, by any words.
        async Task<string[]> WithinAsync(string more = "") =>
            [.. (await blogger.GetJson($"entries?within={site.Blog}{more}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!).Order(StringComparer.Ordinal)];
        string[] section = [.. new[] { site.Blog, site.Post, otherPost }.Order(StringComparer.Ordinal)];
        Assert.Equal(section, await WithinAsync());
        Assert.Equal(section, await WithinAsync("&sort=-updatedAt"));
        Assert.Equal(section, await WithinAsync("&sort=title"));
        Assert.Equal([otherPost], await WithinAsync("&q=letter&site=main"));
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"entries/{site.Post}/move", new JsonObject { ["parent"] = site.About, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.Equal([site.Blog], await WithinAsync($"&changeset={changeset}"));
        Assert.Equal([site.Blog], await WithinAsync($"&changeset={changeset}&sort=title"));
        (await blogger.GetJson($"entries?within={site.Blog}&parent={site.Blog}")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await blogger.GetJson($"entries?within={site.Settings}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");

        async Task<HttpClient> AsAsync(string user, JsonObject grant)
        {
            (await host.Authoring.PostJson("users", new JsonObject { ["email"] = user, ["grants"] = new JsonArray(grant) })).Expect(HttpStatusCode.Created);
            return host.CreateAuthoringClient(await TokenForAsync(host, user));
        }
        // An editor of one site: anything there, and nothing shared.
        using var ofSite = await AsAsync("site@example.com", Grant("editor", site: "main"));
        Assert.Equal("anywhere", Of(await CreateAsync(ofSite, "main", "landingPage")));
        Assert.Equal("nowhere", Of(await CreateAsync(ofSite, null, "author")));
        Assert.False(await MakesAsync(ofSite, Entries.Author("Kari")));
        // An editor of one type: that type everywhere, and no other.
        using var ofType = await AsAsync("type@example.com", Grant("editor", types: ["author"]));
        Assert.Equal("anywhere", Of(await CreateAsync(ofType, null, "author")));
        Assert.Equal("nowhere", Of(await CreateAsync(ofType, "main", "landingPage")));
        Assert.True(await MakesAsync(ofType, Entries.Author("Kari")));
        Assert.False(await MakesAsync(ofType, Entries.LandingPage("new", site: "main")));
        // A section that takes no pages is no place for one, and one that takes them only under others is.
        async Task<string> PageAsync(string type, string? parent) => await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = type, ["site"] = "main", ["parent"] = parent, ["fields"] = new JsonObject { ["heading"] = type },
        });
        var (legal, folder) = (await PageAsync("legalPage", site.About), await PageAsync("folderPage", null));
        using var ofLegal = await AsAsync("legal@example.com", Grant("editor", site: "main", subtree: legal));
        using var ofFolder = await AsAsync("folder@example.com", Grant("editor", site: "main", subtree: folder));
        Assert.Equal("nowhere", Of(await CreateAsync(ofLegal, "main", "landingPage")));
        Assert.Equal(folder, Of(await CreateAsync(ofFolder, "main", "landingPage")));
        Assert.Equal(folder, Of(await CreateAsync(ofFolder, "main", "legalPage")));
        // One limited to a language changes no shared part, so makes nothing.
        var nb = Grant("editor", site: "main");
        nb["locales"] = new JsonArray("en");
        using var ofLocale = await AsAsync("locale@example.com", nb);
        Assert.Equal("nowhere", Of(await CreateAsync(ofLocale, "main", "story")));
        // Their own entries alone: a new one is theirs, and so is a copy.
        var own = Grant("editor", site: "main");
        own["ownOnly"] = true;
        using var ofOwn = await AsAsync("own@example.com", own);
        Assert.Equal("anywhere", Of(await CreateAsync(ofOwn, "main", "landingPage")));
        Assert.True((bool)(await ofOwn.GetJson($"entries/{site.About}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!["duplicate"]!);
        (await ofOwn.PostJson($"entries/{site.About}/duplicate?dryRun=true")).Expect(HttpStatusCode.Created);

        // Without a limited grant nothing is said.
        var everything = (await host.Authoring.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain("\"create\":", everything.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Access_mine_says_where_a_new_entry_can_be_made_in_the_changeset_asked_for()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        async Task<string> MountAsync(string changeset, string page)
        {
            (await host.Authoring.PatchJson($"entries/{site.Settings}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["newsPage"] = new JsonObject { ["id"] = page } } })).Expect(HttpStatusCode.OK);
            return changeset;
        }
        // Both answers: what access.mine says, and what entries.create does.
        async Task IsAsync(bool may, string? changeset)
        {
            var mine = (await blogger.GetJson("access" + (changeset is null ? "" : $"?changeset={changeset}"))).Expect(HttpStatusCode.OK).Json;
            var story = mine["sites"]!.AsArray().First(s => (string?)s!["site"] == "main")!["types"]!.AsArray().First(t => (string?)t!["type"] == "story")!;
            Assert.Equal(may, (bool)story["create"]!["anywhere"]!);
            var entry = new JsonObject { ["type"] = "story", ["site"] = "main", ["fields"] = new JsonObject { ["heading"] = "News", ["slug"] = "news", ["publishedOn"] = "2027-03-01" } };
            entry[changeset is null ? "target" : "changeset"] = changeset ?? "shared";
            Assert.Equal(may ? HttpStatusCode.Created : HttpStatusCode.Forbidden, (await blogger.PostJson("entries?dryRun=true", entry)).Status);
        }

        // Mounted in the section, and moved out of it in a changeset: the mount itself, or the page it is.
        var elsewhere = await MountAsync(await Cs.CreateAsync(host), site.About);
        await IsAsync(true, null);
        await IsAsync(false, elsewhere);
        var moved = await MountAsync(await Cs.CreateAsync(host), site.Post);
        await IsAsync(true, moved);
        (await host.Authoring.PostJson($"entries/{site.Post}/move", new JsonObject { ["parent"] = site.About, ["changeset"] = moved })).Expect(HttpStatusCode.OK);
        await IsAsync(false, moved);

        // Outside the section, and mounted in it only in a changeset.
        (await host.Authoring.PatchJson($"entries/{site.Settings}", new JsonObject { ["set"] = new JsonObject { ["newsPage"] = new JsonObject { ["id"] = site.About } } })).Expect(HttpStatusCode.OK);
        var into = await MountAsync(await Cs.CreateAsync(host), site.Blog);
        await IsAsync(false, null);
        await IsAsync(true, into);

        // One that isn't there, and one of a site they don't read, are as unknown as anywhere.
        var hidden = await Cs.CreateAsync(host);
        var away = Entries.LandingPage("away", site: "docs");
        away["changeset"] = hidden;
        (await host.Authoring.PostJson("entries", away)).Expect(HttpStatusCode.Created);
        const string OfMain = "main@example.com";
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = OfMain, ["grants"] = new JsonArray(Grant("editor", site: "main")) })).Expect(HttpStatusCode.Created);
        using var ofMain = host.CreateAuthoringClient(await TokenForAsync(host, OfMain));
        foreach (var unknown in new[] { Guid.NewGuid().ToString(), hidden })
        {
            (await ofMain.GetJson($"access?changeset={unknown}")).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
        }
        (await host.Authoring.GetJson($"access?changeset={hidden}")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Entries_get_says_a_grant_limited_to_a_site_changes_no_shared_entry_and_a_grant_without_a_site_does()
    {
        // shared entries are their own place; the admin opens one read-only from sys.rights.
        await using var host = await StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Blogger,
            ["grants"] = new JsonArray(Grant("editor", site: "main")),
        })).Expect(HttpStatusCode.Created);
        using var blogger = host.CreateAuthoringClient(await TokenForAsync(host, Blogger));

        var rights = (await blogger.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!;
        Assert.Empty(JsonAssert.Strings(rights["variant"]));
        Assert.Empty(JsonAssert.Strings(rights["invariant"]));

        (await host.Authoring.PutJson($"users/{Blogger}/roles", new JsonObject
        {
            ["roles"] = new JsonArray(),
            ["grants"] = new JsonArray(Grant("editor", site: "main"), Grant("editor", types: ["author"])),
        })).Expect(HttpStatusCode.OK);
        using var widened = host.CreateAuthoringClient(await TokenForAsync(host, Blogger));
        var after = (await widened.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!;
        Assert.Contains("content.write", JsonAssert.Strings(after["variant"]));
        Assert.Contains("content.write", JsonAssert.Strings(after["invariant"]));
    }

    [Fact]
    public async Task Content_visibility_from_a_limited_grant_holds_only_under_its_subtree()
    {
        // M20 × M21: content.visibility is a content permission, so a grant's limits narrow it as they narrow writing
        // (docs/spec/09-security.md#grant-limits-m21): entries.setVisibility where the entry is, and a widening move or
        // publish where the page will be.
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:publisher:0"] = "content.read",
            ["Aronia:Access:Roles:publisher:1"] = "content.write",
            ["Aronia:Access:Roles:publisher:2"] = "content.publish",
        });
        var site = await SiteAsync(host);
        // Writing and publishing anywhere in the site; content.visibility (the editor role) only under /blog.
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Blogger,
            ["grants"] = new JsonArray(Grant("publisher", site: "main"), Grant("editor", site: "main", subtree: site.Blog)),
        })).Expect(HttpStatusCode.Created);
        using var blogger = host.CreateAuthoringClient(await TokenForAsync(host, Blogger));
        var members = () => new JsonObject { ["visibility"] = new JsonArray("members") };

        // entries.setVisibility: inside the subtree, now and in a changeset; outside it refused, naming the entry.
        (await blogger.PostJson($"entries/{site.Post}/visibility", members())).Expect(HttpStatusCode.OK);
        var mine = (string)(await blogger.PostJson("changesets", new JsonObject { ["title"] = "Mine" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await blogger.PostConfirmed($"entries/{site.Post}/visibility", new JsonObject { ["visibility"] = new JsonArray("public"), ["changeset"] = mine }))
            .Expect(HttpStatusCode.OK);
        RefusedFor(await blogger.PostJson($"entries/{site.About}/visibility", members()), site.About);
        var inChangeset = members();
        inChangeset["changeset"] = mine;
        RefusedFor(await blogger.PostJson($"entries/{site.About}/visibility", inChangeset), site.About);

        // A members-only page under /about.
        (await host.Authoring.PostJson($"entries/{site.About}/visibility", members())).Expect(HttpStatusCode.OK);
        var hidden = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("hidden", site: "main", parent: site.About));

        // A move that makes it public: refused under the front page (outside the subtree), allowed under /blog.
        RefusedFor(await blogger.PostConfirmed($"entries/{hidden}/move", new JsonObject { ["parent"] = site.Home, ["changeset"] = mine }), hidden);
        (await blogger.PostConfirmed($"entries/{hidden}/move", new JsonObject { ["parent"] = site.Blog, ["changeset"] = mine })).Expect(HttpStatusCode.OK);

        // Publishing a changeset someone else moved it in: the same, where the page will be.
        var toHome = await Cs.CreateAsync(host, "To the front page");
        (await host.Authoring.PostConfirmed($"entries/{hidden}/move", new JsonObject { ["parent"] = site.Home, ["changeset"] = toHome })).Expect(HttpStatusCode.OK);
        RefusedFor(await blogger.PostConfirmed($"changesets/{toHome}/publish"), hidden);
        var toBlog = await Cs.CreateAsync(host, "To the blog");
        (await host.Authoring.PostConfirmed($"entries/{hidden}/move", new JsonObject { ["parent"] = site.Blog, ["changeset"] = toBlog })).Expect(HttpStatusCode.OK);
        (await blogger.PostConfirmed($"changesets/{toBlog}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("public", (await Database.ScalarTextAsync(host, "SELECT effective_visibility FROM aronia.entries WHERE id = $1::uuid", hidden))!);
    }

    [Fact]
    public async Task Entries_published_together_each_need_the_grant_and_the_refusal_names_the_one_outside()
    {
        await using var host = await StartAsync();
        var site = await SiteAsync(host);
        using var blogger = await BloggerAsync(host, site);
        foreach (var id in new[] { site.Post, site.About })
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited" } })).Expect(HttpStatusCode.OK);
        }
        // About has something to publish, home has nothing: both are outside /blog.
        var refused = (await blogger.PostJson($"entries/{site.Post}/publish", new JsonObject { ["with"] = new JsonArray(site.About, site.Home) }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal([(site.About, "missingPermission"), (site.Home, "missingPermission")], refused["errors"]!.AsArray().Select(e => ((string)e!["entry"]!, (string)e["code"]!)));
        (await blogger.PostJson($"entries/{site.Post}/publish", new JsonObject { ["with"] = new JsonArray(site.Blog) })).Expect(HttpStatusCode.OK);
        Assert.Single((await host.Authoring.GetJson($"entries/{site.About}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
    }
}
