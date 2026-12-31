using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Statistics;
using Aronia.Testing;
using Aronia.TestStorage;
using static Aronia.IntegrationTests.Statistics.Stats;

namespace Aronia.IntegrationTests.Statistics;

/// <summary>What comes in (docs/spec/10-platform.md#statistics, docs/spec/09-security.md#statistics): the endpoint, its token, what is counted, dropped and capped, and the flush.</summary>
public sealed class StatisticsCollectTests
{
    private const string Url = "statistics/collect";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> SendAsync(HttpClient client, HttpContent content)
    {
        var response = await client.PostAsync(new Uri(Url, UriKind.Relative), content, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct), response);
    }

    private static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");

    /// <summary>.NET throws once such a host name is read, which lost the event.</summary>
    [Fact]
    public async Task An_event_with_a_malformed_host_is_no_failure()
    {
        await using var host = await StartAsync();
        using var site = host.CreateAuthoringClient(await TokenAsync(host));
        var (status, body, _) = await SendAsync(site, Json(Body([Missing("/a").On("main", "\u200E\u200E\u200E\u2066"), Missing("/a")]).ToJsonString()));
        Assert.Equal((HttpStatusCode.NoContent, ""), (status, body));
        await FlushAsync(host);
        Assert.Equal(2, (int)Assert.Single((await ReadAsync(host, "missing"))["items"]!.AsArray())!["requests"]!);

        // Where a view came from, and the host it was on.
        var home = await PageAsync(host, "home");
        await CountAsync(host, [View(home, "\u200E\u200E\u200E\u2066"), View(home).On("main", "\u200E\u200E\u200E\u2066"), View(home)]);
        Assert.Equal((3, 0), await ViewsAsync(host, "main"));
    }

    [Fact]
    public async Task Every_event_is_counted_over_http_with_the_sites_token()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var about = await PageAsync(host, "about", home);
        using var site = host.CreateAuthoringClient(await TokenAsync(host));

        var (status, body, response) = await SendAsync(site, Json(Body(
        [
            View(home, "www.google.com"), View(home, "chatgpt.com"), View(home), View(about, entrance: false),
            Searched("Parental  LEAVE", 5, click: about), .. Searched("parental leave", 4).Times(3), Click("parental leave", about),
            Missing("/old?x=1"), Missing("/old/"),
            Fetch(home), Fetch(home, ClaudeUser), Fetch(about, GoogleBot), FetchMissing("/old", SearchBot),
        ]).ToJsonString()));
        Assert.Equal((HttpStatusCode.NoContent, ""), (status, body));
        Assert.True(response.Headers.CacheControl!.NoStore);
        await FlushAsync(host);

        var totals = await ReadAsync(host, "site");
        Assert.Equal((4, 3, 2), ((int)totals["views"]!, (int)totals["entrances"]!, (int)totals["fetches"]!));
        Assert.Equal(28, totals["viewSeries"]!.AsArray().Count);
        Assert.Equal(4, (int)totals["viewSeries"]![27]!);
        Assert.Equal("2027-02-02", (string?)totals["from"]);
        Assert.Equal("2027-03-01", (string?)totals["to"]);
        Assert.Null(totals["change"]);
        Assert.True((bool)totals["collecting"]!["on"]!);
        Assert.Equal("2027-03-01", (string?)totals["collecting"]!["people"]!["since"]);

        var search = Assert.Single((await ReadAsync(host, "searches"))["items"]!.AsArray())!;
        Assert.Equal(("parental leave", 4, 4, 0, 2, 0.5), ((string?)search["term"], (int)search["searches"]!, (int)search["results"]!, (int)search["withoutResults"]!, (int)search["clicks"]!, (double)search["clickRate"]!));
        var opened = Assert.Single(search["entries"]!.AsArray())!;
        Assert.Equal((about, "Heading about", "/about", 2), ((string?)opened["entry"]!["id"], (string?)opened["entry"]!["title"], (string?)opened["entry"]!["url"], (int)opened["clicks"]!));

        var missing = Assert.Single((await ReadAsync(host, "missing"))["items"]!.AsArray())!;
        Assert.Equal(("/old", null, 2, false), ((string?)missing["path"], (string?)missing["locale"], (int)missing["requests"]!, (bool)missing["resolves"]!));
        var asked = Assert.Single((await ReadAsync(host, "missing", "site=main&by=bots"))["items"]!.AsArray())!;
        Assert.Equal(("OAI-SearchBot", "aiSearch", 1), ((string?)asked["bots"]![0]!["bot"], (string?)asked["bots"]![0]!["kind"], (int)asked["bots"]![0]!["requests"]!));

        var from = await ReadAsync(host, "referrers");
        Assert.Equal(3, (int)from["entrances"]!);
        Assert.Equal(["search:1", "ai:1", "social:0", "direct:1", "other:0"], from["groups"]!.AsArray().Select(g => $"{g!["group"]}:{g["entrances"]}"));
        Assert.Equal(["chatgpt.com:ChatGPT", "google.com:"], from["hosts"]!.AsArray().Select(h => $"{h!["host"]}:{h["name"]}"));
        Assert.Equal(0, (int)from["other"]!["entrances"]!);

        var bots = await ReadAsync(host, "bots");
        Assert.Equal(["person:1", "aiSearch:0", "training:1", "search:1", "other:0"], bots["kinds"]!.AsArray().Select(k => $"{k!["kind"]}:{k["fetches"]}"));
        Assert.Equal("Claude-User", (string?)bots["kinds"]![0]!["bots"]![0]!["bot"]);
    }

    [Fact]
    public async Task Only_a_service_token_that_names_the_scope_sends_counts()
    {
        await using var host = await StartAsync();
        var body = Body([Missing("/old")]).ToJsonString();
        async Task<Reply> With(string? token)
        {
            using var client = host.CreateAuthoringClient(token);
            return await client.PostJson(Url, JsonNode.Parse(body));
        }
        (await With(null)).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");
        (await With("ars_" + new string('x', 32))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await With("something else")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        // The local developer, an administrator's personal token, and a service token with everything else.
        (await With(AroniaTestHost.DevelopmentToken)).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        (await With((await host.ExecuteAsync(new CreateToken { Name = "laptop", Scopes = ["admin", "statistics:collect"] })).Secret)).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        (await With(await TokenAsync(host, "admin"))).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        (await With((await host.ExecuteAsync(new CreateToken { Name = "web", Kind = TokenKinds.Read, Site = "main" })).Secret)).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        // With another scope beside it, it is still a token that may send.
        (await With(await TokenAsync(host, "statistics:collect", "content:read"))).Expect(HttpStatusCode.NoContent);

        var token = await host.ExecuteAsync(new CreateToken { Name = "site", Kind = TokenKinds.Service, Scopes = ["statistics:collect"] });
        (await With(token.Secret)).Expect(HttpStatusCode.NoContent);
        await host.ExecuteAsync(new RevokeToken { Token = token.Token.Id });
        (await With(token.Secret)).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenRevoked");
        await FlushAsync(host);
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT sum(requests) FROM aronia.statistics_missing"));
    }

    [Fact]
    public async Task The_collecting_token_runs_no_operation_and_reads_nothing_more_than_anybody()
    {
        await using var host = await StartAsync();
        await PageAsync(host, "home");
        var secret = await TokenAsync(host);
        var actor = await host.Services.GetRequiredService<TokenAuthenticator>().AuthenticateAsync(secret, Ct);
        var policy = host.Services.GetRequiredService<IOperationPolicy>();
        var operations = host.Services.GetRequiredService<OperationCatalog>().Operations;
        Assert.Contains(operations, o => o.Metadata.Name == "statistics.findings");
        foreach (var operation in operations)
        {
            var refused = await policy.AuthorizeAsync(actor, operation, new object(), Ct);
            Assert.True(refused?.Reason == "missingScope", operation.Metadata.Name);
        }
        using var client = host.CreateAuthoringClient(secret);
        foreach (var path in new[] { "status", "access", "entries", "statistics/site", "sites/main/tree" })
        {
            (await client.GetJson(path)).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        }
        // The Query API takes no authoring token at all.
        using var request = new HttpRequestMessage(HttpMethod.Get, "sites/main/resolve?path=/");
        request.Headers.Authorization = new("Bearer", secret);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Query.SendAsync(request, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_token_without_scopes_asked_for_never_sends_counts()
    {
        await using var host = await StartAsync();
        var token = await host.ExecuteAsync(new CreateToken { Name = "plain", Kind = TokenKinds.Service });
        Assert.DoesNotContain(Scopes.StatisticsCollect, token.Token.Scopes);
        Assert.Contains(Scopes.StatisticsCollect, Scopes.All);
        Assert.DoesNotContain(Scopes.StatisticsCollect, Scopes.Default);
    }

    [Fact]
    public async Task A_body_that_isnt_one_is_refused_whole()
    {
        await using var host = await StartAsync();
        using var site = host.CreateAuthoringClient(await TokenAsync(host));
        async Task Refused(HttpStatusCode status, HttpContent content, string? said = null)
        {
            var (got, body, _) = await SendAsync(site, content);
            Assert.True(got == status, $"{got}: {body}");
            Assert.Equal("usage", (string?)JsonNode.Parse(body)!["code"]);
            Assert.DoesNotContain("secret-text", body, StringComparison.Ordinal);
            if (said is not null)
            {
                Assert.Contains(said, body, StringComparison.Ordinal);
            }
        }
        await Refused(HttpStatusCode.UnsupportedMediaType, new StringContent(Body([Missing("/a")]).ToJsonString(), Encoding.UTF8, "text/plain"));
        await Refused(HttpStatusCode.UnsupportedMediaType, new ByteArrayContent([]));
        await Refused(HttpStatusCode.BadRequest, Json(""));
        await Refused(HttpStatusCode.BadRequest, Json("{ \"events\": ["));
        await Refused(HttpStatusCode.BadRequest, Json("[]"));
        await Refused(HttpStatusCode.BadRequest, Json("""{ "events": [], "more": 1 }"""));
        await Refused(HttpStatusCode.BadRequest, Json("""{ "events": ["\ud800"] }"""));
        await Refused(HttpStatusCode.BadRequest, Json(Body(Missing("/a").Times(101)).ToJsonString()), "at most 100");
        // One event it can't read refuses them all, and what is wrong is named, not repeated.
        foreach (var bad in new (JsonObject Event, string Says)[]
        {
            (Event("secret-text"), "'type'"), (Event("view", ("entry", "secret-text"), ("locale", "en"), ("entrance", true)), "'entry'"),
            (Event("view", ("entry", Guid.NewGuid().ToString()), ("locale", "en"), ("entrance", "yes")), "'entrance'"),
            (Event("search", ("term", "a"), ("locale", "en"), ("results", -1)), "'results'"), (Event("search", ("term", new string('a', 201)), ("locale", "en"), ("results", 1)), "'term'"),
            (Event("missing", ("path", "secret-text")), "'path'"), (Event("missing", ("path", "/a"), ("secret", 1)), "property"),
            (Event("fetch", ("userAgent", Gpt), ("entry", Guid.NewGuid().ToString()), ("locale", "en"), ("path", "/a")), "or a 'path'"), (Event("fetch", ("userAgent", Gpt)), "or a 'path'"),
        })
        {
            await Refused(HttpStatusCode.BadRequest, Json(Body([Missing("/good"), bad.Event]).ToJsonString()), bad.Says);
        }
        // Too large: said by the length, and found out while reading.
        await Refused(HttpStatusCode.RequestEntityTooLarge, Json(new string(' ', StatisticsEventJson.MaxBytes + 1)));
        using var chunked = new StreamContent(new Endless(1 << 20));
        chunked.Headers.ContentType = new("application/json");
        await Refused(HttpStatusCode.RequestEntityTooLarge, chunked);
        await FlushAsync(host);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_missing"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await site.GetAsync(new Uri(Url, UriKind.Relative), Ct)).StatusCode);
    }

    /// <summary>Spaces without a length, for a body whose size only reading tells.</summary>
    private sealed class Endless(int length) : Stream
    {
        private int _left = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, _left);
            Array.Fill(buffer, (byte)' ', offset, read);
            _left -= read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_rate_limit_counts_the_sites_token_as_itself()
    {
        await using var host = await StartAsync(new() { ["Aronia:RateLimits:Enabled"] = "true", ["Aronia:RateLimits:Statistics:PerActor"] = "3", ["Aronia:RateLimits:Statistics:PerNetwork"] = "1" });
        host.RemoteAddress = IPAddress.Parse("203.0.113.7");
        using var site = host.CreateAuthoringClient(await TokenAsync(host));
        for (var i = 0; i < 3; i++)
        {
            (await site.PostJson(Url, Body([Missing("/a")]))).Expect(HttpStatusCode.NoContent);
        }
        (await site.PostJson(Url, Body([Missing("/a")]))).Problem(HttpStatusCode.TooManyRequests, "rate_limited", "tooManyRequests");
        using var other = host.CreateAuthoringClient("ars_" + new string('x', 32));
        (await other.PostJson(Url, Body([Missing("/a")]))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await other.PostJson(Url, Body([Missing("/a")]))).Problem(HttpStatusCode.TooManyRequests, "rate_limited", "tooManyRequests");
    }

    [Fact]
    public async Task Only_published_entries_of_the_site_and_locale_count()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var docs = await PageAsync(host, "docs", site: "docs");
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", site: "main", parent: home));
        var gone = await PageAsync(host, "gone", home);
        (await host.Authoring.PostConfirmed($"entries/{gone}/unpublish")).Expect(HttpStatusCode.OK);
        var made = Guid.NewGuid().ToString();
        await CountAsync(host, [View(home), View(docs), View(draft), View(gone), View(made), View(home, locale: "nb"), View(docs).On("docs", "docs.example.com"), View(docs, locale: "xx").On("docs"),
            Fetch(docs), Fetch(gone), Searched("leave", click: gone), Click("leave", made), Click("leave", home), View(home).On("nowhere")]);
        Assert.Equal((1, 0), await ViewsAsync(host, "main"));
        Assert.Equal((1, 0), await ViewsAsync(host, "docs"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT sum(clicks) FROM aronia.statistics_searches"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_search_clicks"));
    }

    private static async Task<(int Views, int Fetches)> ViewsAsync(AroniaTestHost host, string site)
    {
        var totals = await ReadAsync(host, "site", $"site={site}");
        return ((int)totals["views"]!, (int)totals["fetches"]!);
    }

    [Fact]
    public async Task The_site_and_the_locale_of_an_address_come_from_the_host_when_the_front_end_names_none()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        JsonObject At(JsonObject e, string name)
        {
            e["site"] = null;
            e["host"] = name;
            return e;
        }
        await CountAsync(host, [At(View(home), "www.example.com"), At(View(home), "old.example.com:443"), At(View(home), "docs.example.com"), At(View(home), "elsewhere.example"),
            At(Missing("/borte"), "hosts.example.no"), At(Missing("/gone"), "hosts.example.com"), Missing("/unsaid").On("hosts", "preview.example.net"), At(Missing("/plain"), "docs.example.com")]);
        Assert.Equal((2, 0), await ViewsAsync(host, "main"));
        var missing = await ReadAsync(host, "missing", "site=hosts");
        Assert.Equal([":/unsaid", "en:/gone", "nb:/borte"], missing["items"]!.AsArray().Select(m => $"{m!["locale"]}:{m["path"]}"));
        Assert.Equal(["/borte"], (await ReadAsync(host, "missing", "site=hosts&locale=nb"))["items"]!.AsArray().Select(m => (string?)m!["path"]));
        Assert.Equal(["/plain"], (await ReadAsync(host, "missing", "site=docs&locale=en"))["items"]!.AsArray().Select(m => (string?)m!["path"]));
        Assert.Empty((await ReadAsync(host, "missing", "site=docs&locale=nb"))["items"]!.AsArray());
    }

    [Fact]
    public async Task An_entrance_from_the_site_itself_is_none()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [View(home, "www.example.com"), View(home, "example.com:443"), View(home, "old.example.com"), View(home, "docs.example.com"), View(home, "newsletter.example", source: "ChatGPT"),
            View(home, "newsletter.example", source: "newsletter"), View(home, "localhost:3000"), View(home, "192.0.2.4"), View(home, "a.example", entrance: false)]);
        var from = await ReadAsync(host, "referrers");
        Assert.Equal(5, (int)from["entrances"]!);
        Assert.Equal(["chatgpt.com", "docs.example.com", "newsletter.example"], from["hosts"]!.AsArray().Select(h => (string)h!["host"]!).Order());
        Assert.Equal(9, (int)(await ReadAsync(host, "site"))["views"]!);
    }

    [Fact]
    public async Task Past_a_days_cap_new_values_count_as_other_and_known_ones_as_themselves()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Statistics:MaxTermsPerDay"] = "2", ["Aronia:Statistics:MaxReferrersPerDay"] = "1", ["Aronia:Statistics:MaxMissingPerDay"] = "1", ["Aronia:Statistics:MinTermSearches"] = "1",
        });
        var home = await PageAsync(host, "home");
        // The most counted are kept first.
        await CountAsync(host, [.. Searched("one").Times(3), .. Searched("two").Times(3), Searched("three", 0, click: home), .. View(home, "a.example").Times(2), View(home, "b.example"), View(home),
            .. Missing("/a").Times(2), Missing("/b"), FetchMissing("/c"), .. FetchMissing("/d", SearchBot).Times(2)]);
        await CountAsync(host, [Searched("one"), Searched("four"), Click("one", home), View(home, "a.example"), View(home, "c.example"), Missing("/a"), Missing("/c"), FetchMissing("/d"), FetchMissing("/e")]);

        var searches = await ReadAsync(host, "searches");
        Assert.Equal(["one:4", "two:3"], searches["items"]!.AsArray().Select(s => $"{s!["term"]}:{s["searches"]}"));
        Assert.Equal((0, 2), ((int)searches["hidden"]!["searches"]!, (int)searches["other"]!["searches"]!));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT clicks FROM aronia.statistics_searches WHERE term = '*'"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_search_clicks"));
        var from = await ReadAsync(host, "referrers");
        Assert.Equal((6, 2, "a.example"), ((int)from["entrances"]!, (int)from["other"]!["entrances"]!, (string?)Assert.Single(from["hosts"]!.AsArray())!["host"]));
        var missing = await ReadAsync(host, "missing");
        Assert.Equal((2, "/a", 3), ((int)missing["other"]!["requests"]!, (string?)Assert.Single(missing["items"]!.AsArray())!["path"], (int)missing["items"]![0]!["requests"]!));
        var bots = await ReadAsync(host, "missing", "site=main&by=bots");
        Assert.Equal((2, "/d", 3), ((int)bots["other"]!["requests"]!, (string?)Assert.Single(bots["items"]!.AsArray())!["path"], (int)bots["items"]![0]!["requests"]!));
        // Tomorrow has room again.
        host.Clock.Advance(TimeSpan.FromDays(1));
        await CountAsync(host, [Searched("four")]);
        Assert.Contains("four", (await ReadAsync(host, "searches"))["items"]!.AsArray().Select(s => (string?)s!["term"]));
    }

    [Fact]
    public async Task A_part_switched_off_counts_nothing_of_its_own()
    {
        await using var host = await StartAsync(new() { ["Aronia:Statistics:People"] = "false", ["Aronia:Statistics:Search"] = "false" });
        var home = await PageAsync(host, "home");
        await CountAsync(host, [View(home), Missing("/a"), Searched("leave"), Fetch(home), FetchMissing("/a")]);
        Assert.Equal((0, 1), await ViewsAsync(host, "main"));
        var collecting = (await ReadAsync(host, "site"))["collecting"]!;
        Assert.Equal((true, false, false, true), ((bool)collecting["on"]!, (bool)collecting["people"]!["on"]!, (bool)collecting["search"]!["on"]!, (bool)collecting["bots"]!["on"]!));
        Assert.Null(collecting["people"]!["since"]);
        Assert.Empty((await ReadAsync(host, "searches"))["items"]!.AsArray());
        Assert.Empty((await ReadAsync(host, "missing"))["items"]!.AsArray());
    }

    [Fact]
    public async Task Counts_that_cant_be_written_wait_and_are_added_once()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await Database.ExecuteAsync(host, "ALTER TABLE aronia.statistics_missing RENAME TO away");
        // The first tables are written before the one that fails: nothing of them may stay.
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => CountAsync(host, [View(home), Missing("/a"), Fetch(home)]));
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => CountAsync(host, [View(home), Missing("/a")]));
        await Database.ExecuteAsync(host, "ALTER TABLE aronia.away RENAME TO statistics_missing");
        await FlushAsync(host);
        await FlushAsync(host);
        Assert.Equal((2, 1), await ViewsAsync(host, "main"));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT sum(requests) FROM aronia.statistics_missing"));
    }

    [Fact]
    public async Task What_waits_is_written_on_time_and_when_the_host_stops()
    {
        var host = await StartAsync();
        try
        {
            var buffer = host.Services.GetRequiredService<IStatisticsCollector>();
            buffer.Add(new StatisticsEvent { Type = StatisticsEventType.Missing, Site = "main", Path = "/on-time" });
            for (var i = 0; i < 100 && await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_missing") == 0; i++)
            {
                host.Clock.Advance(TimeSpan.FromSeconds(10));
                await Task.Delay(20, Ct);
            }
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_missing"));
            buffer.Add(new StatisticsEvent { Type = StatisticsEventType.Missing, Site = "main", Path = "/at-the-end" });
            host = await host.RestartAsync();
            Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_missing"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Hosts_writing_the_same_counts_at_once_lose_none()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Two hosts on one database are Postgres'; SQLite has one process and one writer.");
        await using var host = await StartAsync();
        var pages = new List<string> { await PageAsync(host, "home") };
        foreach (var slug in Enumerable.Range(0, 8))
        {
            pages.Add(await PageAsync(host, $"page-{slug}", pages[0]));
        }
        await using var other = await host.StartReplicaAsync();
        JsonObject[] Events(int seed) =>
        [
            .. new Random(seed).GetItems(pages.ToArray(), 40).Select(p => View(p, $"host-{seed % 5}.example")), .. pages.Select(p => Fetch(p)), .. pages.Select((_, i) => Missing($"/gone-{i}")),
            .. pages.Select((p, i) => Searched($"term {i}", click: p)),
        ];
        await Task.WhenAll(Enumerable.Range(0, 20).SelectMany(i => new[] { host, other }.Select(h => Task.Run(() => CountAsync(h, Events(i)), Ct))));
        await FlushAsync(host);
        await FlushAsync(other);
        Assert.Equal((40 * 40, 40 * 9), await ViewsAsync(host, "main"));
        Assert.Equal(40 * 9, await Database.ScalarAsync(host, "SELECT sum(requests)::bigint FROM aronia.statistics_missing"));
        Assert.Equal(40 * 9, await Database.ScalarAsync(host, "SELECT sum(clicks)::bigint FROM aronia.statistics_search_clicks"));
        Assert.Equal(40 * 40, await Database.ScalarAsync(host, "SELECT sum(entrances)::bigint FROM aronia.statistics_referrers"));
    }

    [Fact]
    public async Task What_strangers_type_is_in_no_log()
    {
        var logs = new RecordingLogs();
        await using var host = await StartAsync(configure: cms => cms.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs));
        using var site = host.CreateAuthoringClient(await TokenAsync(host));
        await Database.ExecuteAsync(host, "ALTER TABLE aronia.statistics_searches RENAME TO away");
        (await site.PostJson(Url, Body([Searched("hemmelig-ord"), Missing("/hemmelig-ord")]))).Expect(HttpStatusCode.NoContent);
        for (var i = 0; i < 100 && !logs.Lines.Any(l => l.Contains("statistics couldn't be written", StringComparison.Ordinal)); i++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(20, Ct);
        }
        Assert.Contains(logs.Lines, l => l.Contains("statistics couldn't be written", StringComparison.Ordinal));
        await site.PostJson(Url, Body([Searched("hemmelig-ord"), Event("hemmelig-ord")]));
        Assert.DoesNotContain(logs.Lines, l => l.Contains("hemmelig", StringComparison.Ordinal));
    }

    private sealed class RecordingLogs : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + exception);
    }
}
