using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aronia.Query;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>Fixes from the M4-A verification: the local identity, private caching, the feed, operators, cursors, null order, visibility, agents' deletes, preview tokens.</summary>
public sealed class QueryFixTests
{
    private static void Bearer(HttpRequestMessage r, string token) => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static List<string> Ids(JsonObject list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    [Fact]
    public async Task The_development_token_is_refused_for_a_foreign_host_origin_or_cross_site_request()
    {
        await using var host = await Hosts.StartAsync();
        (await host.Authoring.GetJson("operations")).Expect(HttpStatusCode.OK);
        // DNS rebinding: a foreign name pointed at 127.0.0.1.
        (await host.Authoring.GetJson("operations", r => r.Headers.Host = "evil.example.com")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await host.Authoring.GetJson("operations", r => r.Headers.Add("Origin", "https://evil.example.com"))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await host.Authoring.GetJson("operations", r => r.Headers.Add("Sec-Fetch-Site", "cross-site"))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await host.Authoring.GetJson("operations", r => r.Headers.Add("Origin", "http://localhost:3000"))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Responses_read_with_a_token_or_from_a_private_site_are_never_publicly_cacheable()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:PrivateSites:0"] = "main" });
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var docs = (await host.Query.GetJson("entries?site=docs&type=author")).Expect(HttpStatusCode.OK);
        Assert.True(docs.Response.Headers.CacheControl!.Public);

        var docsToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Docs", ["site"] = "docs" })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var mainToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Main", ["site"] = "main" })).Expect(HttpStatusCode.Created).Json["secret"]!;
        // Public content of a public site, read with a token: still private (the token may unlock more next time).
        var withToken = (await host.Query.GetJson("entries?site=docs&type=author", r => Bearer(r, docsToken))).Expect(HttpStatusCode.OK);
        Assert.True(withToken.Response.Headers.CacheControl!.Private);
        Assert.False(withToken.Response.Headers.CacheControl.Public);
        var privateSite = (await host.Query.GetJson("entries?site=main&type=author", r => Bearer(r, mainToken))).Expect(HttpStatusCode.OK);
        Assert.True(privateSite.Response.Headers.CacheControl!.Private);
        Assert.Contains("Authorization", privateSite.Response.Headers.Vary);
    }

    [Fact]
    public async Task The_feed_lists_only_the_sites_own_entries_and_shared_ones()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var mainPage = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var docsPage = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        // The feed reads the event log, whose horizon other tests' transactions can hold back for a moment: poll until
        // both entries are there, and take the cursor after them.
        var (ids, next) = await FeedUntilAsync(host, null, seen => seen.Contains(docsPage) && seen.Contains(author));
        Assert.DoesNotContain(mainPage, ids);
        (await host.Authoring.PostJson($"entries/{mainPage}/unpublish")).Expect(HttpStatusCode.OK);
        // A docs entry published after the unpublish marks how far the feed has read.
        var marker = await Entries.CreateAndPublishAsync(host, Entries.Author("Marker"));
        var (again, _) = await FeedUntilAsync(host, next, seen => seen.Contains(marker));
        Assert.DoesNotContain(mainPage, again);
    }

    private static async Task<(List<string> Ids, string Next)> FeedUntilAsync(AroniaTestHost host, string? since, Func<List<string>, bool> done)
    {
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var ids = new List<string>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var feed = (await host.Query.GetJson("feed?site=docs" + (since is null ? "" : "&since=" + Uri.EscapeDataString(since)))).Expect(HttpStatusCode.OK).Json;
            ids.AddRange(feed["items"]!.AsArray().Select(i => (string)i!["id"]!));
            since = (string)feed["next"]!;
            if (done(ids))
            {
                return (ids, since);
            }
            if (!(bool)feed["more"]!)
            {
                throw new InvalidOperationException("The feed didn't catch up: " + string.Join(", ", ids));
            }
            Assert.True(DateTime.UtcNow < deadline, "The feed didn't catch up: " + string.Join(", ", ids));
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task Every_documented_operator_runs_on_system_and_content_fields()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "a", "b");
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "News" } });
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("full", "Full", site: "main", parent: root, extra: new JsonObject
        {
            ["summary"] = "Hello there", ["readingMinutes"] = 5, ["featured"] = true, ["eventStart"] = "2027-03-01T09:00:00Z", ["price"] = "12.5",
            ["status"] = "published", ["keywords"] = new JsonArray("cms", "headless"), ["alias"] = "full-page",
        }));
        var cases = new List<(string Query, bool Matches)>
        {
            ("where[type]=landingPage", true), ("where[type][ne]=landingPage", false), ("where[type][in]=landingPage,tag", true), ("where[type][nin]=landingPage", false),
            ("where[locale]=en", true), ("where[locale][ne]=en", false), ("where[locale][in]=en", true), ("where[locale][nin]=en", false),
            ($"where[parent]={root}", true), ($"where[parent][ne]={root}", false), ($"where[parent][in]={root},{pages[0]}", true), ($"where[parent][nin]={root}", false),
            ("where[parent][exists]=true", true), ("where[parent][exists]=false", false),
            ($"where[ancestor]={root}", true),
            ("where[publishedAt][gte]=2027-01-01", true), ("where[publishedAt][lt]=2027-01-01", false), ("where[updatedAt][gt]=2027-01-01", true),
            ("where[createdAt][lte]=2030-01-01", true), ("where[firstPublishedAt][ne]=2000-01-01", true), ("where[publishedAt][eq]=2000-01-01", false),
        };
        var content = new List<(string Query, bool Matches)>
        {
            ("where[summary]=Hello there", true), ("where[summary][ne]=Hello there", false), ("where[summary][in]=Hello there,x", true), ("where[summary][nin]=x", true),
            ("where[summary][gt]=A", true), ("where[summary][gte]=Hello there", true), ("where[summary][lt]=A", false), ("where[summary][lte]=Z", true),
            ("where[summary][exists]=true", true), ("where[summary][exists]=false", false), ("where[summary][startsWith]=Hel", true), ("where[summary][match]=hello", true),
            ("where[summary][match]=goodbye", false), ("where[summary][containsText]=hello", true), ("where[summary][containsText]=goodbye", false),
            ("where[readingMinutes]=5", true), ("where[readingMinutes][gt]=4", true), ("where[readingMinutes][lte]=4", false), ("where[readingMinutes][in]=1,5", true),
            ("where[readingMinutes][nin]=5", false), ("where[readingMinutes][exists]=true", true),
            ("where[featured]=true", true), ("where[featured][ne]=true", false), ("where[featured][exists]=true", true),
            ("where[eventStart]=2027-03-01T10:00:00%2B01:00", true), ("where[eventStart][gte]=2027-03-01T09:00:00Z", true), ("where[eventStart][lt]=2027-03-01", false),
            ("where[price]=12.5", true), ("where[price][ne]=12.50", false), ("where[price][in]=1,12.5", true), ("where[price][exists]=true", true),
            ("where[status]=published", true), ("where[status][in]=draft,inReview", false), ("where[status][gte]=inReview", true),
            ("where[keywords][contains]=cms", true), ("where[keywords][contains]=cms,headless", true), ("where[keywords][contains]=nope", false), ("where[keywords][exists]=true", true),
            ("where[alias]=full-page", true), ("where[alias][startsWith]=full", true), ("where[alias][containsText]=PAGE", true), ("where[alias][containsText]=missing", false),
            ("where[alias][exists]=false", false),
        };
        foreach (var (query, matches) in cases)
        {
            var reply = await host.Query.GetJson($"entries?site=main&type=landingPage&{query}");
            Assert.True(reply.Status == HttpStatusCode.OK, query + ": " + reply.Body?.ToJsonString());
            Assert.True(Ids(reply.Json).Contains(page) == matches, query + ": " + reply.Body?.ToJsonString());
        }
        foreach (var (query, matches) in content)
        {
            var reply = await host.Query.GetJson($"entries?site=main&type=landingPage&{query}");
            Assert.True(reply.Status == HttpStatusCode.OK, query + ": " + reply.Body?.ToJsonString());
            Assert.True(Ids(reply.Json).Contains(page) == matches, query + ": " + reply.Body?.ToJsonString());
        }
        // References: eq, ne, in, nin, exists on a reference; contains on a reference list.
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        foreach (var (query, matches) in new[]
        {
            ($"where[author]={author}", true), ($"where[author][ne]={author}", false), ($"where[author][in]={author},{tag}", true), ($"where[author][nin]={author}", false),
            ("where[author][exists]=true", true), ($"where[tags][contains]={tag}", true), ("where[tags][exists]=false", false),
        })
        {
            var reply = await host.Query.GetJson($"entries?site=docs&type=article&{query}");
            Assert.True(reply.Status == HttpStatusCode.OK, query + ": " + reply.Body?.ToJsonString());
            Assert.True(Ids(reply.Json).Contains(article) == matches, query + ": " + reply.Body?.ToJsonString());
        }
    }

    [Fact]
    public async Task Cursors_are_signed_with_a_stored_random_key_and_bad_values_are_bad_cursors()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b", "c");
        var first = (await host.Query.GetJson("entries?site=main&type=landingPage&limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.NotNull(first["next"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_keys WHERE name = 'query.cursor'"));

        // The old default (derived from the public manifest hash) no longer signs anything.
        var registry = (Schema.SchemaRegistry)host.Services.GetService(typeof(Schema.SchemaRegistry))!;
        var sort = "-publishedAt";
        var fingerprint = QueryCursor.Fingerprint("main", "en", "landingPage", null, sort);
        var guessed = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("aronia-cursor:" + registry.Schema.Hash));
        var forged = QueryCursor.Encode(new KeysetPosition(["2027-03-01 09:00:00+00"], Guid.Empty), fingerprint, guessed);
        (await host.Query.GetJson("entries?site=main&type=landingPage&limit=1&cursor=" + Uri.EscapeDataString(forged))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

        // A cursor the server signed, but with values that don't fit the sort, is a bad cursor (not a 500).
        await using var keyed = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:CursorKey"] = "a test key" });
        var key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("a test key"));
        var badDate = QueryCursor.Encode(new KeysetPosition(["not a date"], Guid.Empty), fingerprint, key);
        (await keyed.Query.GetJson("entries?site=main&type=landingPage&limit=1&cursor=" + Uri.EscapeDataString(badDate))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        var summaryFingerprint = QueryCursor.Fingerprint("main", "en", "landingPage", null, "summary");
        var badJson = QueryCursor.Encode(new KeysetPosition(["{not json"], Guid.Empty), summaryFingerprint, key);
        (await keyed.Query.GetJson("entries?site=main&type=landingPage&sort=summary&cursor=" + Uri.EscapeDataString(badJson))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        var badFeed = QueryCursor.Encode(new KeysetPosition(["x", "y"], Guid.Empty), QueryCursor.Fingerprint("main", "feed"), key);
        (await keyed.Query.GetJson("feed?site=main&since=" + Uri.EscapeDataString(badFeed))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        var badRoutes = QueryCursor.Encode(new KeysetPosition([null, null], Guid.Empty), QueryCursor.Fingerprint("main", null, "routes"), key);
        (await keyed.Query.GetJson("sites/main/routes?cursor=" + Uri.EscapeDataString(badRoutes))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        Assert.NotEmpty(pages);
    }

    [Fact]
    public async Task Missing_and_null_values_sort_last_ascending_and_first_descending_across_pages()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main", extra: new JsonObject { ["summary"] = "m" }));
        var withNull = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("n1", "N1", site: "main", parent: root, extra: new JsonObject { ["summary"] = null }));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: root, extra: new JsonObject { ["summary"] = "a" }));
        var missing = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("n2", "N2", site: "main", parent: root));
        var z = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("z", "Z", site: "main", parent: root, extra: new JsonObject { ["summary"] = "z" }));
        // A document stored without the key at all (an older manifest's) sorts like a null one.
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = doc #- '{fields,summary}' WHERE entry_id = $1::uuid", missing);

        async Task<List<string>> PagedAsync(string sort)
        {
            var ids = new List<string>();
            string? cursor = null;
            do
            {
                var page = (await host.Query.GetJson($"entries?site=main&type=landingPage&sort={sort}&limit=1{(cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}"))
                    .Expect(HttpStatusCode.OK).Json;
                ids.AddRange(Ids(page));
                cursor = (string?)page["next"];
            }
            while (cursor is not null);
            return ids;
        }
        var nulls = new[] { withNull, missing }.Order(StringComparer.Ordinal).ToList();
        Assert.Equal([a, root, z, .. nulls], await PagedAsync("summary"));
        Assert.Equal([.. nulls, z, root, a], await PagedAsync("-summary"));
        var unpaged = Ids((await host.Query.GetJson("entries?site=main&type=landingPage&sort=summary")).Expect(HttpStatusCode.OK).Json);
        Assert.Equal([a, root, z, .. nulls], unpaged);
    }

    [Fact]
    public async Task Breadcrumbs_alternates_and_field_fallback_respect_visibility_and_instant_filters_are_normalised()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("section", "Section", author, parent: root));
        var leaf = await Entries.CreateAndPublishAsync(host, Entries.Article("leaf", "Leaf", author, parent: section));
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", section);
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid AND locale = 'nb'", root);

        var anonymous = (await host.Query.GetJson("sites/docs/resolve?path=/en/section/leaf")).Expect(HttpStatusCode.OK);
        Assert.Equal([root], anonymous.Json["breadcrumbs"]!.AsArray().Select(c => (string)c!["id"]!));
        Assert.True(anonymous.Response.Headers.CacheControl!.Public);
        // The one left out is named by the locale's routes, which its visibility change purges, never by its id.
        var tags = anonymous.Json["meta"]!["cacheTags"]!.AsArray().Select(t => (string)t!).ToList();
        Assert.Contains($"e:{root}", tags);
        Assert.Contains("r:docs:en", tags);
        Assert.DoesNotContain($"e:{section}", tags);
        var home = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK);
        Assert.Empty(home.Json["entry"]!["sys"]!["alternates"]!.AsObject());

        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Docs", ["site"] = "docs", ["groups"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var member = (await host.Query.GetJson("sites/docs/resolve?path=/en/section/leaf", r => Bearer(r, token))).Expect(HttpStatusCode.OK);
        Assert.Equal([root, section], member.Json["breadcrumbs"]!.AsArray().Select(c => (string)c!["id"]!));
        var memberHome = (await host.Query.GetJson("sites/docs/resolve?path=/en", r => Bearer(r, token))).Expect(HttpStatusCode.OK);
        Assert.Equal("/nb", (string?)memberHome.Json["entry"]!["sys"]!["alternates"]!["nb"]);
        Assert.True(memberHome.Response.Headers.CacheControl!.Private);
        var routes = (await host.Query.GetJson("sites/docs/routes?locale=en")).Expect(HttpStatusCode.OK).Json;
        var rootRoute = routes["items"]!.AsArray().First(i => (string?)i!["id"] == root)!;
        Assert.Empty(rootRoute["alternates"]!.AsObject());

        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("event", "Event", site: "main", extra: new JsonObject { ["eventStart"] = "2027-03-01T09:00:00Z" }));
        var found = (await host.Query.GetJson("entries?site=main&type=landingPage&where[eventStart]=2027-03-01T11:00:00%2B02:00")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([page], Ids(found));
    }

    [Fact]
    public async Task An_agents_delete_always_needs_its_confirm_token_even_for_a_draft_only_entry()
    {
        await using var host = await Hosts.StartAsync();
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Client", "Claude");
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        // A person's draft-only entry, which the agent deletes (recorded in the agent's changeset): destructive all the same.
        var id = await Entries.CreateAsync(host, Entries.LandingPage("draft", "Draft", site: "main"));
        (await agent.PostJson($"entries/{id}/delete")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var dry = (await agent.PostJson($"entries/{id}/delete?dryRun=true")).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        (await agent.PostJson($"entries/{id}/delete", null, r => r.Headers.Add("Aronia-Confirm-Token", token!))).Expect(HttpStatusCode.OK);
        // People's clients don't confirm.
        var mine = await Entries.CreateAsync(host, Entries.LandingPage("mine", "Mine", site: "main"));
        (await host.Authoring.PostJson($"entries/{mine}/delete")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Preview_tokens_need_a_readable_open_stack_and_never_outlive_their_creator()
    {
        await using var host = await Hosts.StartAsync();
        var cs = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(Guid.NewGuid().ToString()) }))
            .Problem(HttpStatusCode.NotFound, "not_found", "changeset");
        (await host.Authoring.PostConfirmed($"changesets/{cs}/abandon")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(cs) }))
            .Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");

        // Created with a token that expires in two hours: the preview token is capped at that, and can't ask for later.
        var pat = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Short", ["expiresAt"] = "2027-03-01T11:00:00Z" })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var client = host.CreateAuthoringClient(pat);
        (await client.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true, ["expiresAt"] = "2027-03-01T20:00:00Z" }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var capped = (await client.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("2027-03-01T10:00:00Z", (string?)capped["token"]!["expiresAt"]);
        var viewer = Operations.Actor.ForUser("viewer", new Operations.Access.AccessOptions(), []);
        var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => host.Executor.ExecuteAsync(new Operations.Tokens.CreatePreviewToken { Site = "main", Shared = true },
            new Operations.ExecutionOptions(viewer), TestContext.Current.CancellationToken));
        Assert.Equal(Problems.ProblemCode.Refused, refused.Problem.Code);
    }

    [Fact]
    public async Task Referenced_entries_come_whole_only_where_asked_and_otherwise_with_what_a_stub_shows()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var image = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["alt"] = "A view" } });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("linked", "Linked", author, parent: root, extra: new JsonObject { ["summary"] = "Long" }));
        var draft = await Entries.CreateAsync(host, Entries.Article("draft", "Draft", author, parent: root));
        Guid[] ids = [Guid.Parse(image), Guid.Parse(article), Guid.Parse(draft)];
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(TestContext.Current.CancellationToken);
        foreach (var authoring in new[] { true, false })
        {
            async Task<Dictionary<Guid, ReferencedRow>> ReadAsync(IReadOnlyCollection<Guid>? whole) =>
                (authoring ? await session.Content.GetReferencedAsync("docs", ["en"], ids, whole, TestContext.Current.CancellationToken)
                    : await storage.Query.GetReferencedAsync(ReadSource.Published, "docs", ["en"], ids, whole, null, TestContext.Current.CancellationToken)).ToDictionary(r => r.Id);

            var all = await ReadAsync(null);
            Assert.All(all.Values, r => Assert.True(r.Whole));
            Assert.Equal("Long", (string?)JsonNode.Parse(all[ids[1]].DocumentJson!)!["fields"]!["summary"]);
            Assert.Null(all[ids[2]].DocumentJson);

            var one = await ReadAsync([ids[1]]);
            Assert.Equal((false, true, false), (one[ids[0]].Whole, one[ids[1]].Whole, one[ids[2]].Whole));
            Assert.Equal(all[ids[1]], one[ids[1]]);

            // Cut: the title, the address and an asset's fields as the whole document has them, and nothing else.
            var cut = await ReadAsync([]);
            Assert.Null(cut[ids[2]].DocumentJson);
            foreach (var id in ids[..2])
            {
                Assert.Equal(all[id] with { DocumentJson = null, Whole = false }, cut[id] with { DocumentJson = null });
                var (had, has) = (JsonNode.Parse(all[id].DocumentJson!)!, JsonNode.Parse(cut[id].DocumentJson!)!);
                Assert.Equal(["sys", "fields"], has.AsObject().Select(p => p.Key).OrderDescending(StringComparer.Ordinal));
                Assert.Equal(["title", "url"], has["sys"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
                Assert.Equal(["alt", "blob", "decorative"], has["fields"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
                Assert.True(JsonNode.DeepEquals(had["sys"]!["title"], has["sys"]!["title"]));
                Assert.True(JsonNode.DeepEquals(had["sys"]!["url"], has["sys"]!["url"]));
                Assert.True(JsonNode.DeepEquals(had["fields"]!["alt"], has["fields"]!["alt"]));
                Assert.True(JsonNode.DeepEquals(had["fields"]!["blob"], has["fields"]!["blob"]));
            }
            Assert.Equal("A view", (string?)JsonNode.Parse(cut[ids[0]].DocumentJson!)!["fields"]!["alt"]);
        }
    }

    [Fact]
    public async Task A_batch_expands_an_entry_that_another_of_its_reads_shows_as_a_stub()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var target = await Entries.CreateAndPublishAsync(host, Entries.Article("target", "Target", author, parent: root));
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero",
            ["fields"] = new JsonObject { ["headline"] = "Shared", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = target } },
        });
        var id = await Entries.CreateAndPublishAsync(host, Entries.Article("source", "Source", author, parent: root, extra: new JsonObject
        {
            ["related"] = target,
            ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["ref"] = hero }),
        }));
        JsonObject Read(string? select) => new() { ["entry"] = new JsonObject { ["id"] = id, ["site"] = "docs", ["select"] = select } };
        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["a"] = Read(null),
            ["b"] = Read("related{heading},sections{...hero{headline,callToAction{heading}}}"),
            ["c"] = Read(null),
        })).Expect(HttpStatusCode.OK).Json;
        JsonNode Fields(string key) => (batch[key]!["entry"] ?? batch[key])!["fields"]!;
        foreach (var key in new[] { "a", "c" })
        {
            Assert.Null(Fields(key)["related"]!["fields"]);
            Assert.Equal("Target", (string?)Fields(key)["related"]!["sys"]!["title"]);
        }
        Assert.Equal("Target", (string?)Fields("b")["related"]!["fields"]!["heading"]);
        // Expanded inside a shared component, whose own reference is only known once it is loaded.
        Assert.Equal("Target", (string?)Fields("b")["sections"]![0]!["fields"]!["callToAction"]!["ref"]!["fields"]!["heading"]);
    }
}
