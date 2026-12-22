using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Statistics;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using static Aronia.IntegrationTests.Statistics.Stats;

namespace Aronia.IntegrationTests.Statistics;

/// <summary>Where nothing is counted, how long counts are kept, and a host that sends them on (docs/plans/statistics.md, items 4, 7 and 8).</summary>
public sealed class StatisticsHousekeepingTests
{
    private static readonly string[] Tables = ["views", "referrers", "searches", "search_clicks", "missing", "bots", "bot_pages", "bot_latest", "dismissals"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The tables with rows, and how many.</summary>
    private static async Task<string> RowsAsync(AroniaTestHost host)
    {
        var rows = new List<string>();
        foreach (var table in Tables)
        {
            if (await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.statistics_{table}") is > 0 and var count)
            {
                rows.Add($"{table}:{count}");
            }
        }
        return string.Join(" ", rows);
    }

    private static async Task PruneAsync(AroniaTestHost host)
    {
        (await host.Authoring.PostJson("jobs/statistics.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
    }

    [Fact]
    public async Task Counts_are_removed_when_their_time_is_out_or_what_they_are_of_is_gone()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [View(home, "a.example"), .. Searched("leave", click: home).Times(3), .. Missing("/a").Times(3), Fetch(home)]);
        (await host.Authoring.PostJson("statistics/findings/dismiss", new JsonObject { ["site"] = "main", ["finding"] = "missingPage::/a" })).Expect(HttpStatusCode.OK);
        const string All = "views:1 referrers:1 searches:1 search_clicks:1 missing:1 bots:1 bot_pages:1 bot_latest:1 dismissals:1";
        Assert.Equal(All, await RowsAsync(host));
        await PruneAsync(host);
        Assert.Equal(All, await RowsAsync(host));

        // An entry that isn't there any more, and a site nobody knows.
        var gone = Guid.NewGuid();
        await Database.ExecuteAsync(host, "INSERT INTO aronia.statistics_views (site_id, day, locale, entry_id, views, entrances) SELECT site_id, day, locale, $1, 1, 1 FROM aronia.statistics_views", gone);
        await Database.ExecuteAsync(host, "INSERT INTO aronia.statistics_missing (site_id, day, locale, path, bot, requests) SELECT 'closed', day, locale, path, bot, 1 FROM aronia.statistics_missing");
        await Database.ExecuteAsync(host, "INSERT INTO aronia.statistics_dismissals (site_id, finding, count, dismissed_at, dismissed_by) SELECT 'closed', finding, count, dismissed_at, dismissed_by FROM aronia.statistics_dismissals");
        await PruneAsync(host);
        Assert.Equal(All, await RowsAsync(host));

        host.Clock.Advance(TimeSpan.FromDays(90) + TimeSpan.FromSeconds(1));
        await PruneAsync(host);
        Assert.Equal(All.Replace(" dismissals:1", "", StringComparison.Ordinal), await RowsAsync(host));
        host.Clock.Advance(TimeSpan.FromDays(1));
        await PruneAsync(host);
        Assert.Equal("views:1 referrers:1 bots:1 bot_latest:1", await RowsAsync(host));
        host.Clock.Advance(TimeSpan.FromDays(25 * 31));
        await PruneAsync(host);
        Assert.Equal("", await RowsAsync(host));
    }

    [Fact]
    public async Task Development_counts_nothing_unless_it_is_told_to()
    {
        await using var host = await StartAsync(new() { ["Aronia:Statistics:Enabled"] = null });
        var home = await PageAsync(host, "home");
        using var site = host.CreateAuthoringClient(await TokenAsync(host));
        (await site.PostJson("statistics/collect", Body([View(home), Missing("/a"), Fetch(home)]))).Expect(HttpStatusCode.NoContent);
        await FlushAsync(host);
        Assert.Equal("", await RowsAsync(host));
        var collecting = (await ReadAsync(host, "site"))["collecting"]!;
        Assert.Equal((false, "disabled", true), ((bool)collecting["on"]!, (string?)collecting["off"], (bool)collecting["people"]!["on"]!));
    }

    [Fact]
    public async Task A_restored_copy_counts_nothing_and_shows_what_came_with_it()
    {
        var host = await StartAsync();
        try
        {
            var home = await PageAsync(host, "home");
            await CountAsync(host, View(home).Times(2));
            await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.NewGuid());
            host = await host.RestartAsync();
            await CountAsync(host, View(home).Times(5));
            await FlushAsync(host);
            var site = await ReadAsync(host, "site");
            Assert.Equal((false, "restored", 2), ((bool)site["collecting"]!["on"]!, (string?)site["collecting"]!["off"], (int)site["views"]!));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_members_only_page_counts_as_any_other()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        (await host.Authoring.PostConfirmed($"entries/{home}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{home}/publish")).Expect(HttpStatusCode.OK);
        await CountAsync(host, [View(home), Searched("a"), Click("a", home)]);
        Assert.Equal("views:1 referrers:1 searches:1 search_clicks:1", await RowsAsync(host));
    }

    [Fact]
    public async Task A_host_without_the_module_has_none_of_it()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        try
        {
            // The database is a copy of one that every test host shares, made by whichever came first.
            foreach (var table in Tables)
            {
                await Database.ExecuteAsync(host, $"DROP TABLE IF EXISTS aronia.statistics_{table}");
            }
            host = await host.RestartAsync();
            await NothingAsync(host);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    private static async Task NothingAsync(AroniaTestHost host)
    {
        Assert.Equal(0, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM information_schema.tables WHERE table_name LIKE 'statistics%'", "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name LIKE 'statistics%'")));
        (await host.Authoring.GetJson("statistics/site?site=main")).Problem(HttpStatusCode.NotFound, "not_found", "endpoint");
        (await host.Authoring.PostJson("statistics/collect", Body([Missing("/a")]))).Problem(HttpStatusCode.NotFound, "not_found", "endpoint");
        Assert.Null(host.Services.GetService<IStatisticsCollector>());
        Assert.DoesNotContain("statistics.", (await host.Authoring.GetJson("operations")).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_that_serves_the_site_alone_sends_its_counts_to_the_cms()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await StartAsync(listen: true, configure: RenderASite);
        var home = await PageAsync(host, "home");
        await using var site = await SiteOnlyAsync(host, host.Address!, await TokenAsync(host));
        var collector = Assert.IsType<StatisticsForwarder>(site.Services.GetRequiredService<IStatisticsCollector>());
        foreach (var e in (JsonObject[])[View(home, "chatgpt.com"), Fetch(home), Fetch(home, "Mozilla/5.0 (X11; Linux) Firefox/140.0"), .. Missing("/a").Times(230)])
        {
            collector.Add(StatisticsEventJson.Read(e, browser: false, out _)!);
        }
        // One nobody could read isn't sent, or the CMS would refuse all it came with.
        collector.Add(new StatisticsEvent { Type = StatisticsEventType.View });
        await collector.FlushAsync(Ct);
        await FlushAsync(host);
        Assert.Equal("views:1 referrers:1 missing:1 bots:1 bot_pages:1 bot_latest:1", await RowsAsync(host));
        Assert.Equal(230, await Database.ScalarAsync(host, "SELECT requests FROM aronia.statistics_missing"));
    }

    [Fact]
    public async Task What_the_cms_doesnt_take_is_dropped_and_a_refused_token_waits_five_minutes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await StartAsync(configure: RenderASite);
        await using var site = await SiteOnlyAsync(host, new Uri(receiver.Url("")), "ars_made_up");
        var collector = (StatisticsForwarder)site.Services.GetRequiredService<IStatisticsCollector>();
        async Task SendAsync(string path, int times = 1)
        {
            for (var i = 0; i < times; i++)
            {
                collector.Add(new StatisticsEvent { Type = StatisticsEventType.Missing, Site = "main", Path = path });
            }
            await collector.FlushAsync(Ct);
        }

        receiver.Status = 500;
        await SendAsync("/lost");
        receiver.Status = 204;
        await SendAsync("/sent");
        Assert.Equal(2, receiver.Requests.Count);
        var sent = receiver.Requests.Last();
        Assert.Equal(("/api/authoring/v1/statistics/collect", "Bearer ars_made_up"), (sent.Path, sent.Headers["authorization"]));
        Assert.Contains("/sent", sent.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("/lost", sent.Body, StringComparison.Ordinal);

        receiver.Status = 401;
        await SendAsync("/refused");
        receiver.Status = 204;
        await SendAsync("/waiting");
        Assert.Equal(3, receiver.Requests.Count);
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        await SendAsync("/again");
        Assert.Contains("/again", receiver.Requests.Last().Body, StringComparison.Ordinal);

        // A thousand wait at most while the CMS is slow, beside the hundred on their way.
        var answer = new TaskCompletionSource();
        receiver.Respond = async context =>
        {
            await answer.Task;
            context.Response.StatusCode = 204;
        };
        var sending = Task.Run(() => SendAsync("/many", 1500), Ct);
        for (var i = 0; i < 100 && !receiver.Requests.Last().Body.Contains("/many", StringComparison.Ordinal); i++)
        {
            await Task.Delay(10, Ct);
        }
        await Task.Delay(100, Ct);
        answer.SetResult();
        await sending;
        await collector.FlushAsync(Ct);
        Assert.InRange(receiver.Requests.Sum(r => JsonNode.Parse(r.Body)!["events"]!.AsArray().Count(e => (string?)e!["path"] == "/many")), 1000, 1100);
        await receiver.DisposeAsync();
        await SendAsync("/nobody-there");
    }

    [Fact]
    public async Task A_host_that_serves_the_site_alone_and_has_nowhere_to_send_counts_nothing()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await StartAsync(configure: RenderASite);
        await using var site = await host.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "site" });
        Assert.Null(site.Services.GetService<IStatisticsCollector>());
    }

    /// <summary>What lets a host serve the site alone; what it renders doesn't matter here.</summary>
    private static void RenderASite(AroniaBuilder cms) => cms.Services.AddSingleton(new RenderedSite("main"));

    private static Task<AroniaTestHost> SiteOnlyAsync(AroniaTestHost host, Uri cms, string token) => host.StartReplicaAsync(new Dictionary<string, string?>
    {
        ["Aronia:Roles"] = "site", ["Aronia:Statistics:Forward:Url"] = cms.GetLeftPart(UriPartial.Authority), ["Aronia:Statistics:Forward:Token"] = token,
    });

    [Fact]
    public void Settings_that_cant_work_are_named()
    {
        static List<string> Problems(Action<StatisticsOptions> set, bool siteOnly = false)
        {
            var options = new StatisticsOptions();
            set(options);
            return [.. StatisticsOptionsValidator.Problems(options, siteOnly)];
        }
        Assert.Empty(Problems(_ => { }));
        Assert.Contains(":FlushInterval", Assert.Single(Problems(o => o.FlushInterval = TimeSpan.FromMinutes(6))), StringComparison.Ordinal);
        Assert.Contains(":MinTermSearches", Assert.Single(Problems(o => o.MinTermSearches = 0)), StringComparison.Ordinal);
        Assert.Contains(":SearchDays", Assert.Single(Problems(o => o.SearchDays = 6)), StringComparison.Ordinal);
        Assert.Contains(":MonthsKept", Assert.Single(Problems(o => o.MonthsKept = 61)), StringComparison.Ordinal);
        Assert.Contains("Token of 4", Assert.Single(Problems(o => o.KnownBots["bot"] = new KnownBotOptions { Kind = "search" })), StringComparison.Ordinal);
        Assert.Contains(":Kind", Assert.Single(Problems(o => o.KnownBots["examplebot"] = new KnownBotOptions { Kind = "robots" })), StringComparison.Ordinal);
        Assert.Contains(":Forward", Assert.Single(Problems(o => o.Forward.Url = "https://cms.example.com")), StringComparison.Ordinal);
        Assert.Empty(Problems(o => (o.Forward.Url, o.Forward.Token) = ("https://cms.example.com", "ars_x"), siteOnly: true));
        Assert.Contains(":Forward:Url", Assert.Single(Problems(o => o.Forward.Url = "cms.example.com/x", siteOnly: true)), StringComparison.Ordinal);
        // A secret with something wrong in it is never repeated.
        Assert.DoesNotContain("hemmelig", Assert.Single(Problems(o => o.Forward.Token = "hemm elig", siteOnly: true)), StringComparison.Ordinal);
    }
}
