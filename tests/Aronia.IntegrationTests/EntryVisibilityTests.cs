using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Entry visibility (M20-A, docs/spec/09-security.md#visibility-m20, ADR 0032): drafted and published like a placement,
/// narrowing down the tree, read through the engine's filter on every path, and said as <c>restricted</c> on a direct read.
/// </summary>
public sealed class EntryVisibilityTests
{
    private static void Bearer(HttpRequestMessage request, string token) => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static Action<HttpRequestMessage> As(string token, string? visitor = null) => r =>
    {
        Bearer(r, token);
        if (visitor is not null)
        {
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", visitor);
        }
    };

    private static async Task<string> ReadTokenAsync(AroniaTestHost host, string site, params string[] groups) =>
        (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = site, ["groups"] = new JsonArray([.. groups.Select(g => (JsonNode)g)]),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;

    private static Task<long> CountAsync(AroniaTestHost host, string sql, params object[] args) => Database.ScalarAsync(host, sql, args);

    private static async Task<(string Home, string Section, string Child)> TreeAsync(AroniaTestHost host)
    {
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var section = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("members", "Members", site: "main", parent: home));
        var child = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("guide", "Guide", site: "main", parent: section));
        return (home, section, child);
    }

    private static async Task<string> EffectiveAsync(AroniaTestHost host, string entry) =>
        (await Database.ScalarTextAsync(host, "SELECT effective_visibility FROM aronia.entries WHERE id = $1::uuid", entry))!;

    [Fact]
    public async Task A_section_made_members_only_narrows_its_subtree_and_direct_reads_say_restricted()
    {
        await using var host = await Hosts.StartAsync();
        var (home, section, child) = await TreeAsync(host);

        // Narrowing needs no confirming; the dry run lists the pages whose effective visibility changes.
        var dry = (await host.Authoring.PostJson($"entries/{section}/visibility?dryRun=true", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        var pages = dry.Json["visibility"]!["pages"]!.AsArray().Select(p => (string)p!["entry"]!).ToList();
        Assert.Equal([section, child], pages);
        Assert.False((bool)dry.Json["visibility"]!["widens"]!);
        (await host.Authoring.PostJson($"entries/{section}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        Assert.Equal("members", await EffectiveAsync(host, section));
        Assert.Equal("members", await EffectiveAsync(host, child));
        Assert.Equal("public", await EffectiveAsync(host, home));
        Assert.Equal(0, await CountAsync(host, "SELECT count(*) FROM aronia.published_documents d JOIN aronia.entries e ON e.id = d.entry_id WHERE d.visibility <> e.effective_visibility"));

        // Anonymous: a direct read says restricted (401), with the visibility it needs; listings and trees leave them out.
        var anonymous = (await host.Query.GetJson($"entries/{child}?site=main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
        Assert.Equal("[[\"members\"]]", anonymous["visibility"]!.ToJsonString());
        (await host.Query.GetJson("sites/main/resolve?path=/members/guide")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
        var tree = (await host.Query.GetJson("sites/main/tree")).Expect(HttpStatusCode.OK);
        Assert.Equal([home], tree.Json["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList());

        // A read token with the group reads them; narrowed to a visitor in no group (signed in) it is 403; a group the
        // token doesn't hold is refused.
        var token = await ReadTokenAsync(host, "main", "members", "staff");
        (await host.Query.GetJson($"entries/{child}?site=main", As(token))).Expect(HttpStatusCode.OK);
        var member = (await host.Query.GetJson($"entries/{child}?site=main", As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.Contains("Aronia-Visitor-Groups", member.Header("Vary")!, StringComparison.Ordinal);
        Assert.True(member.Response.Headers.CacheControl!.Private);
        (await host.Query.GetJson($"entries/{child}?site=main", As(token, "staff"))).Problem(HttpStatusCode.Forbidden, "refused", "restricted");
        (await host.Query.GetJson($"entries/{child}?site=main", As(token, "signedIn"))).Problem(HttpStatusCode.Forbidden, "refused", "restricted");
        (await host.Query.GetJson($"entries/{child}?site=main", As(token, "vip"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var memberTree = (await host.Query.GetJson("sites/main/tree", As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.Equal([home, section, child], memberTree.Json["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList());

        // GraphQL says it in extensions.code.
        var graphql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = $$"""{ entry(id: "{{child}}", site: "main") { id } }""" })).Expect(HttpStatusCode.OK);
        Assert.Equal("restricted", (string?)graphql.Json["errors"]![0]!["extensions"]!["code"]);

        // A page created under the section is members-only without anyone setting it.
        var later = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("later", "Later", site: "main", parent: section));
        Assert.Equal("members", await EffectiveAsync(host, later));
        (await host.Query.GetJson($"entries/{later}?site=main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");

        // A child narrowed further needs both; widening the section back needs the dry run's confirm token, and the child
        // keeps its own.
        (await host.Authoring.PostJson($"entries/{child}/visibility", new JsonObject { ["visibility"] = new JsonArray("staff") })).Expect(HttpStatusCode.OK);
        Assert.Equal("members&staff", await EffectiveAsync(host, child));
        (await host.Query.GetJson($"entries/{child}?site=main", As(token, "members"))).Problem(HttpStatusCode.Forbidden, "refused", "restricted");
        (await host.Query.GetJson($"entries/{child}?site=main", As(token, "members, staff"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{section}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") }))
            .Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        (await host.Authoring.PostConfirmed($"entries/{section}/visibility", new JsonObject { ["visibility"] = new JsonArray("public") })).Expect(HttpStatusCode.OK);
        Assert.Equal("public", await EffectiveAsync(host, section));
        Assert.Equal("staff", await EffectiveAsync(host, child));
        Assert.Equal("public", await EffectiveAsync(host, later));
        (await host.Query.GetJson($"entries/{later}?site=main")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_visibility_change_in_a_changeset_applies_when_it_publishes_and_moves_take_the_new_parents()
    {
        await using var host = await Hosts.StartAsync();
        var (home, section, child) = await TreeAsync(host);
        var other = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", "Other", site: "main", parent: home));
        var cs = await Cs.CreateAsync(host, "Members area");
        (await host.Authoring.PostJson($"entries/{section}/visibility", new JsonObject { ["visibility"] = new JsonArray("members"), ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        Assert.Equal("public", await EffectiveAsync(host, child));
        (await host.Query.GetJson($"entries/{child}?site=main")).Expect(HttpStatusCode.OK);
        var view = (await host.Authoring.GetJson($"entries/{section}?changeset={cs}")).Expect(HttpStatusCode.OK);
        Assert.Equal("[\"members\"]", view.Json["sys"]!["visibility"]!.ToJsonString());

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("members", await EffectiveAsync(host, section));
        Assert.Equal("members", await EffectiveAsync(host, child));
        (await host.Query.GetJson($"entries/{child}?site=main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");

        // A move out of the section takes the new parent's: public again.
        (await host.Authoring.PostConfirmed($"entries/{child}/move", new JsonObject { ["parent"] = other })).Expect(HttpStatusCode.OK);
        Assert.Equal("public", await EffectiveAsync(host, child));
        (await host.Query.GetJson($"entries/{child}?site=main")).Expect(HttpStatusCode.OK);
        // And back under it, members-only.
        (await host.Authoring.PostConfirmed($"entries/{child}/move", new JsonObject { ["parent"] = section })).Expect(HttpStatusCode.OK);
        Assert.Equal("members", await EffectiveAsync(host, child));
        Assert.True(await CountAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'entry.visibilityChanged' AND entry_id = $1::uuid", child) >= 3);
    }

    [Fact]
    public async Task A_required_reference_can_not_point_to_something_fewer_readers_may_read()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        await Entries.CreateAndPublishAsync(host, Entries.Article("public-article", "Public", author, parent: root));

        // The author is required by a public article: making it members-only is refused, listing the referrer.
        var refused = (await host.Authoring.PostJson($"entries/{author}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenceRestricted");
        Assert.Contains("requires it", (string?)refused["detail"], StringComparison.Ordinal);

        // A members-only author for a new article: the article can't be public, but it can be members-only.
        var hidden = await Entries.CreateAndPublishAsync(host, Entries.Author("Nora"));
        var body = Entries.Article("members-article", "Members", hidden, parent: root);
        body["visibility"] = new JsonArray("members");
        var created = (string)(await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{hidden}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{created}/publish", new JsonObject { ["locales"] = new JsonArray("en"), ["invariant"] = true })).Expect(HttpStatusCode.OK);
        var publicOne = await Entries.CreateAsync(host, Entries.Article("public-two", "Public two", hidden, parent: root));
        (await host.Authoring.PostJson($"entries/{publicOne}/publish", new JsonObject { ["locales"] = new JsonArray("en"), ["invariant"] = true }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenceRestricted");
    }

    [Theory]
    [InlineData("medlemmør")]
    [InlineData("会員")]
    public async Task Visibility_group_names_are_ascii_only_and_a_refusal_names_the_group(string name)
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p", "P", site: "main"));
        var visibility = (await host.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["visibility"] = new JsonArray(name) }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains(name, (string?)visibility["detail"], StringComparison.Ordinal);
        var token = (await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "main", ["groups"] = new JsonArray(name),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains(name, (string?)token["detail"], StringComparison.Ordinal);
        var scopes = host.Services.GetRequiredService<Aronia.Reading.ReadScopes>();
        var visitor = await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(async () =>
            await scopes.CreateAsync(new Aronia.Reading.ReadRequest { Site = "main", VisitorGroups = [name] }, CancellationToken.None));
        Assert.Contains(name, visitor.Problem.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Visibility_names_only_declared_groups()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("p", "P", site: "main"));
        (await host.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["visibility"] = new JsonArray("vip") })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["visibility"] = new JsonArray("public", "members") })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Typo", ["site"] = "main", ["groups"] = new JsonArray("memebrs") }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }
}
