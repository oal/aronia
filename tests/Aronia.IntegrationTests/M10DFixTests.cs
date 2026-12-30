using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Net;
using System.Text.Json.Nodes;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Email;
using Aronia.Identity;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.PropertyTests;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// M10-D: the publishing pipeline's batched reads and held-back writes (docs/perf/v1.md) keep what every statement sees,
/// and a publish that creates, moves and nests pages in one changeset places and routes them as one at a time would.
/// </summary>
public sealed class M10DFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Guid> PublishedPageAsync(AroniaTestHost host, string slug, Guid? parent = null) =>
        Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, slug, site: "main", parent: parent?.ToString())));

    private static async Task<Guid> CreateInAsync(AroniaTestHost host, Guid changeset, string slug, Guid parent, Guid? id = null) =>
        (await host.ExecuteAsync(new CreateEntry
        {
            Id = id, Type = "landingPage", Site = "main", Parent = new EntryRef(parent), Changeset = changeset,
            Fields = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["publishedOn"] = "2027-03-01" },
        })).Entry.Id;

    [Fact]
    public async Task A_held_back_write_is_seen_by_the_next_statement_and_sent_at_commit()
    {
        await using var host = await Hosts.StartAsync();
        var page = await PublishedPageAsync(host, "deferred");
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            session.Content.DeferWrites();
            await session.Content.SetLifecycleAsync(page, "deleted", Ct);
            // The next read (any store's) goes after it.
            Assert.Equal("deleted", (await session.Content.GetEntryAsync(page, Ct))!.Lifecycle);
            Assert.Equal("deleted", (await session.Content.GetEntryHeadsAsync([page], Ct))[page].Lifecycle);
            await session.Content.SetLifecycleAsync(page, "active", Ct);
            await session.Content.BumpRevisionAsync(page, Ct);
            // Committing sends what is still held back.
            await session.CommitAsync(Ct);
        }
        await using (var session = await storage.BeginAsync(Ct))
        {
            var entry = (await session.Content.GetEntryAsync(page, Ct))!;
            Assert.Equal("active", entry.Lifecycle);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1 AND revision = $2", page, entry.Revision));
        }
    }

    [Fact]
    public async Task A_held_back_write_that_breaks_a_unique_rule_is_a_conflict()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite holds no writes back (StoreTests.A_write_that_breaks_a_unique_rule_is_a_conflict_at_once_also_among_writes_sent_together).");
        await using var host = await Hosts.StartAsync();
        var page = await PublishedPageAsync(host, "unique");
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        var part = (await session.Content.GetPartsAsync(page, Ct))[0];
        session.Content.DeferWrites();
        await session.Content.InsertPartAsync(part, Ct);
        var problem = await Assert.ThrowsAsync<ProblemException>(async () => await session.Content.FlushWritesAsync(Ct));
        Assert.Equal("entryExists", problem.Problem.Reason);
    }

    [Fact]
    public async Task Entry_locks_after_a_held_back_write_are_still_refused()
    {
        await using var host = await Hosts.StartAsync();
        var page = await PublishedPageAsync(host, "locks");
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        session.Content.DeferWrites();
        await session.Content.BumpRevisionAsync(page, Ct);
        // The lock check sends the write first, so it sees the transaction has written (ADR 0022).
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.Content.LockEntriesAsync([Guid.CreateVersion7()], Ct));
    }

    [Fact]
    public async Task A_changeset_that_creates_nests_and_moves_pages_places_them_as_one_at_a_time_would()
    {
        await using var host = await Hosts.StartAsync();
        var root = await PublishedPageAsync(host, "home");
        var a = await PublishedPageAsync(host, "a", root);
        var b = await PublishedPageAsync(host, "b", a);
        var q = await PublishedPageAsync(host, "q", root);
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Restructure" })).Id;
        var p = await CreateInAsync(host, changeset, "p", root);
        var c1 = await CreateInAsync(host, changeset, "c1", p);
        var c2 = await CreateInAsync(host, changeset, "c2", p);
        var c3 = await CreateInAsync(host, changeset, "c3", p);
        var d1 = await CreateInAsync(host, changeset, "d1", root);
        var d2 = await CreateInAsync(host, changeset, "d2", root);
        // a moves under q (b moves with it); e is created under b, which isn't in the changeset. Neither parent is in the
        // changeset, so both are written in the first round, by id: a first, whose move rewrites b's stored tree path
        // before e is placed under b.
        await host.ExecuteAsync(new MoveEntry { Entry = new EntryRef(a), Parent = new EntryRef(q), Changeset = changeset });
        var e = await CreateInAsync(host, changeset, "e", b, Guid.Parse("ffffffff-0000-7000-8000-000000000001"));
        Assert.True(a.CompareTo(e) < 0);

        await host.ExecuteAsync(new PublishChangeset { Changeset = changeset });

        async Task<List<Guid>> ChildrenAsync(Guid parent)
        {
            await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
            return [.. (await session.Content.GetChildPlacementsAsync("main", parent, Ct)).Select(c => c.EntryId)];
        }
        // New pages go after their published siblings, in the order the changeset created them.
        Assert.Equal([q, p, d1, d2], await ChildrenAsync(root));
        Assert.Equal([c1, c2, c3], await ChildrenAsync(p));
        Assert.Equal([a], await ChildrenAsync(q));
        Assert.Equal([b], await ChildrenAsync(a));
        Assert.Equal([e], await ChildrenAsync(b));
        Assert.Equal($"{root}/{q}/{a}/{b}/{e}", await Database.ScalarTextAsync(host, "SELECT tree_path FROM aronia.placements WHERE entry_id = $1", e));
        Assert.Equal($"{root}/{q}/{a}/{b}", await Database.ScalarTextAsync(host, "SELECT tree_path FROM aronia.placements WHERE entry_id = $1", b));
        foreach (var (id, path) in new[] { (e, "/q/a/b/e"), (b, "/q/a/b"), (c3, "/p/c3"), (d2, "/d2") })
        {
            Assert.Equal(path, await Database.ScalarTextAsync(host, "SELECT path FROM aronia.routes WHERE entry_id = $1 AND kind = 'canonical'", id));
            Assert.Equal(path, await Database.ScalarTextAsync(host, "SELECT doc->'sys'->>'url' FROM aronia.published_documents WHERE entry_id = $1", id));
        }
        // b's old URL redirects; the changeset's draft documents are gone with its drafts.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND path = '/a/b' AND entry_id = $1", b));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE layer_id = $1", changeset));
    }

    /// <summary>Follows the feed from a cursor until it ends, a response at a time; each response's items and how long it took.</summary>
    private static async Task<List<(JsonArray Items, TimeSpan Took)>> FeedPagesAsync(AroniaTestHost host, string since, int limit,
        Func<List<(JsonArray Items, TimeSpan Took)>, bool> done, [CallerArgumentExpression(nameof(done))] string waitedFor = "the expected pages")
    {
        await host.WaitForEventsAsync(Ct);
        var pages = new List<(JsonArray, TimeSpan)>();
        var next = since;
        for (var page = 0; page < 2000; page++)
        {
            var started = Stopwatch.GetTimestamp();
            var feed = (await host.Query.GetJson($"feed?site=main&limit={limit}&since={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK).Json;
            pages.Add(((JsonArray)feed["items"]!.DeepClone(), Stopwatch.GetElapsedTime(started)));
            next = (string)feed["next"]!;
            if (done(pages))
            {
                return pages;
            }
            if (!(bool)feed["more"]!)
            {
                throw new InvalidOperationException($"The feed didn't reach {waitedFor} from {since}: it gave {pages.Count} pages and {pages.Sum(p => p.Item1.Count)} items.");
            }
        }
        throw new InvalidOperationException($"The feed didn't reach {waitedFor} from {since} in 2000 pages.");
    }

    private static HashSet<string> Upserted(IEnumerable<(JsonArray Items, TimeSpan Took)> pages) =>
        [.. pages.SelectMany(p => p.Items).Where(i => (string?)i!["kind"] == "upsert").Select(i => (string)i!["id"]!)];

    /// <summary>
    /// <paramref name="count"/> published landing pages below <paramref name="parent"/>: one the product publishes, and copies of
    /// its rows written through the storage contract a hundred to a transaction, so both storages hold what publishing them would
    /// (the store fills a document's parent, sort key and visibility from the placement and entry, and the find keys at commit).
    /// Creating them one operation at a time took most of the test's time and proved nothing about the feed.
    /// </summary>
    private static async Task<List<string>> PublishedChildrenAsync(AroniaTestHost host, Guid parent, int count)
    {
        var template = await PublishedPageAsync(host, "page-0", parent);
        var json = (await Database.ScalarTextAsync(host, "SELECT doc::text FROM aronia.published_documents WHERE entry_id = $1", template))!;
        var schema = host.Services.GetRequiredService<SchemaRegistry>().View.Schema;
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var reading = await storage.BeginAsync(Ct);
        var content = reading.Content;
        var entry = (await content.GetEntryAsync(template, Ct))!;
        var part = Assert.Single(await content.GetPartsAsync(template, Ct));
        var version = Assert.Single(await content.GetVersionsAsync([part.PublishedVersionId!.Value], Ct));
        var placement = (await content.GetPlacementAsync(template, Ct))!;
        var route = Assert.Single(await content.GetEntryRoutesAsync(template, Ct));
        await reading.CommitAsync(Ct);
        var ids = new List<string> { template.ToString() };
        // A hundred to a transaction: a long one would hold back the event log for every test on the server.
        foreach (var batch in Enumerable.Range(1, count - 1).Chunk(100))
        {
            await using var session = await storage.BeginAsync(Ct);
            content = session.Content;
            content.DeferWrites();
            foreach (var i in batch)
            {
                var (id, versionId, slug) = (Guid.CreateVersion7(), Guid.CreateVersion7(), $"page-{i}");
                var data = (JsonObject)version.Data.DeepClone();
                (data["slug"], data["heading"]) = (slug, slug);
                var document = JsonNode.Parse(json)!.AsObject();
                var (sys, fields) = (document["sys"]!.AsObject(), document["fields"]!.AsObject());
                (document["id"], sys["version"], sys["title"]) = (id.ToString(), versionId.ToString(), slug);
                sys["url"] = ((string)sys["url"]!).Replace("page-0", slug, StringComparison.Ordinal);
                (fields["slug"], fields["heading"]) = (slug, slug);

                await content.InsertEntryAsync(entry with { Id = id }, Ct);
                // The part is made before its version and then points at it, as publishing writes them.
                await content.InsertPartAsync(part with { EntryId = id, PublishedVersionId = null }, Ct);
                await content.InsertVersionAsync(version with { Id = versionId, EntryId = id, Data = data }, Ct);
                await content.UpdatePartAsync(part with { EntryId = id, PublishedVersionId = versionId }, Ct);
                // Keys after the template's ("V"), one per page: siblings never share one.
                await content.UpsertPlacementAsync(placement with { EntryId = id, SortKey = $"b{i:D8}1", TreePath = $"{placement.TreePath[..^36]}{id}" }, Ct);
                await content.InsertEntryRouteAsync(route with { EntryId = id, Path = route.Path.Replace("page-0", slug, StringComparison.Ordinal) }, Ct);
                await content.UpsertPublishedDocumentAsync(new PublishedDocumentRow("main", id, "en", "landingPage", document.ToJsonString(), [$"e:{id}"],
                    version.SchemaHash, part.PublishedAt!.Value)
                {
                    SortKeysJson = DocumentSortKeys.ToJson(schema, schema, "landingPage", fields, slug, "en"),
                }, Ct);
                ids.Add(id.ToString());
            }
            await session.CommitAsync(Ct);
        }
        return ids;
    }

    [Fact]
    public async Task The_feed_names_a_large_moved_subtree_a_page_at_a_time()
    {
        await using var host = await Hosts.StartAsync();
        var root = await PublishedPageAsync(host, "home");
        var docs = await PublishedPageAsync(host, "docs", root);
        const int Pages = 5000;
        var children = await PublishedChildrenAsync(host, docs, Pages);
        // The copies are what publishing writes: the property suite's storage invariants hold for every one.
        await new Invariants(host.ConnectionString, [.. children.Select(Guid.Parse), root, docs]).CheckAsync();
        var since = await M10C2FixTests.FeedEndAsync(host, "main");

        // One slug change moves every page below: one event naming 5000 descendants.
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(docs), Set = new JsonObject { ["slug"] = "guides" } });
        await host.ExecuteAsync(new PublishEntry { Entry = new EntryRef(docs) });
        var payload = (await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1 ORDER BY position DESC LIMIT 1", docs))!;
        Assert.Equal(children.Order(), JsonNode.Parse(payload)!["moved"]!.AsArray().Select(id => (string)id!).Order());

        const int Limit = 100;
        var pages = await FeedPagesAsync(host, since, Limit, p => Upserted(p).Count > Pages);
        var named = Upserted(pages);
        Assert.Contains(docs.ToString(), named);
        Assert.All(children, c => Assert.Contains(c, named));
        // Each response names at most `limit` entries (one item per locale of the site), and reads only those.
        Assert.All(pages, p => Assert.True(p.Items.Select(i => (string?)i!["id"]).Distinct().Count() <= Limit));
        Assert.True(pages.Count(p => p.Items.Count > 0) >= Pages / Limit);
        Assert.All(pages, p => Assert.True(p.Took < TimeSpan.FromSeconds(2), $"a feed response took {p.Took}"));
    }

    [Fact]
    public async Task The_feed_pages_through_the_pages_below_a_moved_anchor()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var stories = new List<string>();
        for (var i = 0; i < 25; i++)
        {
            stories.Add(await Entries.CreateAndPublishAsync(host, Routes.Story($"story-{i}")));
        }
        var since = await M10C2FixTests.FeedEndAsync(host, "main");

        // The mount page's slug changes: 25 stories move with the anchor, named 10 at a time.
        (await Routes.SlugAsync(host, news, "blog")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);

        var pages = await FeedPagesAsync(host, since, 10, p => stories.All(Upserted(p).Contains));
        Assert.All(stories, s => Assert.Contains(s, Upserted(pages)));
        Assert.All(pages, p => Assert.True(p.Items.Select(i => (string?)i!["id"]).Distinct().Count() <= 10));
        Assert.True(pages.Count(p => p.Items.Count > 0) >= 3);
    }

    [Fact]
    public async Task A_schema_plan_that_moves_reference_prefixes_reaches_the_feed()
    {
        await using var host = await SchemaPlanTests.StartAsync();
        var bikes = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" } });
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = bikes },
        });
        // Under the older pattern products lived under /shop.
        await Database.ExecuteAsync(host, "UPDATE aronia.routes SET path = '/shop/bikes' WHERE kind = 'anchor' AND anchor_entry_id = $1::uuid", bikes);
        await SchemaPlanTests.PretendAppliedAsync(host, m =>
            SchemaPlanTests.Type(m, "product")["route"]!["tokens"] = new JsonArray("literal:shop", "ref:category:slug", "slug"));
        var since = await M10C2FixTests.FeedEndAsync(host, "main");

        await SchemaPlanTests.ApplyAsync(host);

        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/bikes/roadster"));
        var seen = await M10C2FixTests.FeedUntilAsync(host, "main", since, [product]);
        Assert.Contains(seen, i => (string?)i["id"] == product && (string?)i["kind"] == "upsert");
    }

    [Fact]
    public async Task Changesets_list_pages_with_after()
    {
        await using var host = await Hosts.StartAsync();
        var made = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            made.Add((await host.ExecuteAsync(new CreateChangeset { Title = $"Campaign {i}" })).Id.ToString());
            host.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        var seen = new List<string>();
        string? after = null;
        for (var page = 0; page < 10; page++)
        {
            var list = (await host.Authoring.GetJson($"changesets?state=open&limit=2{(after is null ? "" : "&after=" + Uri.EscapeDataString(after))}")).Expect(HttpStatusCode.OK).Json;
            seen.AddRange(list["items"]!.AsArray().Select(i => (string)i!["id"]!));
            after = (string?)list["next"];
            if (after is null)
            {
                break;
            }
        }
        // Most recently updated first, each once.
        Assert.Equal(Enumerable.Reverse(made), seen);
        (await host.Authoring.GetJson("changesets?after=not-a-position")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    private static Action<HttpRequestMessage> Bearer(string token) => r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    [Fact]
    public async Task What_the_local_developer_granted_invited_or_made_through_a_chain_does_nothing_on_a_restored_development_database()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(), listen: true);
        try
        {
            // On a development host the local developer invites Ola as an editor (a grant and an invitation link) ...
            (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com", ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
            await host.Services.GetRequiredService<Aronia.Jobs.JobScheduler>().RunPendingAsync(Ct);
            var mail = host.Services.GetRequiredService<DevelopmentEmailSender>().Sent.Last(m => m.To == "ola@example.com");
            var link = new Uri(Regex.Match(mail.Text, @"https?://\S+/auth/invitation\?token=\S+").Value);
            // ... and makes a service token, which makes a read token: a chain of its credentials.
            var service = await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Scopes = ["content:read", "admin"], Roles = ["admin"] });
            var chained = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Made by Deploy", ["kind"] = "read", ["site"] = "main" }, Bearer(service.Secret!)))
                .Expect(HttpStatusCode.Created).Json["secret"]!;
            // The chain, the grant and the invitation link carry the local developer's stamp.
            Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE (details ->> 'localDeveloper')::boolean"));
            Assert.Equal(1, await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.grants WHERE user_id = 'ola@example.com' AND role = 'editor' AND local_developer AND granted_by ->> 'id' = 'local-developer'"));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.user_links WHERE user_id = 'ola@example.com' AND local_developer"));
            // On the development host they still work.
            (await host.Query.GetJson("sites/main/routes", Bearer(chained))).Expect(HttpStatusCode.OK);

            // The development database restored on a staging host, with an administrator of its own.
            host = await host.RestartAsync(new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null, ["Aronia:Identity:Issuer"] = "https://cms.example.com",
                ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "admin",
            });
            var access = host.Services.GetRequiredService<AccessOptions>();
            async Task<UserAccess> OlaAsync()
            {
                await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
                return await AccessGrants.LoadAsync(session.Identity, access, "ola@example.com", null, Ct);
            }
            // The grant doesn't apply, the invitation can't be accepted, the chained token signs in to nothing.
            Assert.DoesNotContain("editor", (await OlaAsync()).Roles);
            using (var http = new HttpClient())
            {
                using var page = await http.GetAsync(new Uri(host.Address!, link.PathAndQuery), Ct);
                Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
                Assert.Contains("local developer", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }
            (await host.Query.GetJson("sites/main/routes", Bearer(chained))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
            await using (var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
            {
                var (grants, invitations) = await session.Identity.GetLocalDeveloperLeftoversAsync(host.Clock.GetUtcNow(), Ct);
                Assert.Equal(["editor"], grants.Select(g => g.Role));
                Assert.Equal(["ola@example.com"], invitations.Select(i => i.Email));
            }

            // An administrator here grants it again: now it is theirs and applies.
            var ops = await host.Services.IssueUserTokenAsync("ops@example.com", "Admin", ["content:read", "admin"], Ct);
            var user = (await host.Authoring.GetJson("users/ola@example.com", Bearer(ops))).Expect(HttpStatusCode.OK).Json;
            Assert.DoesNotContain(user["roles"]!.AsArray(), r => (string?)r!["role"] == "editor");
            (await host.Authoring.PutJson("users/ola@example.com/roles", new JsonObject { ["roles"] = new JsonArray("editor") }, Bearer(ops))).Expect(HttpStatusCode.OK);
            Assert.Contains("editor", (await OlaAsync()).Roles);
            Assert.Equal(1, await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.grants WHERE user_id = 'ola@example.com' AND role = 'editor' AND NOT local_developer AND granted_by ->> 'id' = 'ops@example.com'"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_local_developer_grant_that_does_nothing_outside_development_doesnt_block_acting_on_the_user()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity());
        try
        {
            // On a development host the local developer invites three people as editors; their only grants are stamped local_developer.
            foreach (var email in new[] { "reinvite@example.com", "disable@example.com", "delete@example.com" })
            {
                (await host.Authoring.PostJson("users", new JsonObject { ["email"] = email, ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
            }
            // The development database restored on a staging host, whose people administrator lacks the editor's permissions.
            host = await host.RestartAsync(new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null, ["Aronia:Identity:Issuer"] = "https://cms.example.com",
                ["Aronia:Access:Roles:people:0"] = "users.manage",
                ["Aronia:Access:Roles:people:1"] = "content.read",
                ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "people",
            });
            var token = await host.Services.IssueUserTokenAsync("ops@example.com", "People administrator", ["admin"], Ct);
            using var ops = host.CreateAuthoringClient(token);

            (await ops.PostConfirmed("users", new JsonObject { ["email"] = "reinvite@example.com", ["delivery"] = "link" })).Expect(HttpStatusCode.Created);
            (await ops.PostJson("users/disable@example.com/disable")).Expect(HttpStatusCode.OK);
            (await ops.PostJson("users/delete@example.com/delete")).Expect(HttpStatusCode.OK);
            Assert.Equal(HttpStatusCode.NotFound, (await ops.GetJson("users/delete@example.com")).Status);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_grant_that_applies_outside_development_still_blocks_acting_on_the_user()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null, ["Aronia:Identity:Issuer"] = "https://cms.example.com",
                ["Aronia:Access:Roles:people:0"] = "users.manage",
                ["Aronia:Access:Roles:people:1"] = "content.read",
                ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "people",
                ["Aronia:Access:Grants:boss@example.com:Roles:0"] = "admin",
            });
        var boss = await host.Services.IssueUserTokenAsync("boss@example.com", "Administrator", ["admin"], Ct);
        using var admin = host.CreateAuthoringClient(boss);
        foreach (var email in new[] { "reinvite@example.com", "disable@example.com", "delete@example.com" })
        {
            (await admin.PostConfirmed("users", new JsonObject { ["email"] = email, ["roles"] = new JsonArray("editor"), ["delivery"] = "link" })).Expect(HttpStatusCode.Created);
        }
        var token = await host.Services.IssueUserTokenAsync("ops@example.com", "People administrator", ["admin"], Ct);
        using var ops = host.CreateAuthoringClient(token);

        (await ops.PostJson("users", new JsonObject { ["email"] = "reinvite@example.com", ["delivery"] = "link" })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ops.PostJson("users/disable@example.com/disable")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ops.PostJson("users/delete@example.com/delete")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }
}
