using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Statistics;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using static Aronia.IntegrationTests.Statistics.Stats;

namespace Aronia.IntegrationTests.Statistics;

/// <summary>What the module's reviews found (docs/spec/10-platform.md#statistics).</summary>
public sealed class StatisticsFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_local_developers_collecting_token_sends_nothing_outside_development()
    {
        var host = await StartAsync();
        try
        {
            var local = await TokenAsync(host);
            var editor = new Actor(ActorKind.User, "admin@example.com", "Admin", null, ["*"]).WithGrants([new GrantedRole("admin", new GrantLimits())], host.Services.GetRequiredService<AccessOptions>());
            var own = (await host.Executor.ExecuteAsync(new CreateToken { Name = "Website statistics", Kind = TokenKinds.Service, Scopes = [Scopes.StatisticsCollect] },
                new ExecutionOptions(editor), Ct)).Secret;
            host = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null });
            using (var site = host.CreateAuthoringClient(local))
            {
                (await site.PostJson("statistics/collect", Body([Missing("/a")]))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
            }
            using (var site = host.CreateAuthoringClient(own))
            {
                (await site.PostJson("statistics/collect", Body([Missing("/a")]))).Expect(HttpStatusCode.NoContent);
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_cursor_says_nothing_and_cant_be_made_up()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var blog = await PageAsync(host, "blog", home);
        var post = await PageAsync(host, "post", blog);
        await CountAsync(host, [.. View(home).Times(31), .. View(blog).Times(5), .. View(post).Times(3), .. Searched("one").Times(5), .. Searched("two").Times(4), Missing("/one"), Missing("/two")]);
        // Somebody who may see the blog alone is given the place of a page outside it.
        host.Services.GetRequiredService<StatisticsReads>().MostPagesRead = 1;
        var actor = Limited(host, new GrantLimits { Site = "main", Subtree = Guid.Parse(blog) });
        var first = await host.Executor.ExecuteAsync(new GetPageStatistics { Site = "main", Limit = 1 }, new ExecutionOptions(actor), Ct);
        Assert.Empty(first.Items);
        var read = Encoding.UTF8.GetString(Bytes(first.Cursor!));
        Assert.DoesNotContain(home, read, StringComparison.Ordinal);
        Assert.DoesNotContain("31", read, StringComparison.Ordinal);
        Assert.Equal(blog, (await host.Executor.ExecuteAsync(new GetPageStatistics { Site = "main", Limit = 1, Cursor = first.Cursor }, new ExecutionOptions(actor), Ct)).Items[0].Entry.Id.ToString());

        foreach (var list in new[] { "pages", "searches", "missing" })
        {
            var cursor = (string)(await ReadAsync(host, list, "site=main&limit=1"))["cursor"]!;
            Assert.DoesNotContain("one", Encoding.UTF8.GetString(Bytes(cursor)), StringComparison.Ordinal);
            // Another each time, though it is the same place: nothing to compare.
            Assert.NotEqual(cursor, (string)(await ReadAsync(host, list, "site=main&limit=1"))["cursor"]!);
            var bytes = Bytes(cursor);
            foreach (var at in Enumerable.Range(0, bytes.Length))
            {
                byte[] changed = [.. bytes];
                changed[at] ^= 1;
                await RefusedAsync(host, list, changed);
            }
            for (var length = 0; length < bytes.Length; length++)
            {
                await RefusedAsync(host, list, bytes[..length]);
            }
            await RefusedAsync(host, list, [.. bytes, 0]);
        }
        // What anybody could write before: an unkeyed hash over the place, with a key that isn't one.
        var today = DateOnly.FromDateTime(host.Clock.GetUtcNow().UtcDateTime);
        var body = Encoding.UTF8.GetBytes("5\nen:not-an-id");
        byte[] check = [.. Encoding.UTF8.GetBytes($"statistics.pages|main||all|views\n{today.AddDays(-27):yyyy-MM-dd}\n{today:yyyy-MM-dd}\n"), .. body];
        await RefusedAsync(host, "pages", [.. System.Security.Cryptography.SHA256.HashData(check)[..12], .. body]);
    }

    private static byte[] Bytes(string cursor) => System.Buffers.Text.Base64Url.DecodeFromChars(cursor);

    private static async Task RefusedAsync(AroniaTestHost host, string list, byte[] cursor) =>
        (await host.Authoring.GetJson($"statistics/{list}?site=main&limit=1&cursor={System.Buffers.Text.Base64Url.EncodeToString(cursor)}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

    [Fact]
    public async Task A_cursor_goes_on_at_another_replica()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite storage has one process; a restart is A_cursor_outlives_a_restart.");
        await using var host = await StartAsync();
        await CountAsync(host, [.. Searched("one").Times(5), .. Searched("two").Times(4)]);
        await using var other = await host.StartReplicaAsync(new Dictionary<string, string?>());
        var cursor = (string)(await ReadAsync(host, "searches", "site=main&limit=1"))["cursor"]!;
        Assert.Equal("two", (string?)(await ReadAsync(other, "searches", "site=main&limit=1&cursor=" + cursor))["items"]![0]!["term"]);
    }

    [Fact]
    public async Task A_cursor_outlives_a_restart()
    {
        var host = await StartAsync();
        try
        {
            await CountAsync(host, [.. Searched("one").Times(5), .. Searched("two").Times(4)]);
            var cursor = (string)(await ReadAsync(host, "searches", "site=main&limit=1"))["cursor"]!;
            host = await host.RestartAsync();
            Assert.Equal("two", (string?)(await ReadAsync(host, "searches", "site=main&limit=1&cursor=" + cursor))["items"]![0]!["term"]);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_dismissal_goes_with_the_last_count_of_its_text()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        // Three times the first day, and one of each text again two weeks later.
        string[] findings = ["searchWithoutResults:en:kari: norsk", "searchFewClicks:en:leave", "missingPage::/a:b", "missingForAi::/c", $"changedSinceAiSearch:en:{home}"];
        await CountAsync(host, [.. Searched("kari: norsk", 0).Times(3), .. Searched("leave").Times(10), .. Missing("/a:b").Times(3), .. FetchMissing("/c").Times(3)]);
        foreach (var finding in findings[..4])
        {
            (await host.Authoring.PostJson("statistics/findings/dismiss", new JsonObject { ["site"] = "main", ["finding"] = finding })).Expect(HttpStatusCode.OK);
        }
        host.Clock.Advance(TimeSpan.FromDays(14));
        await Database.ExecuteAsync(host, "INSERT INTO aronia.statistics_dismissals (site_id, finding, count, dismissed_at, dismissed_by) SELECT site_id, $1, count, dismissed_at, dismissed_by FROM aronia.statistics_dismissals WHERE finding = 'missingForAi::/c'", findings[4]);
        await CountAsync(host, [Searched("leave"), Missing("/a:b"), Missing("/c")]);
        async Task<List<string>> LeftAsync()
        {
            (await host.Authoring.PostJson("jobs/statistics.prune/run", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
            await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
            var left = new List<string>();
            foreach (var finding in findings)
            {
                if (await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.statistics_dismissals WHERE finding = $1", finding) == 1)
                {
                    left.Add(finding);
                }
            }
            return left;
        }
        Assert.Equal(findings, await LeftAsync());
        // The texts' own time goes by the day they were counted, a dismissal's by the hour it was made. Those of the first day go first.
        await Database.ExecuteAsync(host, "DELETE FROM aronia.statistics_searches WHERE term = 'kari: norsk'");
        await Database.ExecuteAsync(host, "UPDATE aronia.statistics_missing SET site_id = 'docs' WHERE path = '/c'");
        Assert.Equal([findings[1], findings[2], findings[4]], await LeftAsync());
        await Database.ExecuteAsync(host, "DELETE FROM aronia.statistics_searches");
        await Database.ExecuteAsync(host, "DELETE FROM aronia.statistics_missing");
        Assert.Equal([findings[4]], await LeftAsync());
    }

    [Fact]
    public async Task Findings_ask_the_database_about_many_addresses_at_once()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; which addresses are asked about together is decided in the core, for both storages.");
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await RedirectAsync(host, "/old/*", home);
        await CountAsync(host, Enumerable.Range(0, 300).SelectMany(i => (JsonObject[])[.. Missing($"/old/{i}").Times(4), .. FetchMissing($"/old/{i}").Times(4)]));
        await CountAsync(host, [.. Missing("/gone").Times(3), .. FetchMissing("/gone-too").Times(3)]);
        Assert.Equal(["missingPage::/gone", "missingForAi::/gone-too"], await FindingsAsync(host));
        Assert.InRange(await DerivedDraftRouteTests.RoundTripsAsync(host, () => FindingsAsync(host)), 1, 60);
        Assert.InRange(await DerivedDraftRouteTests.RoundTripsAsync(host, () => ReadAsync(host, "missing")), 1, 40);
    }

    [Fact]
    public async Task A_gone_address_is_not_a_missing_page_and_the_two_ways_of_asking_agree()
    {
        await using var host = await StartAsync();
        await PageAsync(host, "home");
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = "/old/*", ["status"] = 410 },
        });
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = "/retired", ["status"] = 410 },
        });
        await CountAsync(host,
        [
            .. Missing("/old/a").Times(4), .. FetchMissing("/old/b").Times(4),
            .. Missing("/retired").Times(4),
            .. Missing("/never").Times(4), .. FetchMissing("/never-ai").Times(4),
        ]);
        Assert.Equal(["missingPage::/never", "missingForAi::/never-ai"], await FindingsAsync(host));
        var (_, _, differences) = await LeadsSomewhere.CompareAsync(host, "main", "/old/a", "/retired", "/never");
        Assert.True(differences.Count == 0, string.Join('\n', differences));
    }

    [Fact]
    public async Task A_wrong_case_missing_address_is_off_the_list_once_it_leads_somewhere()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [.. Missing("/OLD").Times(4), .. Missing("/ABOUT").Times(3), .. Missing("/Never").Times(2)]);
        async Task<IReadOnlyList<string>> MissingPathsAsync() =>
            [.. (await ReadAsync(host, "missing", "site=main"))["items"]!.AsArray().Select(m => $"{m!["path"]}:{m["requests"]}")];
        Assert.Equal(["/OLD:4", "/ABOUT:3", "/Never:2"], await MissingPathsAsync());
        await PageAsync(host, "about", home);
        await RedirectAsync(host, "/old", home);
        Assert.Equal(["/Never:2"], await MissingPathsAsync());
        var (_, _, differences) = await LeadsSomewhere.CompareAsync(host, "main", "/ABOUT", "/OLD", "/Never");
        Assert.True(differences.Count == 0, string.Join('\n', differences));
    }

    [Fact]
    public async Task Many_addresses_get_the_answer_each_gets_alone()
    {
        await using var host = await StartAsync(configure: cms => cms.AddSite<RedirectingSite>().AddSite<CanonicalSite>());
        // Every way a site makes addresses: a tree, stories below a mount, both locales or one, members only, and what moves and redirects leave.
        foreach (var site in new[] { "main", "docs", "redirecting", "canonical", "hosts" })
        {
            string[] locales = site == "main" ? ["en"] : ["en", "nb"];
            JsonObject In(JsonObject body) => body.With("site", site).With("locale", "en");
            async Task<string> Both(JsonObject body, string? nb)
            {
                var id = await Entries.CreateAsync(host, In(body));
                if (nb is not null && site != "main")
                {
                    (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = nb, ["heading"] = nb } })).Expect(HttpStatusCode.Created);
                }
                await Routes.PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray([.. (nb is null ? ["en"] : locales).Select(l => (JsonNode)l)]) });
                return id;
            }
            async Task Redirect(string from, JsonObject to)
            {
                var fields = new JsonObject { ["from"] = from, ["to"] = to };
                await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "redirect", ["site"] = site, ["fields"] = site == "hosts" ? fields.With("fromLocale", "en") : fields });
            }
            static JsonObject To(string entry) => new() { ["kind"] = "internal", ["ref"] = entry };

            var home = await Both(Entries.LandingPage("home"), null);
            var news = await Both(Entries.LandingPage("news", parent: home), null);
            var gone = await Both(Entries.LandingPage("gone", parent: home), null);
            var secret = await Both(Entries.LandingPage("secret", parent: home), null);
            var moved = await Both(Entries.LandingPage("moved", parent: home), null);
            await Both(Entries.LandingPage("below", parent: moved), null);
            (await host.Authoring.PostConfirmed($"entries/{secret}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, secret);
            await Entries.CreateAndPublishAsync(host, In(new JsonObject { ["type"] = "settings", ["fields"] = new JsonObject { ["newsPage"] = news } }));
            await Both(Routes.Story("told"), "fortalt");
            var only = await Both(Routes.Story("only"), null);
            var taken = await Both(Routes.Story("taken"), "tatt");
            (await Routes.SlugAsync(host, moved, "place")).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, moved);
            (await Routes.SlugAsync(host, secret, "still-secret")).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, secret);
            (await Routes.SlugAsync(host, news, "stories")).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, news);
            (await Routes.SlugAsync(host, taken, "taken-too")).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, taken);
            await Redirect("/to-only", To(only));
            await Redirect("/out", new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" });
            await Redirect("/old/*", To(news));
            foreach (var entry in new[] { gone, taken })
            {
                (await host.Authoring.PostConfirmed($"entries/{entry}/unpublish")).Expect(HttpStatusCode.OK);
            }
            string[] more = ["/", "", "//", "/a/../b", "/a//b", "/stories/", "old/x?y=1#z", "/nb", "/en", "/nb/nothing", "/%2e", "/%6eb", "/a%00b", "/a/%2e%2e/b", "/%", "/a\0b", "/" + new string('a', 2048), "/\ud83d\ude80", "/old/\"quoted\"/{x},y\\z"];
            var (somewhere, nowhere, differences) = await LeadsSomewhere.CompareAsync(host, site, more);
            Assert.True(differences.Count == 0, site + ":\n" + string.Join('\n', differences));
            Assert.True(somewhere >= 15 && nowhere >= 15, $"{site}: {somewhere} and {nowhere}");
        }
    }
}
