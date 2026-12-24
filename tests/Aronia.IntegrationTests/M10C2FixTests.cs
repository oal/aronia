using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes from the M10-C1 verification (M10-C2): the change feed names the pages whose URLs moved with a parent or an
/// anchor, so a static build keeps them; nothing made by or acting as the local developer works outside development
/// (tokens of every kind, service clients, scheduled changesets, approvals).
/// </summary>
public sealed class M10C2FixTests
{
    /// <summary>Reads the feed from the start to its end and returns the cursor there.</summary>
    internal static async Task<string> FeedEndAsync(AroniaTestHost host, string site)
    {
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        string? next = null;
        for (var page = 0; page < 1000; page++)
        {
            var feed = (await host.Query.GetJson($"feed?site={site}&limit=500{(next is null ? "" : "&since=" + Uri.EscapeDataString(next))}")).Expect(HttpStatusCode.OK).Json;
            next = (string)feed["next"]!;
            if (!(bool)feed["more"]!)
            {
                return next;
            }
        }
        throw new InvalidOperationException("The feed didn't end.");
    }

    /// <summary>Reads the feed from a cursor until every id has an upsert, after waiting for the events to pass the horizon.</summary>
    internal static async Task<List<JsonNode>> FeedUntilAsync(AroniaTestHost host, string site, string since, IReadOnlyCollection<string> ids)
    {
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var seen = new List<JsonNode>();
        var next = since;
        while (true)
        {
            var feed = (await host.Query.GetJson($"feed?site={site}&since={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK).Json;
            seen.AddRange(feed["items"]!.AsArray().Select(i => i!.DeepClone()));
            next = (string)feed["next"]!;
            if (ids.All(id => seen.Any(i => (string?)i["id"] == id && (string?)i["kind"] == "upsert")))
            {
                return seen;
            }
            if (!(bool)feed["more"]!)
            {
                throw new InvalidOperationException($"The feed didn't name all of [{string.Join(", ", ids)}] since {since}; it named {seen.Count} items.");
            }
        }
    }

    [Fact]
    public async Task The_feed_names_the_descendants_of_a_tree_page_whose_route_changed()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var docs = await Routes.PageAsync(host, "docs", root);
        var start = await Routes.PageAsync(host, "start", docs);
        var deep = await Routes.PageAsync(host, "deep", start);
        var since = await FeedEndAsync(host, "main");

        (await Routes.SlugAsync(host, docs, "guides")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, docs);

        var seen = await FeedUntilAsync(host, "main", since, [docs, start, deep]);
        Assert.Contains(seen, i => (string?)i["id"] == start && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
        Assert.Contains(seen, i => (string?)i["id"] == deep && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
        Assert.Equal(deep, await Routes.EntryAtAsync(host, "/guides/start/deep"));

        // A move (not only a slug change) names them too.
        var other = await Routes.PageAsync(host, "other", root);
        since = await FeedEndAsync(host, "main");
        (await Routes.MoveAsync(host, start, new JsonObject { ["parent"] = other })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, start);
        seen = await FeedUntilAsync(host, "main", since, [start, deep]);
        Assert.Contains(seen, i => (string?)i["id"] == deep && (string?)i["kind"] == "upsert");
    }

    [Fact]
    public async Task The_feed_names_the_pages_below_an_anchor_that_moved()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var stories = new List<string>();
        foreach (var slug in new[] { "one", "two" })
        {
            stories.Add(await Entries.CreateAndPublishAsync(host, Routes.Story(slug)));
        }
        var since = await FeedEndAsync(host, "main");

        // The mount page's slug changes: the stories' rows stay, their URLs move with the anchor.
        (await Routes.SlugAsync(host, news, "blog")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);

        var seen = await FeedUntilAsync(host, "main", since, [news, .. stories]);
        foreach (var story in stories)
        {
            Assert.Contains(seen, i => (string?)i["id"] == story && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
        }
        Assert.Equal(stories[1], await Routes.EntryAtAsync(host, "/blog/2027/two"));
    }

    private static Action<HttpRequestMessage> Bearer(string token) => r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static readonly Dictionary<string, string?> Staging = new() { ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null };

    private static async Task<(HttpStatusCode Status, string? Token)> ClientTokenAsync(AroniaTestHost host, string id, string secret)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, "/oauth/token"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(id)}:{Uri.EscapeDataString(secret)}")));
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return (response.StatusCode, (string?)body?["access_token"]);
    }

    [Fact]
    public async Task No_credential_the_local_developer_made_works_on_a_restored_development_database_outside_development()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(), listen: true);
        try
        {
            // What the local developer makes on a development host: every kind of token, and a service client.
            var personal = (await host.ExecuteAsync(new CreateToken { Name = "aronia login", Scopes = ["content:read", "admin"] })).Secret!;
            var agent = (await host.ExecuteAsync(new CreateToken { Name = "Claude", Scopes = ["content:read"], Agent = true })).Secret!;
            var service = (await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Scopes = ["content:read", "admin"], Roles = ["admin"] })).Secret!;
            var read = (await host.ExecuteAsync(new CreateToken { Name = "Front end", Kind = "read", Site = "main" })).Secret!;
            var preview = (await host.ExecuteAsync(new CreatePreviewToken { Site = "main", Shared = true })).Secret!;
            // A read token made with the service token (a credential made through the local developer's).
            var chained = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Made by Deploy", ["kind"] = "read", ["site"] = "main" }, Bearer(service)))
                .Expect(HttpStatusCode.Created).Json["secret"]!;
            var client = await host.ExecuteAsync(new CreateClient { Name = "CI", Roles = ["admin"] });
            var (issued, clientToken) = await ClientTokenAsync(host, client.Client.Id, client.Secret!);
            Assert.Equal(HttpStatusCode.OK, issued);
            foreach (var token in new[] { personal, agent, service, clientToken! })
            {
                (await host.Authoring.GetJson("status", Bearer(token))).Expect(HttpStatusCode.OK);
            }
            foreach (var token in new[] { read, preview, chained })
            {
                (await host.Query.GetJson("sites/main/routes", Bearer(token))).Expect(HttpStatusCode.OK);
            }

            // The development database restored on a staging host: none of them signs in.
            host = await host.RestartAsync(new Dictionary<string, string?>(Staging) { ["Aronia:Identity:Issuer"] = "https://cms.example.com" });
            foreach (var token in new[] { personal, agent, service, clientToken! })
            {
                var refused = await host.Authoring.GetJson("status", Bearer(token));
                refused.Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
                Assert.Contains("development only", (string?)refused.Json["detail"], StringComparison.Ordinal);
            }
            foreach (var token in new[] { read, preview, chained })
            {
                (await host.Query.GetJson("sites/main/routes", Bearer(token))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
            }
            // The client the local developer registered still gets a token, which signs in to nothing.
            var (again, fresh) = await ClientTokenAsync(host, client.Client.Id, client.Secret!);
            Assert.Equal(HttpStatusCode.OK, again);
            (await host.Authoring.GetJson("status", Bearer(fresh!))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");

            // A user of staging, bootstrapped by host code, works.
            host = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "admin" });
            var ops = await host.Services.IssueUserTokenAsync("ops@example.com", "Deploy", ["content:read", "admin"], TestContext.Current.CancellationToken);
            (await host.Authoring.GetJson("status", Bearer(ops))).Expect(HttpStatusCode.OK);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_changeset_the_local_developer_scheduled_fails_outside_development_and_its_approvals_are_voided_for_good()
    {
        var approvals = new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" };
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        try
        {
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
            host = await host.RestartAsync(approvals);
            // One scheduled by the local developer, one it approved (in a stepped-up session, as the approval page does).
            var scheduled = await host.ExecuteAsync(new CreateChangeset { Title = "Tomorrow" });
            await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(author), Changeset = scheduled.Id, Set = new JsonObject { ["name"] = "Kari (tomorrow)" } });
            await host.ExecuteAsync(new RequestChangesetReview { Changeset = scheduled.Id });
            await ApproveAsync(host, scheduled.Id);
            await host.ExecuteAsync(new ScheduleChangeset { Changeset = scheduled.Id, PublishAt = host.Clock.GetUtcNow().AddHours(1) });
            var approved = await host.ExecuteAsync(new CreateChangeset { Title = "Approved" });
            await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(author), Changeset = approved.Id, Set = new JsonObject { ["bio"] = "Writes." } });
            await host.ExecuteAsync(new RequestChangesetReview { Changeset = approved.Id });
            await ApproveAsync(host, approved.Id);
            Assert.Equal("approved", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", approved.Id));

            // On a staging host: the approvals are voided at startup, and the scheduled changeset fails when it is due.
            host = await host.RestartAsync(Staging);
            Assert.Equal("in_review", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", approved.Id));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changeset_reviews WHERE kind = 'approved' AND voided_at IS NULL"));
            var view = await host.ExecuteAsync(new GetChangeset { Changeset = approved.Id });
            Assert.False(view.Review!.Approved);
            Assert.Contains(view.Review.History, h => h.Kind == ChangesetReviews.Voided && h.Comment == ChangesetReviews.VoidedOutsideDevelopment);
            host.Clock.Advance(TimeSpan.FromHours(2));
            await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
            Assert.Equal("failed", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", scheduled.Id));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.failed' AND changeset_id = $1", scheduled.Id));
            Assert.Equal("Kari", await Database.ScalarTextAsync(host,
                "SELECT v.data->>'name' FROM aronia.parts p JOIN aronia.versions v ON v.id = p.published_version_id WHERE p.entry_id = $1 AND p.locale = ''", Guid.Parse(author)));

            // Durably: back on a development host, the voided approval still doesn't count.
            host = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Environment"] = "development" });
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changeset_reviews WHERE kind = 'approved' AND voided_at IS NULL"));
            Assert.Equal("in_review", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", approved.Id));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>The local developer approves in a session that stepped up just now (what the approval page does).</summary>
    private static async Task ApproveAsync(AroniaTestHost host, Guid changeset)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', $1) ON CONFLICT DO NOTHING", now);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, 'local-developer', $2, 'passkey', $3, $3, $4, $3, 'passkey')
            """, session, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        var hash = (await host.ExecuteAsync(new GetChangeset { Changeset = changeset })).ContentHash!;
        await host.Executor.ExecuteAsync(new ApproveChangeset { Changeset = changeset, ContentHash = hash },
            new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = session }), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_shared_draft_left_over_on_a_deleted_page_shows_in_no_stack_that_restores_the_page_in_a_changeset()
    {
        // Found by the preview-equivalence property suite: publishing the shared drafts first can't publish a deleted
        // page's leftover draft, so a stack of the shared drafts and a changeset restoring the page must not show it.
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "company", root);
        var page = await Routes.PageAsync(host, "about", section);
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Left over" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Bring it back");
        (await host.Authoring.PostJson($"entries/{page}/restore", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        // The changeset drafts the page and sets the summary back to what it shows (none): it reads as that in the stack.
        foreach (var summary in new[] { "In the changeset", null })
        {
            (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["summary"] = summary } })).Expect(HttpStatusCode.OK);
        }
        // The parent's slug drafted in the shared drafts: the page reads through the stack's overlay (its parent's draft
        // route is in another layer).
        (await Routes.SlugAsync(host, section, "about-us")).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
        var preview = (await host.Query.GetJson("sites/main/resolve?path=/about-us/about", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)preview["entry"]!["fields"]!["summary"]);
        var listing = (await host.Query.GetJson("entries?site=main&type=landingPage&select=heading,summary&sort=title", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain("Left over", listing.ToJsonString(), StringComparison.Ordinal);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var published = (await host.Query.GetJson("sites/main/resolve?path=/company/about")).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)published["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task A_changeset_whose_restore_became_moot_keeps_no_draft_documents_once_its_drafts_are_gone()
    {
        // Found by the merge-rules property suite: a changeset records a restore (and copies the leftover shared draft),
        // the page is restored directly, and publishing the shared draft leaves the changeset's copy identical (dropped).
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "about", root);
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Beta" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Bring it back");
        (await host.Authoring.PostJson($"entries/{page}/restore", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/restore")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid AND changeset_id = $2::uuid", page, changeset));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE entry_id = $1::uuid AND layer_id = $2::uuid", page, changeset));
    }
}
