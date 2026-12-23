using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Admin;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M14-A verifier's findings (docs/spec/13-admin.md#content): pages that aren't published have a place among their
/// siblings (a draft sort key) that moves and creates can name and publishing takes; a move of a published page in the
/// shared draft is confirmed with its dry run's token, which lists the URLs it changes; a revoked preview token's asset
/// URLs stop at once; and the host warns when the preview site shares the admin's origin.
/// </summary>
public sealed class M14AFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The children of a page in the shared draft's tree (or a changeset's), published or not.</summary>
    private static async Task<List<string>> TreeAsync(AroniaTestHost host, string root, string? changeset = null)
    {
        var reply = (await host.Authoring.GetJson($"sites/main/tree?root={root}&depth=1&limit=200" + (changeset is null ? "" : $"&changeset={changeset}"))).Expect(HttpStatusCode.OK);
        return [.. reply.Json["items"]!.AsArray().Skip(1).Select(i => (string)i!["id"]!)];
    }

    /// <summary>The published children of a page (the Query API's tree).</summary>
    private static async Task<List<string>> PublishedAsync(AroniaTestHost host, string root)
    {
        var reply = (await host.Query.GetJson($"sites/main/tree?root={root}&depth=1&limit=100")).Expect(HttpStatusCode.OK);
        return [.. reply.Json["items"]!.AsArray().Skip(1).Select(i => (string)i!["id"]!)];
    }

    private static Task<Reply> MoveAsync(AroniaTestHost host, string page, JsonObject body) =>
        body.ContainsKey("changeset") ? host.Authoring.PostJson($"entries/{page}/move", body) : host.Authoring.PostConfirmed($"entries/{page}/move", body);

    /// <summary>home (published), with a (published) and u1, u2 (never published) under it, in that order.</summary>
    private static async Task<(string Home, string A, string U1, string U2)> PagesAsync(AroniaTestHost host)
    {
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: home));
        var u1 = await Entries.CreateAsync(host, Entries.LandingPage("u1", "U1", site: "main", parent: home));
        var u2 = await Entries.CreateAsync(host, Entries.LandingPage("u2", "U2", site: "main", parent: home));
        Assert.Equal([a, u1, u2], await TreeAsync(host, home));
        return (home, a, u1, u2);
    }

    [Fact]
    public async Task Pages_order_beside_unpublished_pages_in_the_shared_draft_and_publishing_takes_the_place_shown()
    {
        // The verifier's three cases: `a before u1` and `u2 before u1` answered 400, and `u2 before a` 200 without
        // changing the order (only the parent was stored).
        await using var host = await Hosts.StartAsync();
        var (home, a, u1, u2) = await PagesAsync(host);

        (await MoveAsync(host, u2, new JsonObject { ["before"] = a })).Expect(HttpStatusCode.OK);
        Assert.Equal([u2, a, u1], await TreeAsync(host, home));
        (await MoveAsync(host, u2, new JsonObject { ["before"] = u1 })).Expect(HttpStatusCode.OK);
        Assert.Equal([a, u2, u1], await TreeAsync(host, home));
        (await MoveAsync(host, a, new JsonObject { ["before"] = u1 })).Expect(HttpStatusCode.OK);
        Assert.Equal([u2, a, u1], await TreeAsync(host, home));
        // Naming the page's current neighbours moves nothing.
        var again = (await MoveAsync(host, u2, new JsonObject { ["before"] = a })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)again["unchanged"]!);

        // Publishing each takes the place the tree showed, whichever publishes first.
        (await host.Authoring.PostJson($"entries/{u1}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([a, u1], await PublishedAsync(host, home));
        (await host.Authoring.PostJson($"entries/{u2}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([u2, a, u1], await PublishedAsync(host, home));
        Assert.Equal([u2, a, u1], await TreeAsync(host, home));
    }

    [Fact]
    public async Task Pages_order_beside_unpublished_pages_in_a_changeset_and_its_publish_takes_the_place_shown()
    {
        await using var host = await Hosts.StartAsync();
        var (home, a, u1, u2) = await PagesAsync(host);
        var changeset = await Cs.CreateAsync(host, "Order");

        (await MoveAsync(host, a, new JsonObject { ["before"] = u1, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await MoveAsync(host, u2, new JsonObject { ["before"] = a, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.Equal([u2, a, u1], await TreeAsync(host, home, changeset));
        // The shared draft is as it was.
        Assert.Equal([a, u1, u2], await TreeAsync(host, home));

        // A page created in the changeset goes where it is put, and its unpublished neighbours can be named too.
        var c = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("c", "C", site: "main", parent: home)
            .Also(b => { b["changeset"] = changeset; b["before"] = u1; }))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        Assert.Equal([u2, a, c, u1], await TreeAsync(host, home, changeset));
        var d = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("d", "D", site: "main", parent: home)
            .Also(b => b["changeset"] = changeset))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        Assert.Equal([u2, a, c, u1, d], await TreeAsync(host, home, changeset));
        (await MoveAsync(host, d, new JsonObject { ["after"] = u2, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.Equal([u2, d, a, c, u1], await TreeAsync(host, home, changeset));

        // Publishing it places a, c and d as shown; u2's move gives the unpublished page its place in the shared draft.
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([d, a, c], await PublishedAsync(host, home));
        Assert.Equal([u2, d, a, c, u1], await TreeAsync(host, home));
        (await host.Authoring.PostJson($"entries/{u1}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{u2}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([u2, d, a, c, u1], await PublishedAsync(host, home));
    }

    [Fact]
    public async Task A_page_is_created_at_a_position_in_the_shared_draft_and_keeps_its_place_when_unpublished()
    {
        await using var host = await Hosts.StartAsync();
        var (home, a, u1, u2) = await PagesAsync(host);
        var first = await Entries.CreateAsync(host, Entries.LandingPage("first", site: "main", parent: home).Also(b => b["before"] = a));
        var middle = await Entries.CreateAsync(host, Entries.LandingPage("middle", site: "main", parent: home).Also(b => b["after"] = u1));
        Assert.Equal([first, a, u1, middle, u2], await TreeAsync(host, home));
        // Next to a page under another parent: refused, as a move would be.
        (await host.Authoring.PostJson("entries", Entries.LandingPage("x", site: "main", parent: home).Also(b => b["after"] = home)))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // Unpublished, a page stays where it was in the tree; published again, it comes back there.
        (await host.Authoring.PostJson($"entries/{first}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{u1}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([first, a, u1], await PublishedAsync(host, home));
        (await host.Authoring.PostConfirmed($"entries/{a}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Equal([first, a, u1, middle, u2], await TreeAsync(host, home));
        (await host.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal([first, a, u1], await PublishedAsync(host, home));

        // A duplicate goes right after its original, published or not.
        var copy = (string)(await host.Authoring.PostJson($"entries/{u1}/duplicate", new JsonObject())).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        Assert.Equal([first, a, u1, copy, middle, u2], await TreeAsync(host, home));
    }

    [Fact]
    public async Task Moving_a_published_page_in_the_shared_draft_needs_the_dry_runs_token_which_lists_the_urls_it_changes()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var docs = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("docs", site: "main", parent: home));
        var guides = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("guides", site: "main", parent: home));
        var intro = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("intro", site: "main", parent: guides));
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", site: "main", parent: guides));

        // Without the token: refused, nothing moved.
        var move = new JsonObject { ["parent"] = docs };
        (await host.Authoring.PostJson($"entries/{guides}/move", move)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        Assert.Equal([docs, guides], await PublishedAsync(host, home));

        // The dry run lists the page's and its published subtree's URLs, old and new; each old one redirects.
        var dry = (await host.Authoring.PostJson($"entries/{guides}/move?dryRun=true", move)).Expect(HttpStatusCode.OK);
        var routes = dry.Json["moved"]!["routes"]!.AsArray();
        Assert.Equal(2, (int)dry.Json["moved"]!["total"]!);
        Assert.Contains(routes, r => (string?)r!["from"] == "/guides" && (string?)r["to"] == "/docs/guides" && (string?)r["entry"] == guides);
        Assert.Contains(routes, r => (string?)r!["from"] == "/guides/intro" && (string?)r["to"] == "/docs/guides/intro" && (string?)r["entry"] == intro);
        var token = dry.Header("Aronia-Confirm-Token")!;
        (await host.Authoring.PostJson($"entries/{guides}/move", move, r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK);
        Assert.Equal("/docs/guides/intro", (await Routes.RedirectAsync(host, "/guides/intro")).Location);

        // A reorder changes no URL: confirmed all the same (the live order changes), with an empty list.
        var reorder = (await host.Authoring.PostJson($"entries/{docs}/move?dryRun=true", new JsonObject { ["parent"] = home })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)reorder["unchanged"]!);
        var other = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", site: "main", parent: home));
        var up = (await host.Authoring.PostJson($"entries/{other}/move?dryRun=true", new JsonObject { ["before"] = docs })).Expect(HttpStatusCode.OK);
        Assert.Equal(0, (int)up.Json["moved"]!["total"]!);
        Assert.NotNull(up.Header("Aronia-Confirm-Token"));

        // Unpublished pages and moves in a changeset need no token.
        (await host.Authoring.PostJson($"entries/{draft}/move", new JsonObject { ["parent"] = home })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Later");
        (await host.Authoring.PostJson($"entries/{other}/move", new JsonObject { ["parent"] = docs, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_host_warns_when_the_preview_site_shares_the_admins_origin()
    {
        var sink = new WarningSink();
        await using (var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddAdmin();
            cms.Services.AddSingleton<ILoggerProvider>(sink);
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Admin:Origin"] = "https://cms.example.com",
            ["Aronia:Sites:main:PreviewUrl"] = "https://cms.example.com/__aronia/preview?path=/#token={token}",
        }))
        {
            Assert.Contains(sink.Messages, m => m.Contains("The preview of the site 'main' is on the admin's own origin (https://cms.example.com)", StringComparison.Ordinal));
        }

        var apart = new WarningSink();
        await using (var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddAdmin();
            cms.Services.AddSingleton<ILoggerProvider>(apart);
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Admin:Origin"] = "https://cms.example.com",
            ["Aronia:Sites:main:PreviewUrl"] = "https://www.example.com/__aronia/preview?path=/#token={token}",
        }))
        {
            Assert.DoesNotContain(apart.Messages, m => m.Contains("admin's own origin", StringComparison.Ordinal));
        }
        _ = Ct;
    }

    [Theory]
    [InlineData("test", "https://cms.example.com", true)]
    [InlineData("test", "https://www.example.com", false)]
    [InlineData("development", "https://cms.example.com", false)]
    public async Task The_host_warns_outside_development_when_a_site_it_renders_shares_the_admins_address(string environment, string origin, bool warned)
    {
        var sink = new WarningSink();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddAdmin();
            cms.Services.AddSingleton(new Aronia.AspNetCore.RenderedSite("main"));
            cms.Services.AddSingleton<ILoggerProvider>(sink);
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = environment,
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Identity:Issuer"] = "https://cms.example.com",
            ["Aronia:Admin:Origin"] = "https://cms.example.com",
            ["Aronia:Sites:main:Origin"] = origin,
        });
        Assert.Equal(warned, sink.Messages.Any(m => m.Contains("The site 'main' shares the admin's address", StringComparison.Ordinal)));
    }

    private sealed class WarningSink : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(WarningSink sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    lock (sink.Messages)
                    {
                        sink.Messages.Add(formatter(state, exception));
                    }
                }
            }
        }
    }
}

internal static class JsonObjectExtensions
{
    public static JsonObject Also(this JsonObject body, Action<JsonObject> change)
    {
        change(body);
        return body;
    }
}
