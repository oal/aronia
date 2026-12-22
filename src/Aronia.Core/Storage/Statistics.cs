using Aronia.Operations;

namespace Aronia.Storage;

/// <summary>
/// The statistics module's totals (docs/spec/10-platform.md#statistics), on the operation's own session. Its tables are made by
/// the module at startup (<see cref="EnsureAsync"/>), never by a system migration, so a host without the module has none and
/// calls nothing here. Days are UTC and both ends of a period are in it. <see cref="Other"/> is what a value past a day's cap
/// is counted as.
/// </summary>
public interface IStatisticsStore
{
    /// <summary>The value everything past a cap is counted under: no term, path or host can be it.</summary>
    const string Other = "*";

    /// <summary>Makes the tables that aren't there. Hosts starting at once take turns.</summary>
    ValueTask EnsureAsync(CancellationToken cancellationToken);

    // Writing: the flush.

    /// <summary>Which of these pages are published in their site (its own or shared) and locale.</summary>
    ValueTask<IReadOnlySet<StatisticsPage>> GetPublishedAsync(IReadOnlyCollection<StatisticsPage> pages, CancellationToken cancellationToken);

    /// <summary>How many different values a site has stored for a day, <see cref="Other"/> left out, and which of these are among them: what a cap goes by.</summary>
    ValueTask<StatisticsStored> GetStoredAsync(StatisticsValueKind kind, string site, DateOnly day, IReadOnlyCollection<StatisticsValue> values, CancellationToken cancellationToken);

    /// <summary>Adds the counts to what is stored: one statement a table, always in the same order and each table's rows by key, so hosts flushing at once can't deadlock.</summary>
    ValueTask AddAsync(StatisticsCounts counts, CancellationToken cancellationToken);

    // Reading.

    /// <summary>The first and last day each kind of count has.</summary>
    ValueTask<StatisticsCollected> GetCollectedAsync(string site, CancellationToken cancellationToken);

    /// <summary>A site's views and entrances per day, for the days that have any.</summary>
    ValueTask<IReadOnlyList<StatisticsViewDay>> GetViewDaysAsync(string site, StatisticsPeriod period, CancellationToken cancellationToken);

    /// <summary>A site's fetches per bot and day, for the days that have any.</summary>
    ValueTask<IReadOnlyList<StatisticsBotDay>> GetBotDaysAsync(string site, StatisticsPeriod period, CancellationToken cancellationToken);

    /// <summary>A site's entrances per referring host (empty for none).</summary>
    ValueTask<IReadOnlyList<StatisticsReferrerTotal>> GetReferrersAsync(string site, StatisticsPeriod period, CancellationToken cancellationToken);

    /// <summary>The searched terms a query asks for, in its order.</summary>
    ValueTask<IReadOnlyList<StatisticsSearchTotal>> GetSearchesAsync(StatisticsSearchQuery query, CancellationToken cancellationToken);

    /// <summary>The searches a list doesn't show: for terms searched for fewer than <paramref name="atLeast"/> times, and those past a day's cap.</summary>
    ValueTask<(long Hidden, long Other)> GetOtherSearchesAsync(string site, StatisticsPeriod period, string? locale, int atLeast, CancellationToken cancellationToken);

    /// <summary>The entries people opened from searches for these terms, at most <paramref name="perTerm"/> of each, most opened first.</summary>
    ValueTask<IReadOnlyList<StatisticsClickTotal>> GetClicksAsync(string site, StatisticsPeriod period, IReadOnlyCollection<(string Locale, string Term)> terms, int perTerm,
        CancellationToken cancellationToken);

    /// <summary>The missing addresses a query asks for, in its order.</summary>
    ValueTask<IReadOnlyList<StatisticsMissingTotal>> GetMissingAsync(StatisticsMissingQuery query, CancellationToken cancellationToken);

    /// <summary>The requests past a day's cap, of people or of bots.</summary>
    ValueTask<long> GetOtherMissingAsync(string site, StatisticsPeriod period, bool bots, CancellationToken cancellationToken);

    /// <summary>Which bots asked for these missing addresses, and how often.</summary>
    ValueTask<IReadOnlyList<StatisticsMissingBot>> GetMissingBotsAsync(string site, StatisticsPeriod period, IReadOnlyCollection<(string Locale, string Path)> addresses,
        CancellationToken cancellationToken);

    /// <summary>
    /// Published pages with enough views, or enough fetches by some bots, published before a time: in the case of fetches also
    /// fetched at some time by one of <see cref="StatisticsPageQuery.Since"/>'s bots, and by none of them since it was published.
    /// </summary>
    ValueTask<IReadOnlyList<StatisticsPageTotal>> GetPagesAsync(StatisticsPageQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// The site's published pages, with or without counts, in the query's order: most of what it sorts by first, then by title as
    /// <c>entries.find</c> has it, id and locale. With <see cref="StatisticsPageListQuery.Counts"/> also how many each filter has.
    /// </summary>
    ValueTask<StatisticsPageList> ListPagesAsync(StatisticsPageListQuery query, CancellationToken cancellationToken);

    /// <summary>When a site's published variants of an entry were last published, by locale.</summary>
    ValueTask<IReadOnlyDictionary<string, DateTimeOffset>> GetPublishTimesAsync(string site, Guid entry, CancellationToken cancellationToken);

    /// <summary>Entries' views per locale and day, for the days that have any.</summary>
    ValueTask<IReadOnlyList<StatisticsEntryViews>> GetEntryViewsAsync(string site, IReadOnlyCollection<Guid> entries, StatisticsPeriod period, CancellationToken cancellationToken);

    /// <summary>An entry's fetches per locale, day and bot, for the days that have any.</summary>
    ValueTask<IReadOnlyList<StatisticsEntryFetches>> GetEntryFetchesAsync(string site, Guid entry, StatisticsPeriod period, CancellationToken cancellationToken);

    /// <summary>When each bot last fetched these entries, by locale.</summary>
    ValueTask<IReadOnlyList<StatisticsLatestFetch>> GetLatestFetchesAsync(string site, IReadOnlyCollection<Guid> entries, IReadOnlyCollection<string> locales, CancellationToken cancellationToken);

    /// <summary>The terms people opened an entry from, most often first: those searched for at least <paramref name="atLeast"/> times in the locale and period.</summary>
    ValueTask<IReadOnlyList<StatisticsClickTotal>> GetEntryTermsAsync(string site, Guid entry, IReadOnlyCollection<string> locales, StatisticsPeriod period, int atLeast, int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// The site's published pages whose address ends in one of the last segments (at most two for each and locale: enough to know
    /// whether there is one) or lies right under one of the parents (each ending in <c>/</c>; at most <paramref name="perParent"/>
    /// for each and locale, in path order). One pass over the site's canonical addresses, whatever is asked for.
    /// </summary>
    ValueTask<IReadOnlyList<StatisticsAddress>> FindAddressesAsync(string site, IReadOnlyCollection<string> segments, IReadOnlyCollection<string> parents, int perParent,
        CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<StatisticsDismissal>> GetDismissalsAsync(string site, CancellationToken cancellationToken);

    ValueTask SetDismissalAsync(string site, StatisticsDismissal dismissal, CancellationToken cancellationToken);

    /// <summary>Removes a dismissal; whether there was one.</summary>
    ValueTask<bool> RemoveDismissalAsync(string site, string finding, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes at most <paramref name="batch"/> of a table's rows that are past their time, or whose entry no longer exists or
    /// site is neither served nor known. Returns how many.
    /// </summary>
    ValueTask<int> PruneAsync(StatisticsTable table, StatisticsRetention retention, int batch, CancellationToken cancellationToken);
}

public enum StatisticsTable
{
    Views,
    Referrers,
    Searches,
    SearchClicks,
    Missing,
    Bots,
    BotPages,
    BotLatest,
    Dismissals,
}

/// <summary>Both ends included.</summary>
public readonly record struct StatisticsPeriod(DateOnly From, DateOnly To);

/// <summary>A page of a site: an entry in a locale.</summary>
public readonly record struct StatisticsPage(string Site, string Locale, Guid Entry);

/// <summary>What a cap counts the different values of.</summary>
public enum StatisticsValueKind
{
    /// <summary>A locale and a term.</summary>
    Term,

    /// <summary>A host, in no locale.</summary>
    Referrer,

    /// <summary>A locale and a path people asked for.</summary>
    MissingForPeople,

    /// <summary>A locale and a path bots asked for, whichever they were.</summary>
    MissingForBots,

    /// <summary>A locale, a term and the entry opened.</summary>
    Click,
}

public readonly record struct StatisticsValue(string Locale, string Text, Guid? Entry = null);

public sealed record StatisticsStored(int Count, IReadOnlySet<StatisticsValue> Known);

/// <summary>What a flush adds.</summary>
public sealed record StatisticsCounts
{
    public IReadOnlyList<StatisticsViewRow> Views { get; init; } = [];

    public IReadOnlyList<StatisticsReferrerRow> Referrers { get; init; } = [];

    public IReadOnlyList<StatisticsSearchRow> Searches { get; init; } = [];

    public IReadOnlyList<StatisticsClickRow> Clicks { get; init; } = [];

    public IReadOnlyList<StatisticsMissingRow> Missing { get; init; } = [];

    public IReadOnlyList<StatisticsFetchRow> Fetches { get; init; } = [];
}

public sealed record StatisticsViewRow(string Site, DateOnly Day, string Locale, Guid Entry, long Views, long Entrances);

/// <summary>Entrances from a host; an empty one is none.</summary>
public sealed record StatisticsReferrerRow(string Site, DateOnly Day, string Host, long Entrances);

/// <summary>Searches for a term. <see cref="Results"/> is what the latest gave, and counts only with <see cref="Searches"/>.</summary>
public sealed record StatisticsSearchRow(string Site, DateOnly Day, string Locale, string Term, long Searches, long WithoutResults, long Clicks, long Results);

public sealed record StatisticsClickRow(string Site, DateOnly Day, string Locale, string Term, Guid Entry, long Clicks);

/// <summary>Requests for an address that doesn't exist, by a bot or (empty) by people. The locale is empty when the path says it.</summary>
public sealed record StatisticsMissingRow(string Site, DateOnly Day, string Locale, string Path, string Bot, long Requests);

/// <summary>A bot's fetches of a page: they count for the page, for the bot and as the last time it came.</summary>
public sealed record StatisticsFetchRow(string Site, DateOnly Day, string Locale, Guid Entry, string Bot, long Fetches, DateTimeOffset LastFetched);

public sealed record StatisticsCollected(DateOnly? PeopleSince, DateOnly? PeopleLast, DateOnly? SearchSince, DateOnly? SearchLast, DateOnly? BotsSince, DateOnly? BotsLast);

public sealed record StatisticsViewDay(DateOnly Day, long Views, long Entrances);

public sealed record StatisticsBotDay(DateOnly Day, string Bot, long Fetches);

public sealed record StatisticsReferrerTotal(string Host, long Entrances);

public enum StatisticsSearchFilter
{
    All,

    /// <summary>The latest search gave none.</summary>
    WithoutResults,

    /// <summary>It gave some, and at most a tenth of the searches led to a click.</summary>
    FewClicks,
}

/// <summary>
/// Where the next rows of a list start: after the row with this count (at most the query's <c>CountedTo</c>) and key
/// (<c>locale:text</c>, compared by its bytes).
/// </summary>
public readonly record struct StatisticsAfter(long Count, string Key);

/// <summary>Terms by how often they were searched for, most first and then by key.</summary>
public sealed record StatisticsSearchQuery(string Site, StatisticsPeriod Period, int AtLeast, int Limit)
{
    public string? Locale { get; init; }

    /// <summary>This term alone.</summary>
    public string? Term { get; init; }

    public StatisticsSearchFilter Filter { get; init; }

    /// <summary>Counts over this rank alike.</summary>
    public long CountedTo { get; init; } = long.MaxValue;

    public StatisticsAfter? After { get; init; }
}

public sealed record StatisticsSearchTotal(string Locale, string Term, long Searches, long WithoutResults, long Clicks, long Results);

public sealed record StatisticsClickTotal(string Locale, string Term, Guid Entry, long Clicks);

/// <summary>Missing addresses by how often they were asked for, most first and then by key.</summary>
/// <param name="Bots">The bots whose requests count; null for people's.</param>
public sealed record StatisticsMissingQuery(string Site, StatisticsPeriod Period, StatisticsBotFilter? Bots, int AtLeast, int Limit)
{
    public string? Locale { get; init; }

    /// <summary>These paths alone.</summary>
    public IReadOnlyCollection<string>? Paths { get; init; }

    /// <inheritdoc cref="StatisticsSearchQuery.CountedTo"/>
    public long CountedTo { get; init; } = long.MaxValue;

    public StatisticsAfter? After { get; init; }
}

/// <summary>Bots by name; every one when null.</summary>
public sealed record StatisticsBotFilter(IReadOnlyCollection<string>? Names);

public sealed record StatisticsMissingTotal(string Locale, string Path, long Requests);

public sealed record StatisticsMissingBot(string Locale, string Path, string Bot, long Requests);

/// <summary>Published pages by their views, or by some bots' fetches, most first and then by key (<c>locale:entry</c>).</summary>
/// <param name="PublishedBefore">Pages published (last) before this.</param>
public sealed record StatisticsPageQuery(string Site, StatisticsPeriod Period, DateTimeOffset PublishedBefore, int AtLeast, int Limit)
{
    /// <summary>Counts these bots' fetches; null counts people's views.</summary>
    public IReadOnlyCollection<string>? FetchedBy { get; init; }

    /// <summary>With <see cref="FetchedBy"/>: only pages one of these fetched at some time, and none of them since the page was published.</summary>
    public IReadOnlyCollection<string> Since { get; init; } = [];

    /// <summary>This page alone.</summary>
    public (Guid Entry, string Locale)? Page { get; init; }

    /// <inheritdoc cref="StatisticsSearchQuery.CountedTo"/>
    public long CountedTo { get; init; } = long.MaxValue;

    public StatisticsAfter? After { get; init; }
}

/// <param name="Published">When the page last changed: the later of its variant's publish and that of what its locales share (<c>sys.publishedAt</c>).</param>
/// <param name="LastBot">The bot of <see cref="StatisticsPageQuery.Since"/> that fetched it last, and when.</param>
public sealed record StatisticsPageTotal(Guid Entry, string Locale, long Count, DateTimeOffset Published, string? LastBot, DateTimeOffset? LastFetched);

public enum StatisticsPageFilter
{
    All,
    Rising,
    Falling,
    ChangedSinceAiSearch,
    NeverFetchedByAiSearch,
    NotUpdated,
    ReadLess,
}

/// <summary>Published pages by people's views or AI's fetches, most first, then title, id and locale.</summary>
/// <param name="Types">The types that have pages, and whether each has a variant per locale.</param>
/// <param name="Ai">The bots whose fetches count.</param>
/// <param name="AiSearch">Those of them that fetch for AI search.</param>
public sealed record StatisticsPageListQuery(string Site, IReadOnlyDictionary<string, bool> Types, StatisticsPeriod Period, DateTimeOffset Now, IReadOnlyCollection<string> Ai,
    IReadOnlyCollection<string> AiSearch, int Limit)
{
    public string? Locale { get; init; }

    public StatisticsPageFilter Filter { get; init; }

    /// <summary>By fetches rather than views.</summary>
    public bool ByFetches { get; init; }

    /// <summary>Whether people were counted all through the period before: without it no page is rising or falling.</summary>
    public bool ViewsCompare { get; init; }

    /// <summary>The same for fetches; also false where the days before aren't kept.</summary>
    public bool FetchesCompare { get; init; }

    public bool Counts { get; init; }

    /// <summary>After the row with this count and key (<c>locale:entry</c>).</summary>
    public StatisticsAfter? After { get; init; }

    /// <summary>The period before.</summary>
    public StatisticsPeriod Before => new(Period.From.AddDays(-Days), Period.From.AddDays(-1));

    public int Days => Period.To.DayNumber - Period.From.DayNumber + 1;

    /// <summary>Pages published before this are old enough that an AI search bot could have come.</summary>
    public DateTimeOffset AiSearchBefore => Now.AddDays(-7);

    public DateTimeOffset UpdatedBefore => Now.AddDays(-365);

    /// <summary>
    /// A filter's rule, once for both storages: SQL over a page's columns <c>views</c>, <c>views_whole</c> (without today),
    /// <c>views_before</c>, <c>fetches_whole</c>, <c>fetches_before</c>, <c>published_at</c> and <c>last_fetched</c> (by AI
    /// search), with the names of the parameters that hold <see cref="AiSearchBefore"/> and <see cref="UpdatedBefore"/>.
    /// A change is compared as whole numbers: whole × N against before × (N − 1).
    /// </summary>
    public string Condition(StatisticsPageFilter filter, string aiSearchBefore, string updatedBefore)
    {
        string Percent(string of, string compare, int percent) =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{of}_whole * {Days * 100} {compare} {of}_before * {percent * (Days - 1)}");
        return filter switch
        {
            StatisticsPageFilter.Rising => ViewsCompare ? $"(views_before > 0 AND (views >= 20 OR views_before >= 20) AND {Percent("views", ">", 110)})" : "FALSE",
            StatisticsPageFilter.Falling => ViewsCompare ? $"(views_before > 0 AND (views >= 20 OR views_before >= 20) AND {Percent("views", "<", 95)})" : "FALSE",
            StatisticsPageFilter.ChangedSinceAiSearch => "(last_fetched IS NOT NULL AND last_fetched < published_at)",
            StatisticsPageFilter.NeverFetchedByAiSearch => $"(last_fetched IS NULL AND published_at < {aiSearchBefore})",
            StatisticsPageFilter.NotUpdated => $"(published_at < {updatedBefore})",
            StatisticsPageFilter.ReadLess => ViewsCompare && FetchesCompare
                ? $"(views_before >= 20 AND fetches_before >= 20 AND {Percent("views", "<=", 80)} AND {Percent("fetches", ">=", 95)})" : "FALSE",
            _ => "TRUE",
        };
    }
}

/// <param name="ViewsWhole">Without today's, which has only begun.</param>
/// <param name="ViewsBefore">The period before's.</param>
/// <param name="Published">When the page last changed (<c>sys.publishedAt</c>).</param>
public sealed record StatisticsPageListRow(Guid Entry, string Locale, long Views, long ViewsWhole, long ViewsBefore, long Fetches, DateTimeOffset Published);

/// <param name="Counts">How many pages each filter has; null when it wasn't asked for.</param>
public sealed record StatisticsPageList(IReadOnlyList<StatisticsPageListRow> Rows, IReadOnlyDictionary<StatisticsPageFilter, long>? Counts);

public sealed record StatisticsEntryViews(Guid Entry, string Locale, DateOnly Day, long Views, long Entrances);

public sealed record StatisticsEntryFetches(string Locale, DateOnly Day, string Bot, long Fetches);

public sealed record StatisticsLatestFetch(Guid Entry, string Locale, string Bot, DateTimeOffset At);

/// <summary>A published page's address: <see cref="Parent"/>, ending in <c>/</c>, and its last segment.</summary>
public sealed record StatisticsAddress(Guid Entry, string Locale, string Parent, string Segment);

/// <summary>A finding somebody put away, at the count it then had.</summary>
public sealed record StatisticsDismissal(string Finding, long Count, DateTimeOffset At, ActorRef By);

/// <summary>What is still kept: days before these are past their time.</summary>
public sealed record StatisticsRetention(DateOnly Totals, DateOnly Searches, DateOnly Missing, DateOnly BotPages, DateTimeOffset Dismissals, IReadOnlyCollection<string> ServedSites);
