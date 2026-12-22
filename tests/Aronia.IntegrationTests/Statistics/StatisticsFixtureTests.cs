using System.Text.Json.Nodes;
using Aronia.Statistics;

namespace Aronia.IntegrationTests.Statistics;

/// <summary>
/// What a user agent is counted as (tests/fixtures/statistics/bots.json, whose <c>automated</c> the TypeScript suite runs too) and
/// what is kept of strangers' texts (text.json).
/// </summary>
public sealed class StatisticsFixtureTests
{
    private static JsonNode Load(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "tests", "fixtures", "statistics", name)))!;
            }
        }
        throw new InvalidOperationException("Not in the repository.");
    }

    [Fact]
    public void User_agents_are_what_their_operators_say()
    {
        var bots = new StatisticsBots(new StatisticsOptions());
        var cases = Load("bots.json").AsArray();
        Assert.All(cases, c =>
        {
            var agent = (string)c!["userAgent"]!;
            Assert.Equal((bool)c["automated"]!, KnownBots.LooksAutomated(agent));
            var bot = bots.Match(agent);
            Assert.Equal((string?)c["bot"], bot);
            Assert.Equal((string?)c["kind"], bot is null ? null : bots.KindOf(bot));
            // What the site doesn't send can't be counted: the two rules never disagree about a bot.
            Assert.True(bot is null || KnownBots.LooksAutomated(agent), agent);
        });
        // At least one for every row of the list.
        Assert.Empty(KnownBots.All.Select(b => b.Name).Except(cases.Select(c => (string?)c!["bot"])));
    }

    [Fact]
    public void Every_known_bot_has_a_kind_a_name_of_its_own_and_a_token_the_site_sends() => Assert.Multiple(
        () => Assert.All(KnownBots.All, b => Assert.Contains(b.Kind, BotKinds.All)),
        () => Assert.Equal(KnownBots.All.Count, KnownBots.All.Select(b => b.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()),
        // Two have nothing automated in their name alone, and come with an address or "compatible;".
        () => Assert.All(KnownBots.All.Where(b => b.Name is not ("GoogleOther" or "Google-GeminiNotebook" or "Google-NotebookLM" or "Google-InspectionTool" or "MistralAI-Training")),
            b => Assert.True(KnownBots.LooksAutomated(b.Token), b.Name)));

    [Theory]
    [InlineData("terms")]
    [InlineData("paths")]
    [InlineData("referrers")]
    public void Texts_are_cleaned_or_dropped(string kind) => Assert.All(Load("text.json")[kind]!.AsArray(), c =>
    {
        var input = (string?)c!["input"];
        var output = kind switch { "terms" => StatisticsText.Term(input), "paths" => StatisticsText.Path(input), _ => StatisticsText.Referrer(input) };
        Assert.True(output == (string?)c["output"], $"{c["name"]}: '{output}'");
        if (output is { Length: > 0 })
        {
            // Cleaning is done once and for all, but for an address decoded once.
            Assert.True(kind switch { "terms" => StatisticsText.Term(output), "paths" when output.Contains('%') => output, "paths" => StatisticsText.Path(output), _ => StatisticsText.Referrer(output) } == output, (string?)c["name"]);
        }
    });

    [Fact]
    public void A_counted_path_is_asked_about_as_a_url_has_it() =>
        Assert.All(Load("text.json")["written"]!.AsArray(), c => Assert.Equal((string?)c!["written"], StatisticsText.Written((string)c["counted"]!)));

    [Fact]
    public void Half_a_surrogate_pair_is_dropped()
    {
        Assert.Null(StatisticsText.Term("a\ud800b"));
        Assert.Null(StatisticsText.Term("a\udc00"));
        Assert.Null(StatisticsText.Path("/a\ud800"));
        Assert.Null(StatisticsText.Path("/a\udc00%20"));
        Assert.Equal("", StatisticsText.Referrer("a\ud800.example"));
    }

    [Fact]
    public void Referrers_are_grouped_by_host() => Assert.All(Load("text.json")["groups"]!.AsArray(), c =>
    {
        var host = (string)c!["host"]!;
        Assert.Equal(((string?)c["group"], (string?)c["name"]), (KnownReferrers.GroupOf(host), KnownReferrers.NameOf(host)));
    });

    [Fact]
    public void A_source_counts_only_when_it_names_an_assistant()
    {
        Assert.Equal("chatgpt.com", KnownReferrers.HostOfSource("chatgpt.com"));
        Assert.Equal("chatgpt.com", KnownReferrers.HostOfSource(" OpenAI "));
        Assert.Equal("perplexity.ai", KnownReferrers.HostOfSource("perplexity"));
        Assert.Null(KnownReferrers.HostOfSource("newsletter"));
        Assert.Null(KnownReferrers.HostOfSource("google"));
        Assert.Null(KnownReferrers.HostOfSource(null));
    }

    [Fact]
    public void Configured_bots_are_added_and_replace_the_lists_rows()
    {
        var bots = new StatisticsBots(new StatisticsOptions
        {
            KnownBots = { ["Example"] = new KnownBotOptions { Token = "ExampleBot", Kind = BotKinds.AiSearch }, ["gptbot"] = new KnownBotOptions { Kind = BotKinds.Other } },
        });
        Assert.Equal("Example", bots.Match("Mozilla/5.0 (compatible; ExampleBot/1.0)"));
        Assert.Equal(BotKinds.AiSearch, bots.KindOf("Example"));
        Assert.Equal(BotKinds.Other, bots.KindOf("GPTBot"));
        Assert.Equal(BotKinds.Other, bots.KindOf("A name no longer in the list"));
        Assert.DoesNotContain("GPTBot", bots.Of([BotKinds.Training]), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Settings_out_of_range_are_named()
    {
        Assert.Empty(StatisticsOptionsValidator.Problems(new StatisticsOptions(), siteOnly: false));
        Assert.Empty(StatisticsOptionsValidator.Problems(new StatisticsOptions { Forward = { Url = "https://cms.example.com", Token = "ars_x" } }, siteOnly: true));
        string[] problems = [.. StatisticsOptionsValidator.Problems(new StatisticsOptions
        {
            FlushInterval = TimeSpan.FromMilliseconds(10), MinTermSearches = 0, SearchDays = 6, MonthsKept = 61, Forward = { Url = "cms/path" },
            KnownBots = { ["abc"] = new KnownBotOptions { Kind = "ai" } },
        }, siteOnly: false)];
        foreach (var part in new[] { ":FlushInterval", ":MinTermSearches", ":SearchDays", ":MonthsKept", ":KnownBots:abc needs", ":KnownBots:abc:Kind", ":Forward is for", ":Forward:Url" })
        {
            Assert.Contains(problems, p => p.Contains(part, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("kitten", "sitting", 3)]
    [InlineData("parental-leave", "parental-leaves", 1)]
    [InlineData("abc", "abc", 0)]
    [InlineData("abc", "abcdefgh", 4)] // more than asked for: not counted further
    public void The_edits_between_two_segments(string a, string b, int distance) => Assert.Equal(distance, StatisticsFindings.Distance(a, b, 3));
}
