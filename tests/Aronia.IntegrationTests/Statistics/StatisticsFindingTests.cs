using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Statistics;
using Aronia.Testing;
using static Aronia.IntegrationTests.Statistics.Stats;

namespace Aronia.IntegrationTests.Statistics;

/// <summary>What the counts say is worth doing (docs/spec/10-platform.md#statistics).</summary>
public sealed class StatisticsFindingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> DismissAsync(AroniaTestHost host, string finding, bool undo = false, bool dryRun = false) =>
        host.Authoring.PostJson("statistics/findings/dismiss" + (dryRun ? "?dryRun=true" : ""), new JsonObject { ["site"] = "main", ["finding"] = finding, ["undo"] = undo });

    private static async Task PublishAgainAsync(AroniaTestHost host, string entry, string heading)
    {
        (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { ["heading"] = heading } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Searches_are_findings_from_their_minimum()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [.. Searched("leave", 0).Times(2), .. Searched("holiday").Times(9)]);
        Assert.Empty(await FindingsAsync(host));
        await CountAsync(host, [Searched("leave", 0), Searched("holiday", click: home)]);
        Assert.Equal(["searchFewClicks:en:holiday", "searchWithoutResults:en:leave"], await FindingsAsync(host));
        var leave = await FindingAsync(host, "searchWithoutResults:en:leave");
        Assert.Equal(("searchWithoutResults", 3, "searches", "en", "leave", 0), ((string?)leave["kind"], (int)leave["count"]!, (string?)leave["unit"], (string?)leave["locale"], (string?)leave["term"], (int)leave["results"]!));
        Assert.False(leave.ContainsKey("entry") || leave.ContainsKey("path") || leave.ContainsKey("clicks"));
        var holiday = await FindingAsync(host, "searchFewClicks:en:holiday");
        Assert.Equal((10, 5, 1), ((int)holiday["count"]!, (int)holiday["results"]!, (int)holiday["clicks"]!));
        // Two clicks in eleven are more than a tenth, and a search that finds something now is answered.
        await CountAsync(host, [Searched("holiday", click: home), Searched("leave", 1)]);
        Assert.Empty(await FindingsAsync(host));
    }

    [Fact]
    public async Task An_address_people_miss_comes_before_the_same_for_ai_and_a_redirect_takes_it_away()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var team = await PageAsync(host, "team", home);
        var contact = await PageAsync(host, "contact", team);
        var about = await PageAsync(host, "about", home);
        await CountAsync(host, [.. Missing("/company/contact").Times(2), .. FetchMissing("/abuot-us").Times(2), .. FetchMissing("/company/contact").Times(9), .. FetchMissing("/robots").Times(1), .. FetchMissing("/feed", GoogleBot).Times(9)]);
        Assert.Equal(["missingForAi::/company/contact"], await FindingsAsync(host));
        await CountAsync(host, [Missing("/company/contact"), FetchMissing("/abuot-us", SearchBot), .. Missing("/abuot").Times(3), .. Missing("/nothing-like-it").Times(3)]);
        Assert.Equal(["missingPage::/abuot", "missingPage::/company/contact", "missingPage::/nothing-like-it", "missingForAi::/abuot-us"], await FindingsAsync(host));

        var missed = await FindingAsync(host, "missingPage::/company/contact");
        Assert.Equal((3, "requests", "/company/contact", contact, "/team/contact"),
            ((int)missed["count"]!, (string?)missed["unit"], (string?)missed["path"], (string?)missed["suggestion"]!["id"], (string?)missed["suggestion"]!["url"]));
        Assert.Null(missed["locale"]);
        // One letter in the wrong place is two edits of five: too far for a guess, as is a page nobody meant.
        Assert.False((await FindingAsync(host, "missingPage::/abuot")).ContainsKey("suggestion"));
        Assert.False((await FindingAsync(host, "missingPage::/nothing-like-it")).ContainsKey("suggestion"));
        await CountAsync(host, Missing("/abot-u").Times(3));
        await CountAsync(host, Missing("/abouts").Times(3));
        Assert.Equal(about, (string?)(await FindingAsync(host, "missingPage::/abouts"))["suggestion"]!["id"]);

        await RedirectAsync(host, "/company/contact", contact);
        Assert.DoesNotContain(await FindingsAsync(host), f => f.EndsWith("/company/contact", StringComparison.Ordinal));
        (await DismissAsync(host, "missingPage::/company/contact")).Problem(HttpStatusCode.NotFound, "not_found", "finding");
    }

    [Fact]
    public async Task A_page_ai_search_hasnt_fetched_since_it_changed_is_a_finding_after_a_week()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var never = await PageAsync(host, "never", home);
        await CountAsync(host, [Fetch(home, SearchBot)]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        await PublishAgainAsync(host, home, "Changed");
        host.Clock.Advance(TimeSpan.FromDays(6));
        await CountAsync(host, [.. Fetch(home).Times(3), .. Fetch(never).Times(9), .. Fetch(home, GoogleBot).Times(9)]);
        host.Clock.Advance(TimeSpan.FromDays(1.1));
        Assert.Empty(await FindingsAsync(host));
        await CountAsync(host, [Fetch(home, ClaudeUser)]);
        var id = $"changedSinceAiSearch:en:{home}";
        Assert.Equal([id], await FindingsAsync(host));
        var finding = await FindingAsync(host, id);
        Assert.Equal((5, "fetches", "en", "Changed", "OAI-SearchBot"),
            ((int)finding["count"]!, (string?)finding["unit"], (string?)finding["locale"], (string?)finding["entry"]!["title"], (string?)finding["lastAiSearchFetch"]!["bot"]));
        Assert.Equal(TimeSpan.FromHours(1), DateTimeOffset.Parse((string)finding["published"]!, null) - DateTimeOffset.Parse((string)finding["lastAiSearchFetch"]!["at"]!, null));
        await CountAsync(host, [Fetch(home, SearchBot)]);
        Assert.Empty(await FindingsAsync(host));
    }

    [Fact]
    public async Task A_much_read_page_nobody_updates_is_a_finding_after_a_year()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var about = await PageAsync(host, "about", home);
        host.Clock.Advance(TimeSpan.FromDays(364));
        await CountAsync(host, [.. View(home).Times(50), .. View(about).Times(49)]);
        Assert.Empty(await FindingsAsync(host));
        host.Clock.Advance(TimeSpan.FromDays(1.5));
        Assert.Equal([$"notUpdated:en:{home}"], await FindingsAsync(host));
        await CountAsync(host, [.. View(about).Times(2)]);
        Assert.Equal([$"notUpdated:en:{about}", $"notUpdated:en:{home}"], await FindingsAsync(host));
        var finding = await FindingAsync(host, $"notUpdated:en:{home}");
        Assert.Equal((50, "views", "/"), ((int)finding["count"]!, (string?)finding["unit"], (string?)finding["entry"]!["url"]));
        await PublishAgainAsync(host, about, "New");
        (await host.Authoring.PostConfirmed($"entries/{about}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Equal([$"notUpdated:en:{home}"], await FindingsAsync(host));
    }

    [Fact]
    public async Task The_list_is_twenty_with_eight_of_a_kind_at_most_worth_most_first()
    {
        await using var host = await StartAsync();
        await PageAsync(host, "home");
        await CountAsync(host, Enumerable.Range(0, 10).SelectMany(i => (JsonObject[])
            [.. Searched($"none {i}", 0).Times(3 + i), .. Searched($"few {i}").Times(10 + i), .. Missing($"/gone-{i}").Times(3 + i), .. FetchMissing($"/ai-{i}").Times(3 + i)]));
        var findings = await FindingsAsync(host);
        Assert.Equal(20, findings.Count);
        Assert.Equal(["missingPage::/gone-9", "searchWithoutResults:en:none 9", "missingPage::/gone-8", "searchWithoutResults:en:none 8"], findings[..4]);
        Assert.All(findings.GroupBy(f => f[..f.IndexOf(':', StringComparison.Ordinal)]), g => Assert.InRange(g.Count(), 1, 8));
        Assert.Equal(findings[..4], await FindingsAsync(host, "site=main&limit=4"));
        // One put away makes room for the next of its kind, and the ids are the same another day.
        (await DismissAsync(host, "missingPage::/gone-9")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromDays(1));
        var next = await FindingsAsync(host);
        Assert.Equal("searchWithoutResults:en:none 9", next[0]);
        Assert.Contains("missingPage::/gone-3", next);
    }

    [Fact]
    public async Task A_finding_put_away_comes_back_when_its_count_doubles_or_after_ninety_days()
    {
        await using var host = await StartAsync();
        const string Id = "missingPage::/a:b";
        await CountAsync(host, Missing("/a:b").Times(4));
        // A dry run writes nothing.
        (await DismissAsync(host, Id, dryRun: true)).Expect(HttpStatusCode.OK);
        Assert.Equal([Id], await FindingsAsync(host));

        var put = (await DismissAsync(host, Id)).Expect(HttpStatusCode.OK).Json;
        var result = put["result"] as JsonObject ?? put;
        Assert.Equal((true, 4), ((bool)result["dismissed"]!, (int)result["count"]!));
        Assert.Empty(await FindingsAsync(host));
        host.Clock.Advance(TimeSpan.FromDays(1));
        await CountAsync(host, Missing("/a:b").Times(3));
        Assert.Empty(await FindingsAsync(host));
        var again = (await DismissAsync(host, Id)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((string?)result["until"], (string?)(again["result"] as JsonObject ?? again)["until"]);
        await CountAsync(host, [Missing("/a:b")]);
        Assert.Equal([Id], await FindingsAsync(host));

        // Put away again, at the count it has now, and brought back.
        (await DismissAsync(host, Id)).Expect(HttpStatusCode.OK);
        Assert.Empty(await FindingsAsync(host));
        (await DismissAsync(host, Id, undo: true)).Expect(HttpStatusCode.OK);
        (await DismissAsync(host, Id, undo: true)).Expect(HttpStatusCode.OK);
        Assert.Equal([Id], await FindingsAsync(host));

        (await DismissAsync(host, Id)).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromDays(89));
        await CountAsync(host, Missing("/a:b").Times(3));
        Assert.Empty(await FindingsAsync(host));
        host.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal([Id], await FindingsAsync(host));
    }

    [Theory]
    [InlineData("missingPage::/b")]
    [InlineData("missingPage::*")]
    [InlineData("missingPage")]
    [InlineData("something:en:else")]
    [InlineData("notUpdated:en:not-an-id")]
    [InlineData("changedSinceAiSearch:en:0197f3d2-5a6b-7c8d-9e0f-123456789abc")]
    public async Task Only_a_finding_there_is_can_be_put_away(string id)
    {
        await using var host = await StartAsync();
        await CountAsync(host, [.. Missing("/b").Times(2)]);
        (await DismissAsync(host, id)).Problem(HttpStatusCode.NotFound, "not_found", "finding");
    }

    [Fact]
    public async Task A_limited_grant_sees_and_puts_away_the_findings_of_its_part()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var blog = await PageAsync(host, "blog", home);
        var post = await PageAsync(host, "post", blog);
        host.Clock.Advance(TimeSpan.FromDays(366));
        await CountAsync(host, [.. View(home).Times(60), .. View(post).Times(50), .. Missing("/a").Times(5)]);
        var actor = Limited(host, new GrantLimits { Site = "main", Subtree = Guid.Parse(blog) }, "editor");
        Task<Findings> SeenAsync() => host.Executor.ExecuteAsync(new GetFindings { Site = "main" }, new ExecutionOptions(actor), Ct);
        Task<DismissedFinding> PutAwayAsync(string id) => host.Executor.ExecuteAsync(new DismissFinding { Site = "main", Finding = id }, new ExecutionOptions(actor), Ct);
        var seen = await SeenAsync();
        Assert.True(seen.Limited);
        Assert.Equal($"notUpdated:en:{post}", Assert.Single(seen.Items).Id);
        foreach (var outside in new[] { "missingPage::/a", $"notUpdated:en:{home}" })
        {
            Assert.Equal("missingPermission", (await Assert.ThrowsAsync<ProblemException>(() => PutAwayAsync(outside))).Problem.Reason);
        }
        Assert.True((await PutAwayAsync($"notUpdated:en:{post}")).Dismissed);
        Assert.Empty((await SeenAsync()).Items);
        // For everyone on the site.
        Assert.Equal(["missingPage::/a", $"notUpdated:en:{home}"], await FindingsAsync(host));
    }
}
