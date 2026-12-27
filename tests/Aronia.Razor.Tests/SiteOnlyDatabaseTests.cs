using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Aronia.AspNetCore;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Media.NetVips;
using Aronia.Postgres;
using Aronia.Razor.Tests.Examples;
using Aronia.Razor.Tests.Site;
using Aronia.Statistics;
using Aronia.Testing;
using Aronia.TestStorage;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>
/// A site-only host whose database user may only read serves all of the site
/// (docs/spec/02-architecture.md#a-database-user-that-may-only-read).
/// </summary>
public sealed class SiteOnlyDatabaseTests
{
    private const string Www = "https://www.example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> Cms = new(Public) { ["Aronia:Admin:Origin"] = "http://localhost:5180" };

    /// <summary>A connection string whose user may read Aronia's schema and nothing else, as the docs make it.</summary>
    private static async Task<string> ReadOnlyUserAsync(AroniaTestHost host)
    {
        var connection = new NpgsqlConnectionStringBuilder(host.ConnectionString);
        var (owner, user) = (connection.Username!, "site_" + Guid.NewGuid().ToString("N"));
        foreach (var statement in new[]
        {
            $"CREATE ROLE {user} LOGIN PASSWORD 'reads'",
            $"GRANT USAGE ON SCHEMA aronia TO {user}",
            $"GRANT SELECT ON ALL TABLES IN SCHEMA aronia TO {user}",
            $"ALTER DEFAULT PRIVILEGES FOR ROLE {owner} IN SCHEMA aronia GRANT SELECT ON TABLES TO {user}",
        })
        {
            await host.SqlAsync(statement);
        }
        connection.Username = user;
        connection.Password = "reads";
        return connection.ConnectionString;
    }

    /// <summary>The docs' example app as a site-only host, over a host's content.</summary>
    private static async Task<WebApplication> StartAsync(AroniaTestHost host, string connectionString, string environment = "development", bool newer = false,
        IReadOnlyDictionary<string, string?>? extra = null, ILoggerProvider? logs = null, Action<AroniaBuilder>? more = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }
        var configuration = new Dictionary<string, string?>(Cms)
        {
            ["Aronia:Environment"] = environment, ["Aronia:Roles"] = "site", ["Aronia:Storage:AllowNewerDatabase"] = newer ? "true" : null,
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            configuration[key] = value;
        }
        builder.Configuration.AddInMemoryCollection(configuration);
        builder.Services.AddSingleton<TimeProvider>(host.Clock);
        ExampleApp.Services(builder.Services);
        builder.AddAronia(cms =>
        {
            if (configuration.ContainsKey("Aronia:Statistics:Forward:Url"))
            {
                cms.AddStatistics();
            }
            ExampleApp.Cms(cms.UsePostgres(connectionString).AddContentModel<SiteModel>().AddSite<MainSite>().AddSite<HostsSite>()
                .UseNetVips().UseFileSystemBlobs(Path.Combine(Path.GetTempPath(), "aronia-razor-tests")));
            more?.Invoke(cms);
        });
        var app = builder.Build();
        app.MapAronia();
        ExampleApp.Endpoints(app);
        app.MapGet("/en/search", (string? q) => new SitePageResult<SearchPage>(new { Query = q }));
        app.MapPageEndpoint<Story>("data.json", (SitePage<Story> story) => new { heading = story.Entry.Heading });
        await app.StartAsync(Ct);
        return app;
    }

    private static async Task<Reply> SendAsync(WebApplication app, string path, HttpMethod? method = null, HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        using var client = new HttpClient(app.GetTestServer().CreateHandler());
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path.StartsWith('/') ? Www + path : path) { Content = content };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        var response = await client.SendAsync(request, Ct);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(Ct), response);
    }

    private static async Task<Reply> OkAsync(WebApplication app, string path, params (string Name, string Value)[] headers)
    {
        var reply = await SendAsync(app, path, headers: headers);
        Assert.True(reply.Status == HttpStatusCode.OK, $"{path}: {reply.Status}\n{reply.Text}");
        return reply;
    }

    [Fact]
    public async Task A_module_event_type_on_a_site_only_host_starts_and_serves_the_site()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await SiteHost.StartAsync(configuration: Cms).SeededAsync();
        await using var app = await StartAsync(host, await ReadOnlyUserAsync(host), more: cms =>
            cms.AddEventTypes(new ModuleEventType("form.submitted", EventRetention.Audit, "Form submitted", "Skjema sendt")));
        Assert.Equal("Healthy", (await OkAsync(app, "/__aronia/health/ready")).Text);
        Assert.Contains("Jam", (await OkAsync(app, "/en/jam")).Text, StringComparison.Ordinal);
        Assert.True(app.Services.GetRequiredService<EventCatalog>().Knows("form.submitted"));
    }

    [Fact]
    public async Task Its_page_cache_drops_what_the_other_host_publishes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await SiteHost.StartAsync(configuration: Cms).SeededAsync();
        await using var app = await StartAsync(host, await ReadOnlyUserAsync(host), extra: new Dictionary<string, string?> { ["Aronia:PageCache:Megabytes"] = "8" });
        var follower = app.Services.GetRequiredService<PageCacheFollower>();
        await follower.FollowAsync(Ct);
        await OkAsync(app, "/en/jam");
        Assert.Equal("hit", (await OkAsync(app, "/en/jam")).Header("X-Aronia-Cache"));
        await host.EditAsync("jam", new JsonObject { ["heading"] = "Plum jam" });
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync($"entries/{Id("jam")}/publish", new JsonObject())).Status);
        await follower.FollowAsync(Ct);
        Assert.Contains("Plum jam", (await OkAsync(app, "/en/jam")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Everything_of_the_site_is_served_by_a_user_that_may_only_read()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await SiteHost.StartAsync(configuration: Cms).SeededAsync(Page("plain", "form", "home", "Form"));
        await host.PictureAsync("jam");
        await host.Services.GetRequiredService<Search.SearchIndexer>().RunAsync(Ct);
        var before = await CountsAsync(host);
        await using var app = await StartAsync(host, await ReadOnlyUserAsync(host));
        Assert.Equal("Healthy", (await OkAsync(app, "/__aronia/health/ready")).Text);

        // Pages, a page with a list, and the next page of one.
        Assert.Contains("Jam", (await OkAsync(app, "/en/jam")).Text, StringComparison.Ordinal);
        await OkAsync(app, "/en");
        Assert.Contains("Results for", (await OkAsync(app, "/en/search?q=jam")).Text, StringComparison.Ordinal);
        // Page endpoints: JSON, a feed and a fragment with a list.
        Assert.Equal("""{"heading":"Jam"}""", (await OkAsync(app, "/en/jam/data.json")).Text);
        Assert.Contains("<link>https://www.example.com/en/jam</link>", (await OkAsync(app, "/en/feed.xml")).Text, StringComparison.Ordinal);
        Assert.Contains(">Chutney</a>", (await OkAsync(app, "/en/more")).Text, StringComparison.Ordinal);
        const string entries = "/__aronia/api/query/v1/entries?site=main&locale=en&type=story&limit=1";
        var first = (await OkAsync(app, entries)).Json;
        Assert.NotEqual((string?)first["items"]![0]!["id"], (string?)(await OkAsync(app, entries + "&cursor=" + first["next"])).Json["items"]![0]!["id"]);
        var latest = (await OkAsync(app, "/__aronia/api/query/v1/feed?site=main&since=latest")).Json;
        Assert.Empty(latest["items"]!.AsArray());
        Assert.False((bool)latest["more"]!);
        var next = (string)latest["next"]!;
        var after = (await OkAsync(app, "/__aronia/api/query/v1/feed?site=main&since=" + Uri.EscapeDataString(next))).Json;
        Assert.Empty(after["items"]!.AsArray());
        Assert.False((bool)after["more"]!);
        Assert.Contains("/en/jam", (await OkAsync(app, "/sitemap.xml")).Text, StringComparison.Ordinal);
        Assert.Contains(Id("jam").ToString(), (await OkAsync(app, "/__aronia/api/query/v1/search?site=main&locale=en&q=jam")).Text, StringComparison.Ordinal);

        // An image, its transforms, and an AVIF.
        var image = WebUtility.HtmlDecode(Regex.Match((await OkAsync(app, "/en/jam")).Text, "<img [^>]*src=\"([^\"]+)\"").Groups[1].Value);
        Assert.Equal("image/jpeg", (await OkAsync(app, image)).Header("Content-Type"));
        var transform = image.Split('?')[0] + "?w=640&fmt=";
        Assert.Equal("image/webp", (await OkAsync(app, transform + "webp")).Header("Content-Type"));
        Assert.Equal("image/webp", (await OkAsync(app, transform + "webp")).Header("Content-Type"));
        // With no room to encode an AVIF, the request gets WebP; nothing is queued, and a later request gets the AVIF.
        var budget = app.Services.GetRequiredService<Media.AvifBudget>();
        var taken = Enumerable.Range(0, budget.Available).Count(_ => budget.TryEnter());
        var fallback = await OkAsync(app, transform + "avif");
        Assert.Equal(("image/webp", "no-store"), (fallback.Header("Content-Type"), fallback.Header("Cache-Control")));
        for (; taken > 0; taken--)
        {
            budget.Exit();
        }
        Assert.Equal("image/avif", (await OkAsync(app, transform + "avif")).Header("Content-Type"));

        // A read token and a preview link, made on the host with the CMS.
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("relish")}'");
        var read = (string)(await host.SendAsync("tokens", new JsonObject { ["kind"] = "read", ["site"] = "main", ["name"] = "The app", ["groups"] = new JsonArray("members") })).Json["secret"]!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(app, $"/__aronia/api/query/v1/entries/{Id("relish")}?site=main&locale=en")).Status);
        await OkAsync(app, $"/__aronia/api/query/v1/entries/{Id("relish")}?site=main&locale=en", ("Authorization", "Bearer " + read));
        await host.EditAsync("jam", new JsonObject { ["heading"] = "Drafted" });
        var changeset = (string)(await host.SendAsync("changesets", new JsonObject { ["title"] = "Labels" })).Json["id"]!;
        var edited = await host.SendAsync($"entries/{Id("jam")}", new JsonObject { ["set"] = new JsonObject { ["intro"] = "Labelled" }, ["locale"] = "en", ["changeset"] = changeset }, HttpMethod.Patch);
        Assert.True(edited.Status == HttpStatusCode.OK, edited.Text);
        var token = (string)(await host.SendAsync("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true, ["changesets"] = new JsonArray(changeset) })).Json["secret"]!;
        // Field hints write nothing and work on a read-only user: the preview's hints for an empty field come with the read.
        var hints = await SendAsync(app, $"/__aronia/api/query/v1/entries/{Id("chutney")}?site=main&locale=en&select=intro", headers: [("Authorization", "Bearer " + token), ("Aronia-Hints", "1")]);
        Assert.True(hints.Status == HttpStatusCode.OK, hints.Text);
        var hint = hints.Json["sys"]!["hints"]![$"{Id("chutney")}:intro"]!;
        Assert.Equal(("Intro", "What the story is about", "text"), ((string?)hint["label"], (string?)hint["placeholder"], (string?)hint["kind"]));
        var noHints = await SendAsync(app, $"/__aronia/api/query/v1/entries/{Id("chutney")}?site=main&locale=en&select=intro", headers: [("Authorization", "Bearer " + token)]);
        Assert.Equal(HttpStatusCode.OK, noHints.Status);
        Assert.Null(noHints.Json["sys"]!["hints"]);
        Assert.Contains("<html", (await OkAsync(app, "/__aronia/preview?path=/en/jam")).Text, StringComparison.Ordinal);
        var entered = await SendAsync(app, "/__aronia/preview", HttpMethod.Post, new FormUrlEncodedContent([new("token", token), new("path", "/en/jam")]), ("Sec-Fetch-Site", "same-origin"));
        var cookies = string.Join("; ", entered.Cookies.Select(c => c.Split(';')[0]).Where(c => !c.EndsWith('=')));
        var draft = await OkAsync(app, entered.Header("Location")!, ("Cookie", cookies));
        Assert.Contains("Drafted", draft.Text, StringComparison.Ordinal);
        Assert.Contains("Labelled", draft.Text, StringComparison.Ordinal);
        // The stream compares with the cursor the page was rendered at, read here without the CMS's host.
        using (var streaming = new HttpClient(app.GetTestServer().CreateHandler()))
        {
            Assert.False(await PreviewSiteTests.MissedAsync(streaming, $"{Www}/__aronia/preview/stream?since={Uri.EscapeDataString(PreviewSiteTests.Cursor(draft.Text))}", cookies));
        }
        await OkAsync(app, WebUtility.HtmlDecode(Regex.Match(draft.Text, "<img [^>]*src=\"([^\"]+)\"").Groups[1].Value), ("Cookie", cookies));

        // A form: its token is protected with the key the host with the CMS made, so any host of the site takes it.
        var form = await OkAsync(app, "/contact");
        var antiforgery = WebUtility.HtmlDecode(Regex.Match(form.Text, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        await using (var other = await StartAsync(host, await ReadOnlyUserAsync(host)))
        {
            var sent = await SendAsync(other, "/contact", HttpMethod.Post, new FormUrlEncodedContent([new("email", "kari@example.com"), new("message", "Hello"), new("__RequestVerificationToken", antiforgery)]),
                ("Cookie", string.Join("; ", form.Cookies.Select(c => c.Split(';')[0]))));
            Assert.True(sent.Status == HttpStatusCode.Redirect, sent.Status + "\n" + sent.Text);
        }
        Assert.Contains("__RequestVerificationToken", (await OkAsync(app, "/en/form")).Text, StringComparison.Ordinal);

        // A members-only picture (M20-C): its plain URL is refused, a visitor who isn't signed in gets the page without it,
        // and a member's page carries a URL signed and verified with the key the host with the CMS made.
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("jar")}'");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(app, image)).Status);
        Assert.DoesNotContain("<img ", (await OkAsync(app, "/en/jam")).Text, StringComparison.Ordinal);
        var member = string.Join("; ", (await SendAsync(app, "/sign-in?group=members", HttpMethod.Post)).Cookies.Select(c => c.Split(';')[0]));
        var signed = WebUtility.HtmlDecode(Regex.Match((await OkAsync(app, "/en/jam", ("Cookie", member))).Text, "<img [^>]*src=\"([^\"]+)\"").Groups[1].Value);
        Assert.Contains("access=", signed, StringComparison.Ordinal);
        var file = await OkAsync(app, signed);
        Assert.StartsWith("private", file.Header("Cache-Control"), StringComparison.Ordinal);
        // The <img> is a transform already (a width bucket in JPEG); another one keeps the signature as the helpers do.
        Assert.Equal("image/webp", (await OkAsync(app, Regex.Replace(Regex.Replace(signed, "([?&])w=[0-9]+", "$1w=640"), "fmt=[a-z]+", "fmt=webp"))).Header("Content-Type"));
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(app, image.Split('?')[0] + "?w=640&fmt=webp")).Status);

        // A published changeset compared on its pages (M24-B): a preview token with versions, made on the host with the CMS, reads the
        // overlay that host stored.
        var publishedChangeset = await host.SendAsync($"changesets/{changeset}/publish", new JsonObject());
        Assert.True(publishedChangeset.Status == HttpStatusCode.OK, publishedChangeset.Text);
        var versions = (string)(await host.SendAsync("preview-tokens", new JsonObject
        {
            ["site"] = "main", ["versions"] = new JsonObject { ["changeset"] = changeset, ["side"] = "before" },
        })).Json["secret"]!;
        var jam = $"/__aronia/api/query/v1/entries/{Id("jam")}?site=main&locale=en&select=intro";
        Assert.Equal("Labelled", (string?)(await OkAsync(app, jam)).Json["fields"]!["intro"]);
        Assert.NotEqual("Labelled", (string?)(await OkAsync(app, jam, ("Authorization", "Bearer " + versions))).Json["fields"]!["intro"]);
        Assert.Equal(before, await CountsAsync(host));
    }

    [Fact]
    public async Task Counts_reach_the_cms_over_http_and_a_cms_that_is_gone_costs_the_site_nothing()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        // The CMS answers at any address here: it listens at a port nobody knows before it does.
        var configuration = new Dictionary<string, string?>(Public) { ["Aronia:Statistics:Enabled"] = "true" };
        await using var host = await SiteHost.StartAsync(configuration: configuration, more: cms => cms.AddStatistics(), listen: true).SeededAsync();
        var token = (string)(await host.SendAsync("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Website statistics", ["scopes"] = new JsonArray("statistics:collect"), ["roles"] = new JsonArray("viewer"),
        })).Json["secret"]!;
        var user = await ReadOnlyUserAsync(host);
        await using var app = await StartAsync(host, user, extra: Forward(host.Address!.GetLeftPart(UriPartial.Authority), token));
        Assert.Contains($"<aronia-statistics entry=\"{Id("jam")}\" locale=\"en\">", (await OkAsync(app, "/en/jam")).Text, StringComparison.Ordinal);
        await OkAsync(app, "/en/jam", ("User-Agent", StatisticsTests.Gpt));
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(app, "/__aronia/collect", HttpMethod.Post, StatisticsTests.View(Id("jam")), ("Sec-Fetch-Site", "same-origin"), ("User-Agent", StatisticsTests.Browser))).Status);

        // Sent every ten seconds and when the host stops, and written by the CMS every minute.
        await app.StopAsync(Ct);
        JsonNode? read = null;
        for (var i = 0; i < 100 && ((long?)read?["views"], (long?)read?["fetches"]) != (1, 1); i++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(50, Ct);
            var reply = await host.Authoring.GetAsync(new Uri($"statistics/entries/{Id("jam")}", UriKind.Relative), Ct);
            read = JsonNode.Parse(await reply.Content.ReadAsStringAsync(Ct));
            Assert.True(reply.IsSuccessStatusCode, read!.ToJsonString());
        }
        Assert.Equal((1L, 1L), ((long?)read!["views"], (long?)read["fetches"]));

        // Nobody answers there.
        await using var alone = await StartAsync(host, user, extra: Forward("http://127.0.0.1:9", token));
        await OkAsync(alone, "/en/jam");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 150; i++)
        {
            await OkAsync(alone, "/en/jam", ("User-Agent", StatisticsTests.Gpt));
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"150 pages took {clock.Elapsed}.");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(alone, "/__aronia/collect", HttpMethod.Post, StatisticsTests.View(Id("jam")), ("Sec-Fetch-Site", "same-origin"), ("User-Agent", StatisticsTests.Browser))).Status);
    }

    private static Dictionary<string, string?> Forward(string cms, string token) =>
        new() { ["Aronia:Statistics:Enabled"] = "true", ["Aronia:Statistics:Forward:Url"] = cms, ["Aronia:Statistics:Forward:Token"] = token };

    [Fact]
    public async Task Until_the_host_with_the_cms_has_made_the_keys_the_site_says_so_and_then_goes_on()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        var host = await SiteHost.StartAsync(configuration: Cms).SeededAsync();
        try
        {
            await host.PictureAsync("jam");
            var image = WebUtility.HtmlDecode(Regex.Match((await host.GetAsync(Www + "/en/jam")).Text, "<img [^>]*src=\"([^\"]+)\"").Groups[1].Value);
            // A database whose content came without Aronia's own keys, and whose host with the CMS hasn't started on it.
            await host.SqlAsync("DELETE FROM aronia.system_keys");
            await host.SqlAsync("DELETE FROM aronia.data_protection_keys");
            await using var app = await StartAsync(host, await ReadOnlyUserAsync(host), "test");
            foreach (var path in new[] { "/en", "/en/jam", "/sitemap.xml", image, "/__aronia/api/query/v1/entries?site=main&locale=en" })
            {
                var waiting = await SendAsync(app, path);
                Assert.True(waiting.Status == HttpStatusCode.ServiceUnavailable, path + " " + waiting.Status);
            }
            Assert.NotNull((await SendAsync(app, "/en/jam")).Header("Retry-After"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(app, "/__aronia/health/ready")).Status);

            host = await host.RestartAsync();
            Reply page;
            for (var i = 0; (page = await SendAsync(app, "/en")).Status != HttpStatusCode.OK; i++)
            {
                Assert.True(i < 200, page.Status + page.Text);
                host.Clock.Advance(TimeSpan.FromSeconds(3));
                await Task.Delay(50, Ct);
            }
            await OkAsync(app, image);
            Assert.Contains("__RequestVerificationToken", (await OkAsync(app, "/contact")).Text, StringComparison.Ordinal);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_database_a_newer_version_upgraded_is_refused_at_startup_only()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        const string upgrade = "INSERT INTO aronia.system_migrations (version, name) VALUES (9999, '9999_newer')";
        await using var host = await SiteHost.StartAsync(configuration: Cms).SeededAsync();
        var user = await ReadOnlyUserAsync(host);
        await using var running = await StartAsync(host, user);
        // One that waits for a database this version doesn't know yet, and finds it past this version.
        await host.SqlAsync("CREATE TABLE aronia.applied AS SELECT * FROM aronia.system_migrations; DELETE FROM aronia.system_migrations");
        await using var waiting = await StartAsync(host, user, "test");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(waiting, "/en/jam")).Status);
        await host.SqlAsync("INSERT INTO aronia.system_migrations SELECT * FROM aronia.applied");
        await host.SqlAsync(upgrade);

        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => StartAsync(host, user));
        Assert.Contains("9999_newer", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Storage:AllowNewerDatabase", refused.Message, StringComparison.Ordinal);

        await using var started = await StartAsync(host, user, newer: true);
        await OkAsync(started, "/en/jam");
        Assert.Equal("Healthy", (await OkAsync(started, "/__aronia/health/ready")).Text);
        for (var i = 0; i < 10; i++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(11));
            await Task.Delay(50, Ct);
        }
        await OkAsync(running, "/en/jam");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(waiting, "/en/jam")).Status);

        // It goes on asking: a backup from before the upgrade, put back, is one it can read.
        await host.SqlAsync("DELETE FROM aronia.system_migrations WHERE version = 9999");
        for (var i = 0; (await SendAsync(waiting, "/en/jam")).Status != HttpStatusCode.OK; i++)
        {
            Assert.True(i < 200);
            host.Clock.Advance(TimeSpan.FromSeconds(3));
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task Startup_warmup_reads_with_a_user_that_may_only_read()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await SiteHost.StartAsync(configuration: Cms).SeededAsync();
        var before = await CountsAsync(host);
        var logs = new Warnings();
        await using var app = await StartAsync(host, await ReadOnlyUserAsync(host), logs: logs);
        Assert.Equal("Healthy", (await OkAsync(app, "/__aronia/health/ready")).Text);
        Assert.DoesNotContain(logs.Messages, m => m.Contains("startup read warm-up", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(before, await CountsAsync(host));
        Assert.Contains("Jam", (await OkAsync(app, "/en/jam")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Development_and_a_correct_production_site_only_host_log_no_new_warnings()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await SiteHost.StartAsync(configuration: Cms).SeededAsync();
        var development = new Warnings();
        await using (var app = await StartAsync(host, host.ConnectionString, "development", logs: development))
        {
            await OkAsync(app, "/__aronia/health/ready");
        }
        Assert.DoesNotContain(development.Messages, m => m.Contains("SiteOriginsWarning", StringComparison.Ordinal) || m.Contains("Aronia.RateLimits", StringComparison.Ordinal) || m.Contains("Aronia.ForwardedHeaders", StringComparison.Ordinal));
        var production = new Warnings();
        await using (var app = await StartAsync(host, host.ConnectionString, "production", logs: production))
        {
            await OkAsync(app, "/__aronia/health/ready");
        }
        Assert.DoesNotContain(production.Messages, m => m.Contains("SiteOriginsWarning", StringComparison.Ordinal) || m.Contains("Aronia.RateLimits", StringComparison.Ordinal) || m.Contains("Aronia.ForwardedHeaders", StringComparison.Ordinal));
    }

    private static async Task<(long, long, long, long)> CountsAsync(AroniaTestHost host) =>
        (await host.CountAsync("SELECT count(*) FROM aronia.system_keys"), await host.CountAsync("SELECT count(*) FROM aronia.data_protection_keys"),
            await host.CountAsync("SELECT count(*) FROM aronia.transform_cache"), await host.CountAsync("SELECT count(*) FROM aronia.transform_queue"));

    private sealed class Warnings : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Warnings owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    lock (owner.Messages)
                    {
                        owner.Messages.Add($"{logLevel} {category}: {formatter(state, exception)}");
                    }
                }
            }
        }
    }
}
