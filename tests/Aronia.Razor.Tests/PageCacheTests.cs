using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Statistics;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.Razor.Tests;

/// <summary>Finished pages kept in the host's memory (docs/spec/07-frontend.md#the-page-cache), and dropped when what they read is published.</summary>
public sealed class PageCacheTests
{
    private static Dictionary<string, string?> On(params (string Key, string? Value)[] more)
    {
        var configuration = new Dictionary<string, string?>(SiteHost.Public) { ["Aronia:PageCache:Megabytes"] = "8" };
        foreach (var (key, value) in more)
        {
            configuration[key] = value;
        }
        return configuration;
    }

    private static async Task<AroniaTestHost> StartAsync(Action<RazorSiteOptions>? configure = null, Action<AroniaBuilder>? more = null, params (string Key, string? Value)[] configuration)
    {
        var host = await SiteHost.StartAsync(configure, On(configuration), more: more).SeededAsync();
        await FollowAsync(host);
        return host;
    }

    /// <summary>Reads the log now; the host's own loop does it too, a moment after a publish.</summary>
    private static Task FollowAsync(AroniaTestHost host) => host.Services.GetRequiredService<PageCacheFollower>().FollowAsync(TestContext.Current.CancellationToken);

    private static async Task<string?> CacheAsync(AroniaTestHost host, string url, params (string, string)[] headers) => (await host.GetAsync(url, headers: headers)).Header("X-Aronia-Cache");

    private static async Task PublishAsync(AroniaTestHost host, string key, JsonObject set)
    {
        await host.EditAsync(key, set);
        var reply = await host.SendAsync($"entries/{SiteHost.Id(key)}/publish", new JsonObject());
        Assert.True(reply.Status == HttpStatusCode.OK, reply.Text);
    }

    [Fact]
    public async Task A_page_with_structured_data_ends_whole_on_a_miss_and_a_hit()
    {
        await using var host = await StartAsync();
        foreach (var expected in new[] { "miss", "hit" })
        {
            var page = await host.GetAsync("/en/jam");
            Assert.Equal(expected, page.Header("X-Aronia-Cache"));
            Assert.Contains("application/ld+json", page.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("\0", page.Text, StringComparison.Ordinal);
            Assert.EndsWith("</html>", page.Text.TrimEnd(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_page_is_kept_with_its_headers_and_answers_again()
    {
        await using var host = await StartAsync();
        var first = await host.GetAsync("/en/jam");
        var second = await host.GetAsync("/en/jam");
        Assert.Equal(("miss", "hit"), (first.Header("X-Aronia-Cache"), second.Header("X-Aronia-Cache")));
        Assert.Equal((HttpStatusCode.OK, first.Text), (second.Status, second.Text));
        foreach (var name in new[] { "Cache-Tag", "Cache-Control", "ETag", "Content-Type", "Vary", "Content-Length" })
        {
            Assert.Equal(first.Header(name), second.Header(name));
        }

        var head = await host.GetAsync("/en/jam", HttpMethod.Head);
        Assert.Equal(("hit", "", first.Header("Content-Length")), (head.Header("X-Aronia-Cache"), head.Text, head.Header("Content-Length")));
        var unchanged = await host.GetAsync("/en/jam", headers: ("If-None-Match", first.Header("ETag")!));
        Assert.Equal((HttpStatusCode.NotModified, "hit", first.Header("Cache-Tag")), (unchanged.Status, unchanged.Header("X-Aronia-Cache"), unchanged.Header("Cache-Tag")));
    }

    [Fact]
    public async Task A_wrong_case_redirect_is_not_a_cached_page_and_follows_a_move()
    {
        await using var host = await StartAsync();
        var wrong = await host.GetAsync("/EN/JAM");
        Assert.Equal((HttpStatusCode.MovedPermanently, "/en/jam"), (wrong.Status, wrong.Header("Location")));
        Assert.Contains("r:main:en", wrong.Tags);
        await PublishAsync(host, "jam", new JsonObject { ["slug"] = "jelly" });
        await FollowAsync(host);
        var moved = await host.GetAsync("/EN/JAM");
        Assert.Equal((HttpStatusCode.MovedPermanently, "/en/jelly"), (moved.Status, moved.Header("Location")));
    }

    [Fact]
    public async Task A_computed_value_for_signed_in_visitors_is_on_their_page_only_and_no_cache_keeps_it()
    {
        await using var host = await StartAsync(o => o.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers["X-Test-Groups"] is { Count: > 0 } groups ? groups.ToString().Split(',') : null));
        // The signed-in visitor first: nothing of their page may answer the next one.
        var signedIn = await host.GetAsync("/en/jam", headers: ("X-Test-Groups", "members"));
        Assert.Contains("<p class=\"inside\">Inside: Jam</p>", signedIn.Text, StringComparison.Ordinal);
        Assert.Equal("private, max-age=0", signedIn.Header("Cache-Control"));

        var anyone = await host.GetAsync("/en/jam");
        Assert.Contains("<h1>Jam</h1>", anyone.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Inside:", anyone.Text, StringComparison.Ordinal);
        Assert.StartsWith("public", anyone.Header("Cache-Control"), StringComparison.Ordinal);
        Assert.Equal(("miss", "hit"), (anyone.Header("X-Aronia-Cache"), await CacheAsync(host, "/en/jam")));

        var again = await host.GetAsync("/en/jam", headers: ("X-Test-Groups", "members"));
        Assert.Contains("Inside: Jam", again.Text, StringComparison.Ordinal);
        Assert.NotEqual("hit", again.Header("X-Aronia-Cache"));
    }

    [Fact]
    public async Task The_startup_warmup_keeps_no_page_in_the_cache()
    {
        await using var seeded = await SiteHost.StartAsync(configuration: On()).SeededAsync();
        await using var restarted = await seeded.RestartAsync();
        var cache = restarted.Services.GetRequiredService<PageCache>();
        Assert.Equal(0, cache.Count);
        var first = await restarted.GetAsync("/en");
        Assert.Equal("miss", first.Header("X-Aronia-Cache"));
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public async Task It_is_off_until_a_size_is_set()
    {
        await using var host = await SiteHost.StartAsync().SeededAsync();
        await host.GetAsync("/en/jam");
        Assert.Null((await host.GetAsync("/en/jam")).Header("X-Aronia-Cache"));
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task Publishing_drops_the_pages_that_read_the_entry_and_no_others()
    {
        await using var host = await StartAsync();
        foreach (var path in new[] { "/en/jam", "/en/chutney" })
        {
            await host.GetAsync(path);
            Assert.Equal("hit", await CacheAsync(host, path));
        }

        // The person the story names, not the story itself.
        await PublishAsync(host, "kari", new JsonObject { ["name"] = "Kari Nordmann" });
        await FollowAsync(host);

        var jam = await host.GetAsync("/en/jam");
        Assert.Equal("miss", jam.Header("X-Aronia-Cache"));
        Assert.Contains("Kari Nordmann", jam.Text, StringComparison.Ordinal);
        Assert.Equal("hit", await CacheAsync(host, "/en/chutney"));
    }

    [Fact]
    public async Task Renaming_a_page_drops_those_below_it_and_moving_it_those_that_link_below_it()
    {
        await using var host = await SiteHost.StartAsync(configuration: On()).SeededAsync(
            SiteHost.Page("story", "deep", "chutney", "Deep"),
            SiteHost.Page("story", "links", "home", "Links", "\"more\": { \"kind\": \"internal\", \"ref\": { \"$key\": \"deep\" } }"));
        await FollowAsync(host);
        Assert.Contains(">Chutney</a>", (await host.GetAsync("/en/chutney/deep")).Text, StringComparison.Ordinal);
        await PublishAsync(host, "chutney", new JsonObject { ["heading"] = "Relished" });
        await FollowAsync(host);
        Assert.Contains(">Relished</a>", (await host.GetAsync("/en/chutney/deep")).Text, StringComparison.Ordinal);

        Assert.Contains("href=\"/en/chutney/deep\"", (await host.GetAsync("/en/links")).Text, StringComparison.Ordinal);
        await PublishAsync(host, "chutney", new JsonObject { ["slug"] = "relished" });
        await FollowAsync(host);
        Assert.Contains("href=\"/en/relished/deep\"", (await host.GetAsync("/en/links")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Moving_a_page_drops_those_that_link_to_a_fallback_below_it()
    {
        // "leaf" has no nb variant: it is served at an nb address with en's content.
        await using var host = await SiteHost.StartAsync(configuration: On(), site: null).SeededAsync(
            SiteHost.Page("home", "start", null, "Start", site: "hosts"), SiteHost.Variant("start", "nb", "start", "Begynnelsen"),
            SiteHost.Page("story", "sec", "start", "Section", site: "hosts"), SiteHost.Variant("sec", "nb", "seksjon", "Seksjon"),
            SiteHost.Page("story", "leaf", "sec", "Leaf", site: "hosts"),
            SiteHost.Page("story", "links", "start", "Lenker", "\"more\": { \"kind\": \"internal\", \"ref\": { \"$key\": \"leaf\" } }", site: "hosts", locale: "nb"));
        await FollowAsync(host);
        Assert.Contains("href=\"/seksjon/leaf\"", (await host.GetAsync("https://example.no/links")).Text, StringComparison.Ordinal);
        Assert.Equal("hit", await CacheAsync(host, "https://example.no/links"));
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("https://example.no/seksjon/leaf")).Status);

        var edited = await host.SendAsync($"entries/{SiteHost.Id("sec")}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "del" }, ["locale"] = "nb" }, HttpMethod.Patch);
        Assert.True(edited.Status == HttpStatusCode.OK, edited.Text);
        var published = await host.SendAsync($"entries/{SiteHost.Id("sec")}/publish", new JsonObject { ["locales"] = new JsonArray("nb") });
        Assert.True(published.Status == HttpStatusCode.OK, published.Text);
        await FollowAsync(host);
        Assert.Contains("href=\"/del/leaf\"", (await host.GetAsync("https://example.no/links")).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("https://example.no/del/leaf")).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await host.GetAsync("https://example.no/seksjon/leaf")).Status);
    }

    [Fact]
    public async Task Publishing_a_manual_redirect_drops_a_kept_page_that_resolved_its_address()
    {
        await using var host = await StartAsync();
        var url = "/en?probe=/en/old";
        var miss = await host.GetAsync(url);
        Assert.Contains("r:main:en", miss.Tags);
        Assert.Equal("hit", await CacheAsync(host, url));

        var made = await host.SendAsync("entries", new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main",
            ["fields"] = new JsonObject { ["from"] = "/en/old", ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "/en/jam" } },
        });
        Assert.Equal(HttpStatusCode.Created, made.Status);
        var redirect = (string)made.Json["entry"]!["id"]!;
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync($"entries/{redirect}/publish", new JsonObject())).Status);
        await FollowAsync(host);

        var after = await host.GetAsync(url);
        Assert.Equal("miss", after.Header("X-Aronia-Cache"));
        Assert.Contains("r:main:en", after.Tags);
    }

    [Fact]
    public async Task A_page_that_shows_search_results_is_never_kept()
    {
        // The search index trails publishing, and no event says when it caught up.
        await using var host = await SiteHost.StartAsync(configuration: On()).SeededAsync(SiteHost.Page("plain", "find", "home", "Search"));
        await FollowAsync(host);
        for (var i = 0; i < 2; i++)
        {
            var page = await host.GetAsync("/en/find");
            Assert.Contains("results", page.Text, StringComparison.Ordinal);
            Assert.NotEqual("hit", page.Header("X-Aronia-Cache"));
        }
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_page_whose_search_fell_back_to_full_text_is_no_store()
    {
        await using var host = await SiteHost.StartAsync(configuration: On(),
                more: cms => cms.Services.AddSingleton<IQueryEmbedder>(new FallbackEmbedder()))
            .SeededAsync(SiteHost.Page("plain", "find", "home", "Search"));
        await FollowAsync(host);
        var page = await host.GetAsync("/en/find?mode=semantic");
        Assert.Contains("results", page.Text, StringComparison.Ordinal);
        Assert.Equal(("no-store", (string?)null), (page.Header("Cache-Control"), page.Header("X-Aronia-Cache")));
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);
    }

    [Fact]
    public async Task A_page_whose_template_caught_a_failed_read_is_no_store_and_never_kept()
    {
        await using var host = await SiteHost.StartAsync(configuration: On()).SeededAsync(SiteHost.Page("plain", "people", "home", "People"));
        await FollowAsync(host);
        var url = $"/en/people?read={SiteHost.Id("nora")}";
        var failed = await host.GetAsync(url, headers: ("X-Fail-Read", "all"));
        Assert.Contains(">unavailable<", failed.Text, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.OK, "no-store", (string?)null, (string?)null),
            (failed.Status, failed.Header("Cache-Control"), failed.Header("ETag"), failed.Header("X-Aronia-Cache")));
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);

        var working = await host.GetAsync(url);
        Assert.Equal("miss", working.Header("X-Aronia-Cache"));
        Assert.Contains(">Nora<", working.Text, StringComparison.Ordinal);
        Assert.Equal("hit", (await host.GetAsync(url)).Header("X-Aronia-Cache"));
    }

    [Fact]
    public async Task A_failure_among_reads_made_at_once_is_remembered()
    {
        await using var host = await SiteHost.StartAsync(configuration: On()).SeededAsync(SiteHost.Page("plain", "people", "home", "People"));
        await FollowAsync(host);
        var url = $"/en/people?read={SiteHost.Id("nora")}&read={SiteHost.Id("kari")}";
        var failed = await host.GetAsync(url, headers: ("X-Fail-Read", SiteHost.Id("nora").ToString()));
        Assert.Contains(">unavailable<", failed.Text, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.OK, "no-store", (string?)null, (string?)null),
            (failed.Status, failed.Header("Cache-Control"), failed.Header("ETag"), failed.Header("X-Aronia-Cache")));
        Assert.Equal(0, host.Services.GetRequiredService<PageCache>().Count);

        var working = await host.GetAsync(url);
        Assert.Equal("miss", working.Header("X-Aronia-Cache"));
        Assert.Contains(">Nora, Kari Ås<", working.Text, StringComparison.Ordinal);
        Assert.Equal("hit", (await host.GetAsync(url)).Header("X-Aronia-Cache"));
    }

    [Fact]
    public async Task A_read_refused_for_its_size_is_no_store_and_works_once_the_content_is_smaller()
    {
        await using var host = await SiteHost.StartAsync(configuration: On(("Aronia:Query:MaxExpandedSize", "3000"))).SeededAsync(
            SiteHost.Page("plain", "people", "home", "People"),
            $$"""{ "create": "person", "key": "long", "fields": { "name": "{{new string('n', 5000)}}" } }""",
            """{ "create": "person", "key": "ola", "fields": { "name": "Ola", "editor": { "$key": "long" } } }""");
        await FollowAsync(host);
        var url = $"/en/people?read={SiteHost.Id("ola")}";
        var refused = await host.GetAsync(url);
        Assert.Contains(">restricted<", refused.Text, StringComparison.Ordinal);

        await PublishAsync(host, "long", new JsonObject { ["name"] = "Short" });
        await FollowAsync(host);
        var after = await host.GetAsync(url);
        Assert.Equal(("no-store", "miss", true), (refused.Header("Cache-Control"), after.Header("X-Aronia-Cache"), after.Text.Contains(">Ola<", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_restricted_entry_caught_by_the_template_does_not_count_as_a_failed_read()
    {
        await using var host = await SiteHost.StartAsync(configuration: On()).SeededAsync(SiteHost.Page("plain", "people", "home", "People"));
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{SiteHost.Id("nora")}'");
        await FollowAsync(host);
        var url = $"/en/people?read={SiteHost.Id("nora")}";
        var first = await host.GetAsync(url);
        Assert.Contains(">restricted<", first.Text, StringComparison.Ordinal);
        Assert.Equal("private, max-age=0", first.Header("Cache-Control"));
        Assert.NotNull(first.Header("ETag"));
    }

    [Fact]
    public async Task A_page_made_members_only_or_unpublished_is_dropped()
    {
        await using var host = await StartAsync();
        foreach (var (key, operation, body, status) in new[]
        {
            ("jam", "visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") }, HttpStatusCode.Unauthorized),
            ("chutney", "unpublish", new JsonObject(), HttpStatusCode.NotFound),
        })
        {
            await host.GetAsync("/en/" + key);
            Assert.Equal("hit", await CacheAsync(host, "/en/" + key));
            var reply = await host.SendAsync($"entries/{SiteHost.Id(key)}/{operation}", body);
            Assert.True(reply.Status == HttpStatusCode.OK, reply.Text);
            await FollowAsync(host);
            Assert.Equal(status, (await host.GetAsync("/en/" + key)).Status);
        }
    }

    [Fact]
    public async Task Sites_and_locales_with_a_host_each_never_share_a_page()
    {
        await using var host = await SiteHost.StartAsync(configuration: On(), site: null).SeededAsync(
            SiteHost.Page("home", "start", null, "Start", site: "hosts"), SiteHost.Variant("start", "nb", "start", "Begynnelsen"));
        await FollowAsync(host);
        foreach (var state in new[] { "miss", "hit" })
        {
            foreach (var (url, heading) in new[] { ("https://example.com/", "Start"), ("https://example.no/", "Begynnelsen"), ("https://www.example.com/en", "Hjem på Ås") })
            {
                var page = await host.GetAsync(url);
                Assert.Equal((url, state), (url, page.Header("X-Aronia-Cache")));
                Assert.Contains("<h1>" + heading, page.Text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task A_publish_is_seen_without_being_asked_for()
    {
        await using var host = await StartAsync();
        await host.GetAsync("/en/jam");
        await PublishAsync(host, "jam", new JsonObject { ["heading"] = "Plum jam" });
        // The loop is woken by the commit: the test's clock stands still, so its interval never passes.
        for (var i = 0; i < 200; i++)
        {
            if ((await host.GetAsync("/en/jam")).Text.Contains("Plum jam", StringComparison.Ordinal))
            {
                return;
            }
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.Fail("The page was never rendered again.");
    }

    [Fact]
    public async Task Another_host_and_a_site_only_host_drop_what_this_one_publishes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "One process has a SQLite database.");
        await using var host = await StartAsync();
        await using var other = await host.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "site" });
        await FollowAsync(other);
        await other.GetAsync("/en/jam");
        Assert.Equal("hit", await CacheAsync(other, "/en/jam"));

        await PublishAsync(host, "jam", new JsonObject { ["heading"] = "Plum jam" });
        await FollowAsync(other);
        Assert.Contains("Plum jam", (await other.GetAsync("/en/jam")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_transaction_elsewhere_does_not_hold_a_purge_back()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite has one writer, so no event waits for another transaction.");
        await using var host = await StartAsync();
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT pg_current_xact_id()";
            await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        }

        await host.GetAsync("/en/jam");
        await PublishAsync(host, "jam", new JsonObject { ["heading"] = "Plum jam" });
        await FollowAsync(host);
        Assert.Contains("Plum jam", (await host.GetAsync("/en/jam")).Text, StringComparison.Ordinal);
        // The event is read again while the transaction is open, and purges only once.
        await FollowAsync(host);
        Assert.Equal("hit", await CacheAsync(host, "/en/jam"));
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
        await FollowAsync(host);
        Assert.Equal("hit", await CacheAsync(host, "/en/jam"));
    }

    [Fact]
    public async Task Previews_groups_other_hosts_and_other_answers_are_never_kept()
    {
        await using var host = await StartAsync(o => o.VisitorGroups = c =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(c.Request.Headers["X-Groups"] is [{ } groups] ? groups.Split(',', StringSplitOptions.RemoveEmptyEntries) : null));
        var cache = host.Services.GetRequiredService<PageCache>();
        foreach (var path in new[] { "/en/nothing", "/en/jam/data.json", "/sitemap.xml", "https://old.example.com/en/jam", "https://made-up.example.org/en/jam", "/en/search" })
        {
            await host.GetAsync(path);
            Assert.True(cache.Count == 0, path);
        }
        await host.GetAsync("/en/jam", headers: ("X-Groups", "members"));
        await host.GetAsync("/en/jam", HttpMethod.Head);
        Assert.Equal(0, cache.Count);

        await host.GetAsync("/en/jam");
        Assert.Equal(1, cache.Count);
        var member = await host.GetAsync("/en/jam", headers: ("X-Groups", "members"));
        Assert.Equal((null, "private, max-age=0"), (member.Header("X-Aronia-Cache"), member.Header("Cache-Control")));
        Assert.Equal(HttpStatusCode.PermanentRedirect, (await host.GetAsync("https://old.example.com/en/jam")).Status);
        Assert.Null(await CacheAsync(host, "https://made-up.example.org/en/jam"));

        // An editor's preview shows the draft, and visitors go on getting what is published.
        await host.EditAsync("jam", new JsonObject { ["heading"] = "Drafted" });
        var token = (string)(await host.SendAsync("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Json["secret"]!;
        var entered = await host.GetAsync("/__aronia/preview", HttpMethod.Post,
            new FormUrlEncodedContent([new("token", token), new("path", "/en/jam")]), ("Sec-Fetch-Site", "same-origin"));
        var preview = await host.GetAsync(entered.Header("Location")!, headers: ("Cookie", string.Join("; ", entered.Cookies.Select(c => c.Split(';')[0]))));
        Assert.Null(preview.Header("X-Aronia-Cache"));
        Assert.Contains("Drafted", preview.Text, StringComparison.Ordinal);
        var visitor = await host.GetAsync("/en/jam");
        Assert.Equal("hit", visitor.Header("X-Aronia-Cache"));
        Assert.DoesNotContain("Drafted", visitor.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_app_adds_to_an_answer_is_added_to_a_kept_page_too()
    {
        var answers = 0;
        await using var host = await StartAsync(more: cms => cms.Services.AddSingleton<IStartupFilter>(new Before(async (context, next) =>
        {
            context.Response.Headers["X-Answer"] = (++answers).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (context.Request.Headers.ContainsKey("X-Cookie"))
            {
                context.Response.Headers.Append("Set-Cookie", "a=b");
            }
            if (context.Request.Headers["X-Vary"] is [{ } vary])
            {
                context.Response.Headers.Vary = vary;
            }
            if (context.Request.Headers.ContainsKey("X-Basket"))
            {
                context.Response.Headers.CacheControl = "private, no-store";
            }
            if (context.Request.Headers.ContainsKey("X-Session"))
            {
                // As a session does: its cookie and no-store come as the response starts.
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.Append("Set-Cookie", "session=1");
                    context.Response.Headers.CacheControl = "no-cache,no-store";
                    return Task.CompletedTask;
                });
            }
            if (context.Request.Headers.ContainsKey("X-Nonce"))
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.ContentSecurityPolicy = "script-src 'nonce-abc'";
                    return Task.CompletedTask;
                });
            }
            if (context.Request.Headers.ContainsKey("X-User"))
            {
                context.User = new(new System.Security.Claims.ClaimsIdentity("test"));
            }
            await next();
        })));
        var cache = host.Services.GetRequiredService<PageCache>();
        await host.GetAsync("/en/jam", headers: ("X-Cookie", "1"));
        await host.GetAsync("/en/jam", headers: ("X-Vary", "Cookie"));
        foreach (var own in new[] { "X-User", "X-Basket", "X-Session", "X-Nonce" })
        {
            await host.GetAsync("/en/jam", headers: (own, "1"));
        }
        Assert.Equal(0, cache.Count);

        var first = await host.GetAsync("/en/jam", headers: ("X-Vary", "Accept-Encoding"));
        var second = await host.GetAsync("/en/jam");
        Assert.Equal(("miss", "hit"), (first.Header("X-Aronia-Cache"), second.Header("X-Aronia-Cache")));
        Assert.NotEqual(first.Header("X-Answer"), second.Header("X-Answer"));
        foreach (var own in new[] { ("X-User", "1"), ("X-Cookie", "1"), ("X-Vary", "Cookie") })
        {
            Assert.Null(await CacheAsync(host, "/en/jam", own));
        }
        Assert.Equal("private, no-store", (await host.GetAsync("/en/jam", headers: ("X-Basket", "1"))).Header("Cache-Control"));

        // What the middleware varies this answer by stays beside what the kept page varies by.
        var cors = await host.GetAsync("/en/jam", headers: ("X-Vary", "Origin"));
        Assert.Equal("hit", cors.Header("X-Aronia-Cache"));
        Assert.Contains("Origin", cors.Header("Vary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_is_kept_no_longer_than_its_cache_control_says()
    {
        await using var host = await StartAsync(o => o.CacheControl = "public, max-age=0, s-maxage=30");
        await host.GetAsync("/en/jam");
        host.Clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal("hit", await CacheAsync(host, "/en/jam"));
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        await FollowAsync(host);
        Assert.Equal("miss", await CacheAsync(host, "/en/jam"));
    }

    [Fact]
    public async Task A_link_with_campaign_parameters_gets_the_kept_page_and_keeps_none()
    {
        await using var host = await StartAsync();
        var cache = host.Services.GetRequiredService<PageCache>();
        await host.GetAsync("/en/jam?utm_source=mail");
        Assert.Equal(0, cache.Count);
        await host.GetAsync("/en/jam");
        Assert.Equal("hit", await CacheAsync(host, "/en/jam?utm_source=mail&gclid=1"));
        Assert.Equal("miss", await CacheAsync(host, "/en/jam?page=2"));
        for (var i = 0; i < 20; i++)
        {
            await host.GetAsync($"/en/jam?page={i}");
        }
        Assert.Equal(PageCache.MaxVariants, cache.Count);
        // The page itself stays, whatever is asked for beside it, and a port nobody configured isn't kept.
        Assert.Equal("hit", await CacheAsync(host, "/en/jam"));
        Assert.Null(await CacheAsync(host, "https://www.example.com:8443/en/jam"));
    }

    [Fact]
    public async Task A_bots_fetch_of_a_kept_page_is_counted()
    {
        var counted = new Counted();
        await using var host = await StartAsync(more: cms => cms.Services.AddSingleton<IStatisticsCollector>(counted));
        var tag = (await host.GetAsync("/en/jam")).Header("ETag")!;
        (string, string) bot = ("User-Agent", StatisticsTests.Gpt);
        Assert.Equal("hit", (await host.GetAsync("/en/jam", headers: bot)).Header("X-Aronia-Cache"));
        Assert.Equal(HttpStatusCode.NotModified, (await host.GetAsync("/en/jam", headers: [bot, ("If-None-Match", tag)])).Status);
        Assert.Equal([(SiteHost.Id("jam"), "en"), (SiteHost.Id("jam"), "en")], counted.Events.Select(e => (e.Entry!.Value, e.Locale!)));
    }

    private sealed class Counted : IStatisticsCollector
    {
        public System.Collections.Concurrent.ConcurrentQueue<StatisticsEvent> Events { get; } = new();

        public void Add(StatisticsEvent e) => Events.Enqueue(e);
    }

    private sealed class Before(Func<HttpContext, Func<Task>, Task> step) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(step);
            next(app);
        };
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The cache alone
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly FakeTimeProvider s_clock = new();

    private static PageCache Alone(FakeTimeProvider? clock = null, int megabytes = 1)
    {
        var cache = new PageCache(new PageCacheOptions { Megabytes = megabytes }, clock ?? s_clock);
        cache.Followed((clock ?? s_clock).GetUtcNow());
        return cache;
    }

    private static PageKey Key(string path) => PageKey.Of("main", new Uri("https://www.example.com" + path));

    private static KeptPage Page(int bytes, params string[] tags) => new(new byte[bytes], [], null, tags, null!, Guid.Empty, "en");

    private static bool Keep(PageCache cache, string path, KeptPage page, long? ticket = null) => cache.Keep(Key(path), ticket ?? cache.Begin()!.Value, page, TimeSpan.FromHours(1));

    [Fact]
    public void A_page_read_before_a_purge_of_its_tags_is_not_kept()
    {
        var cache = Alone();
        var ticket = cache.Begin();
        cache.Purge(["e:1"]);
        Assert.False(Keep(cache, "/a", Page(10, "e:1", "e:2"), ticket));
        Assert.True(Keep(cache, "/b", Page(10, "e:2"), ticket));
        Assert.True(Keep(cache, "/a", Page(10, "e:1")));
        cache.Purge(["s:main"]);
        Assert.Equal((0, 0L), (cache.Count, cache.Bytes));

        ticket = cache.Begin();
        cache.Clear();
        Assert.False(Keep(cache, "/b", Page(10, "e:2"), ticket));
        // More tags than it remembers: what was being rendered then isn't kept, whatever it read.
        ticket = cache.Begin();
        cache.Purge([.. Enumerable.Range(0, 30_000).Select(i => $"e:x{i}")]);
        Assert.False(Keep(cache, "/b", Page(10, "e:2"), ticket));
        Assert.True(Keep(cache, "/b", Page(10, "e:2")));
    }

    [Fact]
    public void The_page_used_longest_ago_goes_first_and_a_large_one_is_not_kept()
    {
        var cache = Alone();
        Assert.False(Keep(cache, "/large", Page(300_000, "e:1")));
        for (var i = 0; i < 5; i++)
        {
            Assert.True(Keep(cache, $"/{i}", Page(200_000, "e:1")));
        }
        Assert.NotNull(cache.Find(Key("/0"), null!));
        Assert.True(Keep(cache, "/5", Page(200_000, "e:1")));
        Assert.NotNull(cache.Find(Key("/0"), null!));
        Assert.Null(cache.Find(Key("/1"), null!));
        Assert.InRange(cache.Bytes, 1, 1024 * 1024);
    }

    [Fact]
    public void It_answers_only_while_the_log_is_followed()
    {
        var clock = new FakeTimeProvider();
        var cache = Alone(clock);
        Keep(cache, "/a", Page(10, "e:1"));
        clock.Advance(PageCache.Unfollowed);
        Assert.Null(cache.Find(Key("/a"), null!));
        Assert.Null(cache.Begin());
        cache.Followed(clock.GetUtcNow());
        Assert.NotNull(cache.Find(Key("/a"), null!));
    }

    [Fact]
    public void A_page_rendered_with_another_model_is_a_miss()
    {
        static SchemaView View() => (SchemaView)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SchemaView));
        var cache = Alone();
        var (old, now) = (View(), View());
        Keep(cache, "/a", Page(10, "e:1") with { View = old });
        Assert.NotNull(cache.Find(Key("/a"), old));
        Assert.Null(cache.Find(Key("/a"), now));
        Assert.Equal(0, cache.Count);
    }

    /// <summary>An event log in memory: events with their transactions, and those still open.</summary>
    private sealed class Log : IEventLog
    {
        private readonly List<(EventCursor Cursor, string Tag)> _events = [];

        public HashSet<ulong> Open { get; } = [];

        public bool Down { get; set; }

        /// <summary>What happens after the next read.</summary>
        public Action? Then { get; set; }

        public void Add(ulong transaction, string tag) => _events.Add((new EventCursor(transaction, _events.Count + 1), tag));

        private ulong Horizon => Open.Count > 0 ? Open.Min() : ulong.MaxValue;

        private IEnumerable<(EventCursor Cursor, string Tag)> Committed => Down ? throw new InvalidOperationException("The log is down.")
            : _events.Where(e => !Open.Contains(e.Cursor.TxId)).OrderBy(e => e.Cursor.TxId).ThenBy(e => e.Cursor.Position);

        public ValueTask<EventCursor> GetEndAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Committed.LastOrDefault(e => e.Cursor.TxId < Horizon).Cursor);

        public ValueTask<IReadOnlyList<EventTags>> ReadTagsAsync(EventCursor after, int limit, CancellationToken cancellationToken)
        {
            IReadOnlyList<EventTags> read = [.. Committed.Where(e => e.Cursor.IsAfter(after)).Take(limit).Select(e => new EventTags(e.Cursor, e.Cursor.TxId < Horizon, [e.Tag]))];
            (var then, Then) = (Then, null);
            then?.Invoke();
            return ValueTask.FromResult(read);
        }

        public ValueTask<IReadOnlyList<LoggedEvent>> ReadAsync(EventCursor after, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<EventHint>> ReadHintsAsync(EventCursor after, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<bool> KnowsAsync(EventCursor cursor, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<IEventBatch?> ClaimAsync(string consumer, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<EventCursor?> GetCursorAsync(string consumer, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static PageCacheFollower Follower(PageCache cache, Log log) => new(cache, null!, log, null!, null!, s_clock, null!);

    [Fact]
    public async Task An_event_that_commits_between_two_batches_is_not_skipped()
    {
        var (cache, log, ct) = (Alone(), new Log(), TestContext.Current.CancellationToken);
        using var follower = Follower(cache, log);
        await follower.FollowAsync(ct);
        Keep(cache, "/late", Page(10, "e:late"));
        Keep(cache, "/early", Page(10, "e:7"));

        // One transaction is open while a later one has more events than a batch, and commits between the two batches.
        log.Open.Add(50);
        log.Add(50, "e:late");
        for (var i = 0; i < 1500; i++)
        {
            log.Add(60, $"e:{i}");
        }
        log.Then = () => log.Open.Clear();
        await follower.FollowAsync(ct);
        Assert.Null(cache.Find(Key("/early"), null!));
        // What was purged once isn't again when its turn comes.
        Keep(cache, "/early", Page(10, "e:7"));
        await follower.FollowAsync(ct);
        Assert.Null(cache.Find(Key("/late"), null!));
        Assert.NotNull(cache.Find(Key("/early"), null!));
    }

    [Fact]
    public async Task After_a_failure_it_starts_empty_at_the_logs_end()
    {
        var (cache, log, ct) = (Alone(), new Log(), TestContext.Current.CancellationToken);
        using var follower = Follower(cache, log);
        await follower.FollowAsync(ct);
        Keep(cache, "/a", Page(10, "e:1"));
        log.Down = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => follower.FollowAsync(ct));
        Assert.NotNull(cache.Find(Key("/a"), null!));
        log.Down = false;
        await follower.FollowAsync(ct);
        Assert.Null(cache.Find(Key("/a"), null!));
        Assert.True(Keep(cache, "/a", Page(10, "e:1")));
    }

    [Theory]
    [InlineData("public, max-age=0, s-maxage=31536000, stale-while-revalidate=60", 3600)]
    [InlineData("public, max-age=60", 60)]
    [InlineData("public, max-age=0", null)]
    [InlineData("public, max-age=60, s-maxage=0", null)]
    [InlineData("public, no-cache, s-maxage=60", null)]
    [InlineData("private, max-age=60", null)]
    [InlineData("no-store", null)]
    [InlineData("max-age=60", null)]
    [InlineData("", null)]
    public void How_long_an_answer_may_be_kept(string cacheControl, int? seconds) =>
        Assert.Equal(seconds, (int?)PageCache.LifetimeOf(cacheControl)?.TotalSeconds);

    [Fact]
    public void A_nonce_and_what_it_varies_by_are_found()
    {
        Assert.True(PageCache.HasNonce("<script nonce=\"x\"></script>"u8));
        Assert.False(PageCache.HasNonce("<p>a nonce</p>"u8));
        Assert.True(PageCache.CoversVary("Accept-Encoding, Host"));
        Assert.False(PageCache.CoversVary("Host, Cookie"));
        Assert.False(PageCache.CoversVary("*"));
        Assert.False(PageCache.CoversVary("Origin"));
        Assert.True(PageCache.IsNeutral("Origin, Accept-Encoding"));
    }
}


/// <summary>A query embedder that is ready but has no embedding for any query: searches fall back to full text.</summary>
internal sealed class FallbackEmbedder : IQueryEmbedder
{
    public bool Ready => true;

    public string ExtensionSchema => "public";

    public int Candidates => 200;

    public bool TryGetCached(string text, [NotNullWhen(true)] out float[]? embedding)
    {
        embedding = null;
        return false;
    }

    public ValueTask<float[]?> EmbedQueryAsync(string text, CancellationToken cancellationToken) => ValueTask.FromResult<float[]?>(null);
}
