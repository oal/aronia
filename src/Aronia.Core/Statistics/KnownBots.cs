using System.Text.RegularExpressions;

namespace Aronia.Statistics;

/// <summary>
/// A bot by the name its operator gives it. <see cref="Token"/> is what its user agent carries (the name, for every bot in
/// the list) and <see cref="Kind"/> what its operator says it fetches for (<see cref="BotKinds"/>).
/// </summary>
public sealed record KnownBot(string Name, string Token, string Kind);

/// <summary>What bots fetch pages for.</summary>
public static class BotKinds
{
    /// <summary>For a person, as they ask.</summary>
    public const string Person = "person";

    /// <summary>For an AI assistant's search.</summary>
    public const string AiSearch = "aiSearch";

    /// <summary>To train models.</summary>
    public const string Training = "training";

    /// <summary>For a search engine.</summary>
    public const string Search = "search";

    /// <summary>For anything else, and every bot that isn't known.</summary>
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [Person, AiSearch, Training, Search, Other];

    /// <summary>The kinds that are AI's.</summary>
    public static IReadOnlyList<string> Ai { get; } = [Person, AiSearch, Training];
}

/// <summary>
/// The bots counted by name, as their operators' own pages name them (the comment beside each row says which page it was
/// checked at). A user agent is only what a client says it is: nothing about access is decided by it, and every
/// surface says "identifies as". The kind isn't stored with a count, so moving a bot to another corrects old numbers too.
/// </summary>
public static partial class KnownBots
{
    /// <summary>The name of every bot that isn't in the list: its own is never stored.</summary>
    public const string Other = "other";

    public static IReadOnlyList<KnownBot> All { get; } =
    [
        .. Of(BotKinds.Person,
            // Checked 2026-12-21 at https://developers.openai.com/api/docs/bots
            "ChatGPT-User",
            // Checked 2026-12-21 at https://support.claude.com/en/articles/8896518 and https://support.claude.com/en/articles/18234133
            "Claude-User", "Claude-Agent",
            // Checked 2026-12-21 at https://docs.perplexity.ai/guides/bots
            "Perplexity-User",
            // Checked 2026-12-21 at https://docs.mistral.ai/robots
            "MistralAI-User",
            // Checked 2026-12-21 at https://developers.google.com/crawling/docs/crawlers-fetchers/google-user-triggered-fetchers
            "Google-Agent", "Google-GeminiNotebook", "Google-NotebookLM",
            // Checked 2026-12-21 at https://developer.amazon.com/amazonbot
            "Amzn-User",
            // Checked 2026-12-21 at https://developers.facebook.com/docs/sharing/webmasters/web-crawlers
            "meta-externalfetcher",
            // Checked 2026-12-21 at https://duckduckgo.com/duckduckgo-help-pages/results/duckassistbot
            "DuckAssistBot"),
        .. Of(BotKinds.AiSearch,
            // Checked 2026-12-21 at the OpenAI, Anthropic, Perplexity, Mistral, Amazon and Meta pages above.
            "OAI-SearchBot", "Claude-SearchBot", "PerplexityBot", "MistralAI-Index", "Amzn-SearchBot", "meta-webindexer"),
        .. Of(BotKinds.Training,
            // Checked 2026-12-21 at the OpenAI, Anthropic, Mistral, Amazon and Meta pages above.
            "GPTBot", "ClaudeBot", "MistralAI-Training", "Amazonbot", "meta-externalagent",
            // Checked 2026-12-21 at https://commoncrawl.org/ccbot
            "CCBot"),
        .. Of(BotKinds.Search,
            // Checked 2026-12-21 at https://developers.google.com/crawling/docs/crawlers-fetchers/google-common-crawlers
            "Googlebot", "Googlebot-Image", "Googlebot-Video",
            // Checked 2026-12-21 at https://blogs.bing.com/webmaster/april-2022/Announcing-user-agent-change-for-Bing-crawler-bingbot
            "bingbot",
            // Checked 2026-12-21 at https://support.apple.com/en-us/119829
            "Applebot",
            // Checked 2026-12-21 at https://duckduckgo.com/duckduckgo-help-pages/results/duckduckbot
            "DuckDuckBot",
            // Checked 2026-12-21 at https://yandex.com/support/webmaster/en/robot-workings/check-yandex-robots
            "YandexBot"),
        .. Of(BotKinds.Other,
            // Checked 2026-12-21 at the operators' pages above.
            "OAI-AdsBot", "GoogleOther", "Google-CloudVertexBot", "Google-InspectionTool", "facebookexternalhit", "meta-externalads"),
    ];

    private static IEnumerable<KnownBot> Of(string kind, params string[] names) => names.Select(n => new KnownBot(n, n, kind));

    /// <summary>
    /// Whether a client calls itself something automated: what the site sends to be counted as a fetch, and what is left out
    /// of people's counts. Written a second time in TypeScript (<c>looksAutomated</c> in <c>@aronia-cms/client/collector</c>):
    /// a change to one is a change to both and to tests/fixtures/statistics/bots.json.
    /// </summary>
    public static bool LooksAutomated(string? userAgent) => !string.IsNullOrEmpty(userAgent) && Automated().IsMatch(userAgent);

    /// <summary>
    /// The bot a user agent names: the first row, longest token first, whose token it has, not after a slash (an address) nor before a letter,
    /// a digit or a hyphen; <see cref="Other"/> for one that says it is a bot and isn't in the list; null for what is no bot.
    /// </summary>
    /// <param name="userAgent">What the client calls itself.</param>
    /// <param name="bots">The rows to look in, <see cref="Longest"/> token first; the list's own when null.</param>
    public static string? Match(string? userAgent, IReadOnlyList<KnownBot>? bots = null)
    {
        if (string.IsNullOrEmpty(userAgent))
        {
            return null;
        }
        foreach (var bot in bots ?? ByLength)
        {
            for (var at = userAgent.IndexOf(bot.Token, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = userAgent.IndexOf(bot.Token, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                var end = at + bot.Token.Length;
                // After a slash it is the end of an operator's address, which several of its bots carry.
                if ((at == 0 || userAgent[at - 1] != '/') && (end == userAgent.Length || !(char.IsLetterOrDigit(userAgent[end]) || userAgent[end] == '-')))
                {
                    return bot.Name;
                }
            }
        }
        return Unlisted().IsMatch(userAgent) ? Other : null;
    }

    /// <summary>The rows in the order <see cref="Match"/> tries them: the longest token first, so <c>Googlebot-Image</c> isn't <c>Googlebot</c>.</summary>
    public static IReadOnlyList<KnownBot> Longest(IEnumerable<KnownBot> bots) =>
        [.. bots.OrderByDescending(b => b.Token.Length).ThenBy(b => b.Token, StringComparer.OrdinalIgnoreCase)];

    private static readonly IReadOnlyList<KnownBot> ByLength = Longest(All);

    // Cubot is a brand of phones.
    [GeneratedRegex(@"(?<!cu)bot|crawl|spider|slurp|fetch|agent|-user|external|index|preview|archiver|compatible;|\+https?:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Automated();

    [GeneratedRegex(@"(?<!\bcu)bot\b|crawler\b|spider\b|\+https?:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Unlisted();
}
