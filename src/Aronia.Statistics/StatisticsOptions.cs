using Microsoft.Extensions.Options;
using Aronia.AspNetCore;

namespace Aronia.Statistics;

/// <summary>The statistics module's settings (<c>Aronia:Statistics</c>, docs/spec/10-platform.md#statistics).</summary>
public sealed class StatisticsOptions
{
    public const string Section = "Aronia:Statistics";

    /// <summary>Whether counts are taken. Unset: not in development.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Views, entrances, where people come from and the missing pages they open.</summary>
    public bool People { get; set; } = true;

    /// <summary>Searches on the site, and what they lead to.</summary>
    public bool Search { get; set; } = true;

    /// <summary>What bots fetch, and the missing pages they ask for.</summary>
    public bool Bots { get; set; } = true;

    /// <summary>How often what was counted is written.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A term is shown when it was searched for at least this many times in the period.</summary>
    public int MinTermSearches { get; set; } = 3;

    /// <summary>Different terms kept per site and day; the rest count as one.</summary>
    public int MaxTermsPerDay { get; set; } = 1000;

    /// <summary>Different referring hosts kept per site and day; the rest count as one.</summary>
    public int MaxReferrersPerDay { get; set; } = 500;

    /// <summary>Different missing addresses kept per site and day, for people and for bots each; the rest count as one.</summary>
    public int MaxMissingPerDay { get; set; } = 1000;

    /// <summary>Days terms and their clicks are kept.</summary>
    public int SearchDays { get; set; } = 90;

    /// <summary>Days missing addresses are kept.</summary>
    public int MissingDays { get; set; } = 90;

    /// <summary>Days a page's fetches per bot are kept.</summary>
    public int BotPageDays { get; set; } = 90;

    /// <summary>Months views, referrers and each bot's total are kept.</summary>
    public int MonthsKept { get; set; } = 25;

    /// <summary>Bots to know beside the list, or in place of its row of the same name.</summary>
    public Dictionary<string, KnownBotOptions> KnownBots { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where a host that serves the site alone sends its counts.</summary>
    public StatisticsForwardOptions Forward { get; set; } = new();
}

public sealed class KnownBotOptions
{
    /// <summary>What the bot's user agent carries; its name when unset.</summary>
    public string? Token { get; set; }

    /// <summary>What it fetches for: <c>person</c>, <c>aiSearch</c>, <c>training</c>, <c>search</c> or <c>other</c>.</summary>
    public string Kind { get; set; } = "";
}

public sealed class StatisticsForwardOptions
{
    /// <summary>The CMS's origin (<c>https://cms.example.com</c>).</summary>
    public string? Url { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }

    /// <summary>A service token whose scope is <c>statistics:collect</c>.</summary>
    public string? Token { get; set => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }
}

internal sealed class StatisticsOptionsValidator(AroniaHostSettings host) : IValidateOptions<StatisticsOptions>
{
    public ValidateOptionsResult Validate(string? name, StatisticsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = Problems(options, host.Value.SiteOnly).ToList();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    internal static IEnumerable<string> Problems(StatisticsOptions options, bool siteOnly)
    {
        const string Section = StatisticsOptions.Section;
        if (options.FlushInterval < TimeSpan.FromSeconds(1) || options.FlushInterval > TimeSpan.FromMinutes(5))
        {
            yield return $"{Section}:FlushInterval is {options.FlushInterval}; use 1 second to 5 minutes.";
        }
        foreach (var (key, value, least, most) in new[]
        {
            (nameof(options.MinTermSearches), options.MinTermSearches, 1, 1_000_000),
            (nameof(options.MaxTermsPerDay), options.MaxTermsPerDay, 1, 100_000),
            (nameof(options.MaxReferrersPerDay), options.MaxReferrersPerDay, 1, 100_000),
            (nameof(options.MaxMissingPerDay), options.MaxMissingPerDay, 1, 100_000),
            (nameof(options.SearchDays), options.SearchDays, 7, 366),
            (nameof(options.MissingDays), options.MissingDays, 7, 366),
            (nameof(options.BotPageDays), options.BotPageDays, 7, 366),
            (nameof(options.MonthsKept), options.MonthsKept, 3, 60),
        })
        {
            if (value < least || value > most)
            {
                yield return $"{Section}:{key} is {value}; use {least} to {most}.";
            }
        }
        foreach (var (bot, row) in options.KnownBots)
        {
            if (string.IsNullOrWhiteSpace(bot) || bot.Length > 60 || (row.Token ?? bot).Trim().Length is < 4 or > 100)
            {
                yield return $"{Section}:KnownBots:{bot} needs a name of at most 60 characters and a Token of 4 to 100: a shorter one is in too many user agents.";
            }
            if (!BotKinds.All.Contains(row.Kind))
            {
                yield return $"{Section}:KnownBots:{bot}:Kind is '{row.Kind}'; use {string.Join(", ", BotKinds.All)}.";
            }
        }
        if (options.Forward is not { Url: null, Token: null } && !siteOnly)
        {
            yield return $"{Section}:Forward is for a host that serves the site alone (Aronia:Roles=site): this one has the CMS and counts by itself. Remove it.";
        }
        if (options.Forward.Url is { } url && SiteOrigins.ParseOrigin(url) is null)
        {
            yield return $"{Section}:Forward:Url isn't an origin: give the CMS's scheme and host, such as https://cms.example.com.";
        }
        if (options.Forward.Token is { } token && token.Any(c => c is <= ' ' or > '~'))
        {
            yield return $"{Section}:Forward:Token has a character no token has.";
        }
    }
}

/// <summary>The bots this host knows: the list, with the rows it configures.</summary>
public sealed class StatisticsBots
{
    private readonly Dictionary<string, string> _kinds;

    public StatisticsBots(StatisticsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Configured = [.. options.KnownBots.Select(b => new KnownBot(b.Key, (b.Value.Token ?? b.Key).Trim(), b.Value.Kind))];
        All = KnownBots.Longest(KnownBots.All.Where(b => !Configured.Any(c => string.Equals(c.Name, b.Name, StringComparison.OrdinalIgnoreCase))).Concat(Configured));
        _kinds = All.ToDictionary(b => b.Name, b => b.Kind, StringComparer.OrdinalIgnoreCase);
    }

    internal IReadOnlyList<KnownBot> Configured { get; }

    /// <summary>Every row, in the order a user agent is matched.</summary>
    public IReadOnlyList<KnownBot> All { get; }

    /// <summary>The bot a user agent names, or null when it is none.</summary>
    public string? Match(string? userAgent) => KnownBots.Match(userAgent, All);

    /// <summary>What a counted bot fetches for, as the list says now; <c>other</c> for a name no longer in it.</summary>
    public string KindOf(string bot) => _kinds.GetValueOrDefault(bot, BotKinds.Other);

    /// <summary>The names of the bots of some kinds.</summary>
    public IReadOnlyList<string> Of(params IEnumerable<string> kinds)
    {
        var wanted = kinds.ToHashSet(StringComparer.Ordinal);
        return [.. All.Where(b => wanted.Contains(b.Kind)).Select(b => b.Name)];
    }
}
