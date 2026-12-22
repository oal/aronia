namespace Aronia.Statistics;

/// <summary>Where entrances come from.</summary>
public static class ReferrerGroups
{
    /// <summary>An AI assistant.</summary>
    public const string Ai = "ai";

    /// <summary>A search engine.</summary>
    public const string Search = "search";

    public const string Social = "social";

    /// <summary>No referrer: typed, opened from an app, or not said.</summary>
    public const string Direct = "direct";

    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [Search, Ai, Social, Direct, Other];
}

/// <summary>
/// What a referrer's host is, looked up when counts are read, so a corrected list corrects old numbers too. The assistants'
/// rows, and the <c>utm_source</c> values they go by, are observed rather than documented: no operator documents its referrer,
/// and an assistant's app often sends neither. So AI's share of entrances is "at least".
/// </summary>
public static class KnownReferrers
{
    private static readonly (string Host, string Name)[] Assistants =
    [
        ("chatgpt.com", "ChatGPT"), ("chat.openai.com", "ChatGPT"), ("perplexity.ai", "Perplexity"), ("claude.ai", "Claude"), ("gemini.google.com", "Gemini"),
        ("copilot.microsoft.com", "Copilot"), ("chat.mistral.ai", "Mistral"), ("chat.deepseek.com", "DeepSeek"), ("grok.com", "Grok"), ("meta.ai", "Meta AI"),
    ];

    private static readonly string[] Engines =
    [
        "bing.com", "duckduckgo.com", "ecosia.org", "search.yahoo.com", "search.brave.com", "qwant.com", "startpage.com", "kagi.com", "baidu.com", "yandex.com",
        "yandex.ru", "search.naver.com", "seznam.cz",
    ];

    private static readonly string[] Networks =
    [
        "facebook.com", "instagram.com", "threads.net", "threads.com", "linkedin.com", "lnkd.in", "x.com", "twitter.com", "t.co", "reddit.com", "youtube.com",
        "tiktok.com", "pinterest.com", "bsky.app", "mastodon.social", "snapchat.com",
    ];

    // utm_source values, each with the assistant's first host above.
    private static readonly Dictionary<string, string> Sources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chatgpt.com"] = "chatgpt.com", ["chatgpt"] = "chatgpt.com", ["openai"] = "chatgpt.com", ["openai.com"] = "chatgpt.com", ["chat.openai.com"] = "chatgpt.com",
        ["perplexity"] = "perplexity.ai", ["perplexity.ai"] = "perplexity.ai", ["claude"] = "claude.ai", ["claude.ai"] = "claude.ai",
        ["gemini"] = "gemini.google.com", ["gemini.google.com"] = "gemini.google.com", ["copilot"] = "copilot.microsoft.com", ["copilot.microsoft.com"] = "copilot.microsoft.com",
        ["mistral"] = "chat.mistral.ai", ["chat.mistral.ai"] = "chat.mistral.ai", ["deepseek"] = "chat.deepseek.com", ["chat.deepseek.com"] = "chat.deepseek.com",
        ["grok"] = "grok.com", ["grok.com"] = "grok.com", ["meta.ai"] = "meta.ai",
    };

    /// <summary>The group a host is in; an empty one is <see cref="ReferrerGroups.Direct"/>.</summary>
    public static string GroupOf(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Length == 0 ? ReferrerGroups.Direct
            : NameOf(host) is not null ? ReferrerGroups.Ai
            : IsGoogle(host) || Engines.Any(h => Is(host, h)) ? ReferrerGroups.Search
            : Networks.Any(h => Is(host, h)) ? ReferrerGroups.Social
            : ReferrerGroups.Other;
    }

    /// <summary>The AI assistant whose host it is, by name; null for any other.</summary>
    public static string? NameOf(string host) => Assistants.FirstOrDefault(a => Is(host, a.Host)).Name;

    /// <summary>The first host of the AI assistant a <c>utm_source</c> names; null for any other source, which isn't counted.</summary>
    public static string? HostOfSource(string? source) => source is not null && Sources.TryGetValue(source.Trim(), out var host) ? host : null;

    private static bool Is(string host, string row) =>
        host.EndsWith(row, StringComparison.OrdinalIgnoreCase) && (host.Length == row.Length || host[host.Length - row.Length - 1] == '.');

    /// <summary>
    /// Google's search in any country: the label <c>google</c> followed by a country's suffix (<c>no</c>, <c>co.uk</c>,
    /// <c>com.br</c>) or <c>com</c>, with or without a name before it, except those that are another service.
    /// </summary>
    private static bool IsGoogle(string host)
    {
        var labels = host.ToLowerInvariant().Split('.');
        var at = Array.LastIndexOf(labels, "google");
        if (at < 0 || (at > 0 && labels[0] is "gemini" or "mail"))
        {
            return false;
        }
        return labels[(at + 1)..] switch
        {
            [var one] => one is "com" or "cat" || Country(one),
            [var two, var one] => two is "co" or "com" && Country(one),
            _ => false,
        };
    }

    // The two-letter top-level domains are the countries', and an assigned one or not makes no difference: nobody else can have it.
    private static bool Country(string label) => label.Length == 2 && label.All(char.IsAsciiLetterLower);
}
