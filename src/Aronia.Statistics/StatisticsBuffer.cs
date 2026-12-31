using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Statistics;

/// <summary>
/// Counts on a host with the CMS (docs/spec/10-platform.md#statistics): each event is cleaned and matched as it arrives and
/// added to counters in memory, which <see cref="FlushAsync"/> adds to the tables. Nothing of an event is kept but the numbers.
/// </summary>
public sealed class StatisticsBuffer : IStatisticsCollector
{
    /// <summary>The most different things that wait to be written. A host that can't write for long stops counting new ones.</summary>
    public const int MaxKeys = 50_000;

    private readonly StatisticsState _state;
    private readonly StatisticsBots _bots;
    private readonly SiteOrigins _origins;
    private readonly SchemaRegistry _registry;
    private readonly IStorage _storage;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _flushing = new(1, 1);
    private readonly Dictionary<string, HashSet<string>> _hosts;
    private Counters _counters = new();

    internal StatisticsBuffer(StatisticsState state, StatisticsBots bots, SiteOrigins origins, SchemaRegistry registry, IStorage storage, TimeProvider clock)
    {
        (_state, _bots, _origins, _registry, _storage, _clock) = (state, bots, origins, registry, storage, clock);
        _hosts = registry.ServedSites.ToDictionary(s => s.Id, s => HostsOf(origins.AddressOf(s.Id)), StringComparer.Ordinal);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A count is never worth a page: whatever is wrong with one, it is dropped.")]
    public void Add(StatisticsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!_state.Counts(e.Type))
        {
            StatisticsMetrics.Record(e.Type, StatisticsMetrics.Outcome.Filtered);
            return;
        }
        string? refused;
        try
        {
            refused = Count(e);
        }
        catch (Exception)
        {
            refused = StatisticsMetrics.Outcome.Dropped;
        }
        if (refused is not null)
        {
            StatisticsMetrics.Record(e.Type, refused);
        }
    }

    /// <summary>Adds the event to the counters; else what became of it.</summary>
    private string? Count(StatisticsEvent e)
    {
        const string Dropped = StatisticsMetrics.Outcome.Dropped;
        if (SiteOf(e) is not { } at)
        {
            return Dropped;
        }
        var (site, hostLocale, host) = at;
        var now = _clock.GetUtcNow();
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        // Only a locale of the site: a made-up one could otherwise be a way to store any text.
        if (e.Locale is not null && !site.Locales.Contains(e.Locale))
        {
            return Dropped;
        }
        switch (e.Type)
        {
            case StatisticsEventType.View when e is { Entry: { } entry, Locale: { } locale }:
                return Add(c => c.Views, new ViewKey(site.Id, day, locale, entry, e.Entrance ? EntranceFrom(e, site, host) : null), static (_, n) => n + 1);
            case StatisticsEventType.Search when e.Locale is { } locale:
                if (StatisticsText.Term(e.Term) is not { } term)
                {
                    return Dropped;
                }
                if (Add(c => c.Searches, new TermKey(site.Id, day, locale, term), (_, n) => new Searched(n.Searches + 1, n.WithoutResults + (e.Results == 0 ? 1 : 0), e.Results)) is { } refused)
                {
                    return refused;
                }
                if (e.Click is { } opened)
                {
                    Add(c => c.Clicks, new ClickKey(site.Id, day, locale, term, opened), static (_, n) => n with { Clicks = n.Clicks + 1 });
                }
                return null;
            case StatisticsEventType.SearchClick when e is { Entry: { } entry, Locale: { } locale }:
                return StatisticsText.Term(e.Term) is not { } clicked ? Dropped
                    : Add(c => c.Clicks, new ClickKey(site.Id, day, locale, clicked, entry), static (_, n) => new Clicked(n.Clicks + 1, n.Events + 1));
            case StatisticsEventType.Missing:
                return StatisticsText.Path(e.Path) is not { } path ? Dropped
                    : Add(c => c.Missing, new MissingKey(site.Id, day, hostLocale ?? "", path, ""), static (_, n) => n + 1);
            case StatisticsEventType.Fetch:
                if (_bots.Match(e.UserAgent) is not { } bot)
                {
                    return Dropped;
                }
                if (e is { Entry: { } fetched, Locale: { } of })
                {
                    return Add(c => c.Fetches, new FetchKey(site.Id, day, of, fetched, bot), (_, n) => new Fetched(n.Count + 1, now));
                }
                return StatisticsText.Path(e.Path) is not { } asked ? Dropped
                    : Add(c => c.Missing, new MissingKey(site.Id, day, hostLocale ?? "", asked, bot), static (_, n) => n + 1);
            default:
                return Dropped;
        }
    }

    private string? Add<TKey, TValue>(Func<Counters, Dictionary<TKey, TValue>> table, TKey key, Func<TKey, TValue, TValue> add)
        where TKey : notnull where TValue : struct
    {
        lock (_lock)
        {
            var rows = table(_counters);
            var there = rows.TryGetValue(key, out var value);
            if (!there && _counters.Keys >= MaxKeys)
            {
                return StatisticsMetrics.Outcome.Overflow;
            }
            rows[key] = add(key, value);
            return null;
        }
    }

    /// <summary>The site an event is of, the locale its host is on a site with a host per locale, and the event's host when an
    /// entrance compares it; null when it is no site this host serves.</summary>
    private (SiteDefinition Site, string? Locale, string? Host)? SiteOf(StatisticsEvent e)
    {
        var hasNamed = e.Site is { Length: > 0 };
        var named = hasNamed ? _registry.FindServedSite(e.Site!) : null;
        if (hasNamed && named is null)
        {
            return null;
        }
        SiteMatch? match = null;
        if ((named is null || named.UrlStrategy == UrlStrategy.HostPerLocale) && _origins.Configured && e.Host is { Length: > 0 } host)
        {
            // Which scheme the site was read on isn't said, and only decides which port a host without one has.
            match = (RequestUrl.TryParse($"https://{host}/", out var secure) ? _origins.Match(secure) : null)
                ?? (RequestUrl.TryParse($"http://{host}/", out var plain) ? _origins.Match(plain) : null);
        }
        var site = named ?? match?.Site ?? (_registry.ServedSites.Count == 1 ? _registry.ServedSites[0] : null);
        if (site is null)
        {
            return null;
        }
        var locale = match?.Site.Id == site.Id && site.UrlStrategy == UrlStrategy.HostPerLocale ? match.Locale : null;
        var entranceHost = e is { Type: StatisticsEventType.View, Entrance: true } ? StatisticsText.Host(e.Host) : null;
        return (site, locale, entranceHost);
    }

    /// <summary>The host an entrance came from, empty when it isn't known; null when it came from the site itself and is none.</summary>
    private string? EntranceFrom(StatisticsEvent e, SiteDefinition site, string? host)
    {
        var from = StatisticsText.Host(e.Referrer);
        if (from is not null && (from == host || (_hosts.TryGetValue(site.Id, out var own) && own.Contains(from))))
        {
            return null;
        }
        return KnownReferrers.HostOfSource(e.Source) ?? (from is not null && from.Contains('.', StringComparison.Ordinal) ? from : "");
    }

    private static HashSet<string> HostsOf(SiteAddress address)
    {
        IEnumerable<string?> names = [address.Origin, .. address.Aliases, .. address.Locales.Values.SelectMany(l => (IEnumerable<string?>)[l.Origin, .. l.Aliases])];
        return names.Select(n => StatisticsText.Host(Uri.TryCreate(n, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Authority : n))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Writes what waits, in one transaction. When it can't, everything is put back for the next time and the failure thrown.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _flushing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Counters taken;
            lock (_lock)
            {
                if (_counters.Keys == 0)
                {
                    return;
                }
                (taken, _counters) = (_counters, new Counters());
            }
            var started = Stopwatch.GetTimestamp();
            try
            {
                if (!await _state.IsOnAsync(cancellationToken).ConfigureAwait(false))
                {
                    taken.Record(null);
                    return;
                }
                IReadOnlySet<StatisticsPage> published;
                await using (var session = await _storage.BeginAsync(cancellationToken).ConfigureAwait(false))
                {
                    published = await session.Statistics.GetPublishedAsync(taken.Pages(), cancellationToken).ConfigureAwait(false);
                    await session.Statistics.AddAsync(await RowsAsync(taken, published, session.Statistics, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                taken.Record(published);
            }
            catch (Exception)
            {
                PutBack(taken);
                StatisticsMetrics.FlushFailures.Add(1);
                throw;
            }
            finally
            {
                StatisticsMetrics.FlushDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }
        finally
        {
            _flushing.Release();
        }
    }

    private void PutBack(Counters taken)
    {
        lock (_lock)
        {
            // What arrived since is the later: it goes on top, as far as there is room.
            var since = _counters;
            _counters = taken;
            taken.Merge(since, MaxKeys);
        }
    }

    private async ValueTask<StatisticsCounts> RowsAsync(Counters taken, IReadOnlySet<StatisticsPage> published, IStatisticsStore store, CancellationToken ct)
    {
        var options = _state.Options;
        var views = taken.Views.Where(v => published.Contains(v.Key.Page)).ToList();
        var clicks = taken.Clicks.Where(c => published.Contains(c.Key.Page)).ToList();

        var referrers = new Dictionary<(string Site, DateOnly Day, string Host), long>();
        foreach (var group in views.Where(v => v.Key.From is not null).GroupBy(v => (v.Key.Site, v.Key.Day)))
        {
            var hosts = group.GroupBy(v => v.Key.From!, StringComparer.Ordinal).ToDictionary(g => new StatisticsValue("", g.Key), g => g.Sum(v => v.Value));
            var kept = await KeptAsync(store, StatisticsValueKind.Referrer, group.Key.Site, group.Key.Day, hosts, options.MaxReferrersPerDay, ct).ConfigureAwait(false);
            foreach (var (host, count) in hosts)
            {
                var name = kept.Contains(host) ? host.Text : IStatisticsStore.Other;
                referrers[(group.Key.Site, group.Key.Day, name)] = referrers.GetValueOrDefault((group.Key.Site, group.Key.Day, name)) + count;
            }
        }

        var searches = new Dictionary<TermKey, (Searched Searched, long Clicks)>();
        var clicked = new List<StatisticsClickRow>();
        var days = taken.Searches.Keys.Select(s => (s.Site, s.Day)).Concat(clicks.Select(c => (c.Key.Site, c.Key.Day))).Distinct().ToList();
        foreach (var (site, day) in days)
        {
            var searched = taken.Searches.Where(s => s.Key.Site == site && s.Key.Day == day).ToList();
            var opened = clicks.Where(c => c.Key.Site == site && c.Key.Day == day).ToList();
            var terms = new Dictionary<StatisticsValue, long>();
            foreach (var (value, count) in searched.Select(s => (new StatisticsValue(s.Key.Locale, s.Key.Term), s.Value.Searches))
                .Concat(opened.Select(c => (new StatisticsValue(c.Key.Locale, c.Key.Term), c.Value.Clicks))))
            {
                terms[value] = terms.GetValueOrDefault(value) + count;
            }
            var kept = await KeptAsync(store, StatisticsValueKind.Term, site, day, terms, options.MaxTermsPerDay, ct).ConfigureAwait(false);
            TermKey KeyOf(string locale, string term) => new(site, day, locale, kept.Contains(new StatisticsValue(locale, term)) ? term : IStatisticsStore.Other);
            foreach (var (key, value) in searched)
            {
                var row = KeyOf(key.Locale, key.Term);
                var (total, sum) = searches.GetValueOrDefault(row);
                searches[row] = (new Searched(total.Searches + value.Searches, total.WithoutResults + value.WithoutResults, row.Term == IStatisticsStore.Other ? 0 : value.Results), sum);
            }
            foreach (var (key, value) in opened)
            {
                var row = KeyOf(key.Locale, key.Term);
                var (total, sum) = searches.GetValueOrDefault(row);
                searches[row] = (total, sum + value.Clicks);
            }
            // Which entry was opened is kept for the terms that are, up to twice as many pairs.
            var pairs = opened.Where(c => kept.Contains(new StatisticsValue(c.Key.Locale, c.Key.Term)))
                .ToDictionary(c => new StatisticsValue(c.Key.Locale, c.Key.Term, c.Key.Entry), c => c.Value.Clicks);
            var keptPairs = await KeptAsync(store, StatisticsValueKind.Click, site, day, pairs, options.MaxTermsPerDay * 2, ct).ConfigureAwait(false);
            clicked.AddRange(pairs.Where(p => keptPairs.Contains(p.Key)).Select(p => new StatisticsClickRow(site, day, p.Key.Locale, p.Key.Text, p.Key.Entry!.Value, p.Value)));
        }

        var missing = new Dictionary<MissingKey, long>();
        foreach (var group in taken.Missing.GroupBy(m => (m.Key.Site, m.Key.Day, Bots: m.Key.Bot.Length > 0)))
        {
            var paths = group.GroupBy(m => new StatisticsValue(m.Key.Locale, m.Key.Path)).ToDictionary(g => g.Key, g => g.Sum(m => m.Value));
            var kept = await KeptAsync(store, group.Key.Bots ? StatisticsValueKind.MissingForBots : StatisticsValueKind.MissingForPeople, group.Key.Site, group.Key.Day, paths,
                options.MaxMissingPerDay, ct).ConfigureAwait(false);
            foreach (var (key, count) in group)
            {
                var row = kept.Contains(new StatisticsValue(key.Locale, key.Path)) ? key : key with { Path = IStatisticsStore.Other };
                missing[row] = missing.GetValueOrDefault(row) + count;
            }
        }

        return new StatisticsCounts
        {
            Views = [.. views.GroupBy(v => (v.Key.Page, v.Key.Day))
                .Select(g => new StatisticsViewRow(g.Key.Page.Site, g.Key.Day, g.Key.Page.Locale, g.Key.Page.Entry, g.Sum(v => v.Value), g.Where(v => v.Key.From is not null).Sum(v => v.Value)))],
            Referrers = [.. referrers.Select(r => new StatisticsReferrerRow(r.Key.Site, r.Key.Day, r.Key.Host, r.Value))],
            Searches = [.. searches.Select(s => new StatisticsSearchRow(s.Key.Site, s.Key.Day, s.Key.Locale, s.Key.Term, s.Value.Searched.Searches, s.Value.Searched.WithoutResults, s.Value.Clicks, s.Value.Searched.Results))],
            Clicks = clicked,
            Missing = [.. missing.Select(m => new StatisticsMissingRow(m.Key.Site, m.Key.Day, m.Key.Locale, m.Key.Path, m.Key.Bot, m.Value))],
            Fetches = [.. taken.Fetches.Where(f => published.Contains(f.Key.Page))
                .Select(f => new StatisticsFetchRow(f.Key.Site, f.Key.Day, f.Key.Locale, f.Key.Entry, f.Key.Bot, f.Value.Count, f.Value.Last))],
        };
    }

    /// <summary>The values that count under their own name: those the day has already, then the most counted of the new ones while there is room.</summary>
    private static async ValueTask<HashSet<StatisticsValue>> KeptAsync(IStatisticsStore store, StatisticsValueKind kind, string site, DateOnly day,
        IReadOnlyDictionary<StatisticsValue, long> values, int cap, CancellationToken ct)
    {
        // No referrer isn't a value, and takes no room.
        var kept = values.Keys.Where(v => v.Text.Length == 0).ToHashSet();
        var asked = values.Keys.Where(v => v.Text.Length > 0).ToList();
        if (asked.Count == 0)
        {
            return kept;
        }
        var stored = await store.GetStoredAsync(kind, site, day, asked, ct).ConfigureAwait(false);
        kept.UnionWith(stored.Known);
        kept.UnionWith(asked.Where(v => !stored.Known.Contains(v))
            .OrderByDescending(v => values[v]).ThenBy(v => v.Text, StringComparer.Ordinal).ThenBy(v => v.Locale, StringComparer.Ordinal).ThenBy(v => v.Entry)
            .Take(Math.Max(0, cap - stored.Count)));
        return kept;
    }

    /// <param name="From">The host an entrance came from (empty when it isn't known); null for a view that is none.</param>
    private readonly record struct ViewKey(string Site, DateOnly Day, string Locale, Guid Entry, string? From)
    {
        public StatisticsPage Page => new(Site, Locale, Entry);
    }

    private readonly record struct TermKey(string Site, DateOnly Day, string Locale, string Term);

    private readonly record struct ClickKey(string Site, DateOnly Day, string Locale, string Term, Guid Entry)
    {
        public StatisticsPage Page => new(Site, Locale, Entry);
    }

    private readonly record struct MissingKey(string Site, DateOnly Day, string Locale, string Path, string Bot);

    private readonly record struct FetchKey(string Site, DateOnly Day, string Locale, Guid Entry, string Bot)
    {
        public StatisticsPage Page => new(Site, Locale, Entry);
    }

    /// <param name="Results">What the latest search gave.</param>
    private readonly record struct Searched(long Searches, long WithoutResults, long Results);

    /// <param name="Events">Those that came as events of their own; the others came with their search.</param>
    private readonly record struct Clicked(long Clicks, long Events);

    private readonly record struct Fetched(long Count, DateTimeOffset Last);

    private sealed class Counters
    {
        public Dictionary<ViewKey, long> Views { get; } = [];

        public Dictionary<TermKey, Searched> Searches { get; } = [];

        public Dictionary<ClickKey, Clicked> Clicks { get; } = [];

        public Dictionary<MissingKey, long> Missing { get; } = [];

        public Dictionary<FetchKey, Fetched> Fetches { get; } = [];

        public int Keys => Views.Count + Searches.Count + Clicks.Count + Missing.Count + Fetches.Count;

        public HashSet<StatisticsPage> Pages() =>
            [.. Views.Keys.Select(k => k.Page), .. Clicks.Keys.Select(k => k.Page), .. Fetches.Keys.Select(k => k.Page)];

        /// <summary>Adds later counts, leaving out new keys past <paramref name="max"/>.</summary>
        public void Merge(Counters later, int max)
        {
            Merge(Views, later.Views, max, static (a, b) => a + b, _ => StatisticsEventType.View, static v => v);
            Merge(Searches, later.Searches, max, static (a, b) => new Searched(a.Searches + b.Searches, a.WithoutResults + b.WithoutResults, b.Results), _ => StatisticsEventType.Search, static v => v.Searches);
            Merge(Clicks, later.Clicks, max, static (a, b) => new Clicked(a.Clicks + b.Clicks, a.Events + b.Events), _ => StatisticsEventType.SearchClick, static v => v.Events);
            Merge(Missing, later.Missing, max, static (a, b) => a + b, TypeOf, static v => v);
            Merge(Fetches, later.Fetches, max, static (a, b) => new Fetched(a.Count + b.Count, a.Last > b.Last ? a.Last : b.Last), _ => StatisticsEventType.Fetch, static v => v.Count);
        }

        private void Merge<TKey, TValue>(Dictionary<TKey, TValue> into, Dictionary<TKey, TValue> later, int max, Func<TValue, TValue, TValue> add, Func<TKey, StatisticsEventType> type,
            Func<TValue, long> events) where TKey : notnull
        {
            foreach (var (key, value) in later)
            {
                if (into.TryGetValue(key, out var there))
                {
                    into[key] = add(there, value);
                }
                else if (Keys < max)
                {
                    into[key] = value;
                }
                else
                {
                    StatisticsMetrics.Record(type(key), StatisticsMetrics.Outcome.Overflow, events(value));
                }
            }
        }

        private static StatisticsEventType TypeOf(MissingKey key) => key.Bot.Length == 0 ? StatisticsEventType.Missing : StatisticsEventType.Fetch;

        /// <summary>Counts what became of the events: written where their entry is published, or, without <paramref name="published"/>, left out.</summary>
        public void Record(IReadOnlySet<StatisticsPage>? published)
        {
            string Outcome(StatisticsPage? page) => published is null ? StatisticsMetrics.Outcome.Filtered
                : page is { } p && !published.Contains(p) ? StatisticsMetrics.Outcome.Unpublished
                : StatisticsMetrics.Outcome.Counted;
            var totals = Views.Select(v => (Type: StatisticsEventType.View, Outcome: Outcome(v.Key.Page), Count: v.Value))
                .Concat(Searches.Select(s => (Type: StatisticsEventType.Search, Outcome: Outcome(null), Count: s.Value.Searches)))
                .Concat(Clicks.Select(c => (Type: StatisticsEventType.SearchClick, Outcome: Outcome(c.Key.Page), Count: c.Value.Events)))
                .Concat(Missing.Select(m => (Type: TypeOf(m.Key), Outcome: Outcome(null), Count: m.Value)))
                .Concat(Fetches.Select(f => (Type: StatisticsEventType.Fetch, Outcome: Outcome(f.Key.Page), Count: f.Value.Count)));
            foreach (var group in totals.GroupBy(t => (t.Type, t.Outcome)))
            {
                StatisticsMetrics.Record(group.Key.Type, group.Key.Outcome, group.Sum(t => t.Count));
            }
        }
    }
}
