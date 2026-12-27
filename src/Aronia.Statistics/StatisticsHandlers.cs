using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Statistics;

internal sealed class GetSiteStatisticsHandler(StatisticsReads reads) : IOperationHandler<GetSiteStatistics, SiteStatistics>
{
    public async ValueTask<SiteStatistics> Handle(GetSiteStatistics op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        StatisticsReads.RequireWholeSite(ctx, site);
        var period = StatisticsReads.Period(ctx, op.Days ?? 28);
        var before = StatisticsReads.Before(period);
        var both = new StatisticsPeriod(before.From, period.To);
        var store = ctx.Session.Statistics;
        var collected = await store.GetCollectedAsync(site.Id, ct).ConfigureAwait(false);
        var views = await store.GetViewDaysAsync(site.Id, both, ct).ConfigureAwait(false);
        var fetches = (await store.GetBotDaysAsync(site.Id, both, ct).ConfigureAwait(false)).Where(f => BotKinds.Ai.Contains(reads.Bots.KindOf(f.Bot))).ToList();
        var viewSeries = StatisticsReads.Series(period, views.Select(v => (v.Day, v.Views)));
        var fetchSeries = StatisticsReads.Series(period, fetches.Select(f => (f.Day, f.Fetches)));
        return new SiteStatistics(site.Id, period.From, period.To, await reads.CollectingAsync(ctx, site, collected, ct).ConfigureAwait(false),
            viewSeries.Sum(), views.Where(v => v.Day >= period.From).Sum(v => v.Entrances),
            StatisticsReads.Change(viewSeries, views.Where(v => v.Day < period.From).Sum(v => v.Views), collected.PeopleSince, before), viewSeries,
            fetchSeries.Sum(), StatisticsReads.Change(fetchSeries, fetches.Where(f => f.Day < period.From).Sum(f => f.Fetches), collected.BotsSince, before), fetchSeries);
    }
}

internal sealed class GetEntryStatisticsHandler(StatisticsReads reads) : IOperationHandler<GetEntryStatistics, EntryStatistics>
{
    /// <summary>The days a bot must have fetched the site in to be expected at the entry.</summary>
    private const int BotDays = 28;

    private const int TermsShown = 10;

    public async ValueTask<EntryStatistics> Handle(GetEntryStatistics op, OperationContext ctx, CancellationToken ct)
    {
        // A deleted entry is still there, and keeps its numbers.
        var row = await ctx.Content.GetEntryAsync(op.Entry.Id, ct).ConfigureAwait(false);
        if (row is null || row.CreatedIn is not null || (row.SiteId is not null && (!ctx.Actor.ReadsSite(row.SiteId) || (op.Site ?? row.SiteId) != row.SiteId)))
        {
            throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{op.Entry.Id}'{(op.Site is null ? "" : $" on the site '{op.Site}'")}.", "statistics.pages lists a site's published pages.");
        }
        var site = StatisticsReads.SiteOf(ctx, op.Site ?? row.SiteId);
        var locale = op.Locale ?? op.Entry.Locale;
        StatisticsReads.CheckLocale(site, locale);
        IReadOnlyList<string> asked = locale is null ? site.Locales : [locale];
        var reach = await EntryReach.WhereAsync(ctx, Permissions.StatisticsRead, [.. asked.Select(l => new EntryVariant(row.Id, l))], ct).ConfigureAwait(false);
        var locales = asked.Where(l => reach.Contains(new EntryVariant(row.Id, l))).ToList();
        if (locales.Count == 0)
        {
            throw Fail.Refused(RefusedReason.MissingPermission, $"You don't have '{Permissions.StatisticsRead}' where the entry '{row.Id}' is.",
                "Ask for a role that has it there. Don't try to reach the same result through another operation.");
        }

        var period = StatisticsReads.Period(ctx, op.Days ?? 28);
        var before = StatisticsReads.Before(period);
        var store = ctx.Session.Statistics;
        var collected = await store.GetCollectedAsync(site.Id, ct).ConfigureAwait(false);
        var times = await store.GetPublishTimesAsync(site.Id, row.Id, ct).ConfigureAwait(false);
        var published = locales.Where(times.ContainsKey).ToDictionary(l => l, l => times[l], StringComparer.Ordinal);
        var shown = published.ContainsKey(site.DefaultLocale) || published.Count == 0 && locales.Contains(site.DefaultLocale) ? site.DefaultLocale : published.Keys.FirstOrDefault() ?? locales[0];
        var entries = await StatisticsReads.EntriesAsync(ctx, site, [(row.Id, shown)], ct).ConfigureAwait(false);

        var views = (await store.GetEntryViewsAsync(site.Id, [row.Id], new StatisticsPeriod(before.From, period.To), ct).ConfigureAwait(false)).Where(v => locales.Contains(v.Locale)).ToList();
        var viewSeries = StatisticsReads.Series(period, views.Select(v => (v.Day, v.Views)));
        var fetches = (await store.GetEntryFetchesAsync(site.Id, row.Id, period, ct).ConfigureAwait(false))
            .Where(f => locales.Contains(f.Locale) && BotKinds.Ai.Contains(reads.Bots.KindOf(f.Bot))).ToList();
        var fetchSeries = StatisticsReads.Series(period, fetches.Select(f => (f.Day, f.Fetches)));
        var ofKind = fetches.ToLookup(f => reads.Bots.KindOf(f.Bot), f => f.Fetches);
        var publishes = (await ctx.Content.GetPublicationEventsAsync([row.Id], ct).ConfigureAwait(false))
            .Where(e => e.Type == "entry.published" && e.At >= new DateTimeOffset(period.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) && Publishes(e, locales))
            .Select(e => e.At).Distinct().Order().Select(at => new StatisticsPublish(at));
        var searches = await store.GetEntryTermsAsync(site.Id, row.Id, locales, period, reads.Options.MinTermSearches, TermsShown, ct).ConfigureAwait(false);
        return new EntryStatistics(site.Id, period.From, period.To, entries.GetValueOrDefault((row.Id, shown)) ?? new StatisticsEntry(row.Id, row.Type, shown, null, null),
            published.Count == 0 ? null : published.Values.Max(), viewSeries.Sum(), views.Where(v => v.Day >= period.From).Sum(v => v.Entrances),
            StatisticsReads.Change(viewSeries, views.Where(v => v.Day < period.From).Sum(v => v.Views), collected.PeopleSince, before), viewSeries, [.. publishes],
            fetchSeries.Sum(), fetchSeries, new FetchesByKind(ofKind[BotKinds.Person].Sum(), ofKind[BotKinds.AiSearch].Sum(), ofKind[BotKinds.Training].Sum()),
            await BotsAsync(ctx, site.Id, row.Id, locales, published, fetches, ct).ConfigureAwait(false), [.. searches.Select(s => new EntrySearch(s.Term, s.Clicks))]);
    }

    private async ValueTask<IReadOnlyList<EntryBot>> BotsAsync(OperationContext ctx, string site, Guid entry, List<string> locales, Dictionary<string, DateTimeOffset> published,
        List<StatisticsEntryFetches> fetches, CancellationToken ct)
    {
        var store = ctx.Session.Statistics;
        var latest = (await store.GetLatestFetchesAsync(site, [entry], locales, ct).ConfigureAwait(false)).ToLookup(l => l.Bot, StringComparer.Ordinal);
        var ofSite = await store.GetBotDaysAsync(site, StatisticsReads.Period(ctx, BotDays), ct).ConfigureAwait(false);
        var counts = fetches.ToLookup(f => f.Bot, f => f.Fetches, StringComparer.Ordinal);
        string? Since(string bot)
        {
            if (published.Count == 0)
            {
                return null;
            }
            var last = latest[bot].ToDictionary(l => l.Locale, l => l.At, StringComparer.Ordinal);
            return last.Count == 0 ? "never" : published.Any(p => last.TryGetValue(p.Key, out var at) && at < p.Value) ? "before" : "after";
        }
        return [.. ofSite.Select(b => b.Bot).Where(b => reads.Bots.KindOf(b) == BotKinds.AiSearch).Concat(latest.Select(l => l.Key)).Distinct(StringComparer.Ordinal)
            .Select(b => new EntryBot(b, reads.Bots.KindOf(b), counts[b].Sum(), latest[b].Select(l => (DateTimeOffset?)l.At).Max(), Since(b)))
            .Where(b => BotKinds.Ai.Contains(b.Kind))
            .OrderByDescending(b => b.Kind == BotKinds.AiSearch).ThenByDescending(b => b.Fetches).ThenByDescending(b => b.LastFetched).ThenBy(b => b.Bot, StringComparer.Ordinal)];
    }

    /// <summary>Whether a publish changed one of these locales' pages: what they share does too.</summary>
    private static bool Publishes(PublicationEventRow published, List<string> locales) =>
        EventPayloads.Items(published.Payload["parts"]).OfType<JsonObject>()
            .Any(p => EventPayloads.Text(p["locale"]) is not { Length: > 0 } locale || locales.Contains(locale));
}

internal sealed class GetPageStatisticsHandler(StatisticsReads reads) : IOperationHandler<GetPageStatistics, PageStatistics>
{
    public async ValueTask<PageStatistics> Handle(GetPageStatistics op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        StatisticsReads.CheckLocale(site, op.Locale);
        var period = StatisticsReads.Period(ctx, op.Days ?? 28);
        var before = StatisticsReads.Before(period);
        var list = $"statistics.pages|{site.Id}|{op.Locale}|{op.Filter ?? "all"}|{op.Sort ?? "views"}";
        var after = await reads.Cursors.ReadAsync(op.Cursor, list, period, ct).ConfigureAwait(false);
        var limit = op.Limit ?? 50;
        var whole = StatisticsReads.WholeSite(ctx, site);
        var store = ctx.Session.Statistics;
        var collected = await store.GetCollectedAsync(site.Id, ct).ConfigureAwait(false);
        var most = whole ? limit : reads.MostPagesRead;
        var search = reads.Bots.Of(BotKinds.AiSearch);
        var query = new StatisticsPageListQuery(site.Id, ctx.Schema.Types.Where(t => t.IsPage).ToDictionary(t => t.Key, t => t.HasVariants, StringComparer.Ordinal), period, ctx.Now,
            reads.Bots.Of(BotKinds.Ai), search, most + 1)
        {
            Locale = op.Locale, ByFetches = op.Sort == "fetches", Counts = whole, After = after,
            ViewsCompare = StatisticsReads.Compares(collected.PeopleSince, before),
            // A bot's fetches of a page aren't kept long enough to compare 90 days.
            FetchesCompare = period.To.DayNumber - before.From.DayNumber < reads.Options.BotPageDays && StatisticsReads.Compares(collected.BotsSince, before),
            Filter = op.Filter switch
            {
                "rising" => StatisticsPageFilter.Rising,
                "falling" => StatisticsPageFilter.Falling,
                "changedSinceAiSearch" => StatisticsPageFilter.ChangedSinceAiSearch,
                "neverFetchedByAiSearch" => StatisticsPageFilter.NeverFetchedByAiSearch,
                "notUpdated" => StatisticsPageFilter.NotUpdated,
                "readLess" => StatisticsPageFilter.ReadLess,
                _ => StatisticsPageFilter.All,
            },
        };
        var found = await store.ListPagesAsync(query, ct).ConfigureAwait(false);
        var kept = new List<StatisticsPageListRow>();
        var last = -1;
        foreach (var chunk in found.Rows.Take(most).Chunk(500))
        {
            var reach = await EntryReach.WhereAsync(ctx, Permissions.StatisticsRead, [.. chunk.Select(r => new EntryVariant(r.Entry, r.Locale))], ct).ConfigureAwait(false);
            foreach (var row in chunk)
            {
                if (kept.Count == limit)
                {
                    break;
                }
                last++;
                if (reach.Contains(new EntryVariant(row.Entry, row.Locale)))
                {
                    kept.Add(row);
                }
            }
            if (kept.Count == limit)
            {
                break;
            }
        }

        var ids = kept.Select(r => r.Entry).Distinct().ToList();
        var entries = await StatisticsReads.EntriesAsync(ctx, site, kept.Select(r => (r.Entry, r.Locale)), ct).ConfigureAwait(false);
        var views = (await store.GetEntryViewsAsync(site.Id, ids, period, ct).ConfigureAwait(false)).ToLookup(v => (v.Entry, v.Locale));
        var searched = search.ToHashSet(StringComparer.Ordinal);
        var latest = (await store.GetLatestFetchesAsync(site.Id, ids, [.. kept.Select(r => r.Locale).Distinct()], ct).ConfigureAwait(false)).Where(l => searched.Contains(l.Bot)).ToLookup(l => (l.Entry, l.Locale));
        PageStatisticsRow Row(StatisticsPageListRow r)
        {
            var bot = latest[(r.Entry, r.Locale)].OrderByDescending(l => l.At).ThenBy(l => l.Bot, StringComparer.Ordinal).FirstOrDefault();
            return new PageStatisticsRow(entries[(r.Entry, r.Locale)], r.Views, StatisticsReads.Change(r.ViewsWhole, query.Days, r.ViewsBefore, query.ViewsCompare),
                StatisticsReads.Series(period, views[(r.Entry, r.Locale)].Select(v => (v.Day, v.Views))), r.Fetches, r.Published, bot is null ? null : new StatisticsBotFetch(bot.Bot, bot.At));
        }
        var at = last < 0 ? null : found.Rows[last];
        return new PageStatistics(site.Id, period.From, period.To, [.. kept.Where(r => entries.ContainsKey((r.Entry, r.Locale))).Select(Row)],
            found.Counts is { } c ? new PageStatisticsCounts(c[StatisticsPageFilter.All], c[StatisticsPageFilter.Rising], c[StatisticsPageFilter.Falling], c[StatisticsPageFilter.ChangedSinceAiSearch],
                c[StatisticsPageFilter.NeverFetchedByAiSearch], c[StatisticsPageFilter.NotUpdated], op.Days == 90 ? null : c[StatisticsPageFilter.ReadLess]) : null,
            at is not null && last + 1 < found.Rows.Count ? await reads.Cursors.WriteAsync(list, period, new StatisticsAfter(query.ByFetches ? at.Fetches : at.Views, $"{at.Locale}:{at.Entry}"), ct).ConfigureAwait(false) : null);
    }
}

internal sealed class GetSiteSearchesHandler(StatisticsReads reads) : IOperationHandler<GetSiteSearches, SiteSearches>
{
    private const int EntriesShown = 3;

    public async ValueTask<SiteSearches> Handle(GetSiteSearches op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        StatisticsReads.CheckLocale(site, op.Locale);
        StatisticsReads.RequireWholeSite(ctx, site);
        var period = StatisticsReads.Period(ctx, op.Days ?? 28);
        var list = $"statistics.searches|{site.Id}|{op.Locale}|{op.Filter ?? "all"}";
        var after = await reads.Cursors.ReadAsync(op.Cursor, list, period, ct).ConfigureAwait(false);
        var limit = op.Limit ?? 50;
        var filter = op.Filter switch
        {
            "withoutResults" => StatisticsSearchFilter.WithoutResults,
            "fewClicks" => StatisticsSearchFilter.FewClicks,
            _ => StatisticsSearchFilter.All,
        };
        var least = reads.Options.MinTermSearches;
        var store = ctx.Session.Statistics;
        var rows = await store.GetSearchesAsync(new StatisticsSearchQuery(site.Id, period,
            filter == StatisticsSearchFilter.FewClicks ? Math.Max(least, FindingRules.FewClicks.Minimum) : least, limit + 1)
        { Locale = op.Locale, Filter = filter, After = after }, ct).ConfigureAwait(false);
        var page = rows.Take(limit).ToList();
        var (hidden, other) = await store.GetOtherSearchesAsync(site.Id, period, op.Locale, least, ct).ConfigureAwait(false);
        // A few more than are shown, since some may not be published any more.
        var clicks = page.Count == 0 ? [] : await store.GetClicksAsync(site.Id, period, [.. page.Select(s => (s.Locale, s.Term))], EntriesShown * 3, ct).ConfigureAwait(false);
        var entries = await StatisticsReads.EntriesAsync(ctx, site, clicks.Select(c => (c.Entry, c.Locale)), ct).ConfigureAwait(false);
        var opened = clicks.Where(c => entries.ContainsKey((c.Entry, c.Locale))).ToLookup(c => (c.Locale, c.Term), c => new StatisticsClicks(entries[(c.Entry, c.Locale)], c.Clicks));
        return new SiteSearches(site.Id, period.From, period.To,
            [.. page.Select(s => new SiteSearch(s.Term, s.Locale, s.Searches, s.Results, s.WithoutResults, s.Clicks, Math.Round(Math.Min(1, s.Clicks / (double)s.Searches), 4),
                [.. opened[(s.Locale, s.Term)].Take(EntriesShown)]))],
            new StatisticsSearchCount(hidden), new StatisticsSearchCount(other),
            rows.Count > limit ? await reads.Cursors.WriteAsync(list, period, new StatisticsAfter(page[^1].Searches, $"{page[^1].Locale}:{page[^1].Term}"), ct).ConfigureAwait(false) : null);
    }
}

internal sealed class GetMissingPagesHandler(StatisticsReads reads) : IOperationHandler<GetMissingPages, MissingPages>
{
    /// <summary>The most addresses a call looks up, however few of them it can show.</summary>
    private const int MostRead = 500;

    /// <summary>How many it looks up at once.</summary>
    private const int Together = 100;

    public async ValueTask<MissingPages> Handle(GetMissingPages op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        StatisticsReads.CheckLocale(site, op.Locale);
        StatisticsReads.RequireWholeSite(ctx, site);
        var period = StatisticsReads.Period(ctx, op.Days ?? 28);
        var bots = op.By == "bots";
        var list = $"statistics.missing|{site.Id}|{op.Locale}|{(bots ? "bots" : "people")}|{op.IncludeResolved == true}";
        var after = await reads.Cursors.ReadAsync(op.Cursor, list, period, ct).ConfigureAwait(false);
        var limit = op.Limit ?? 50;
        var store = ctx.Session.Statistics;
        // Where the path says its locale, no row has one: the path is asked below.
        var rows = await store.GetMissingAsync(new StatisticsMissingQuery(site.Id, period, bots ? new StatisticsBotFilter(null) : null, 1, MostRead + 1)
        { Locale = site.PathsNameLocale ? null : op.Locale, After = after }, ct).ConfigureAwait(false);
        var kept = new List<(StatisticsMissingTotal Row, bool Resolves)>();
        var read = 0;
        foreach (var chunk in rows.Take(MostRead).Chunk(Together))
        {
            bool Asked(StatisticsMissingTotal row) => op.Locale is not { } locale || !site.PathsNameLocale || site.LocaleOfPath(row.Path) == locale;
            var asks = chunk.Where(Asked).Select(r => (r.Locale, r.Path)).ToList();
            var resolves = asks.Zip(await reads.ResolveAsync(ctx, site, asks, ct).ConfigureAwait(false)).ToDictionary(a => a.First, a => a.Second);
            foreach (var row in chunk.TakeWhile(_ => kept.Count < limit))
            {
                read++;
                if (resolves.TryGetValue((row.Locale, row.Path), out var there) && (!there || op.IncludeResolved == true))
                {
                    kept.Add((row, there));
                }
            }
            if (kept.Count == limit)
            {
                break;
            }
        }
        var askedBy = !bots || kept.Count == 0 ? [] : await store.GetMissingBotsAsync(site.Id, period, [.. kept.Select(k => (k.Row.Locale, k.Row.Path))], ct).ConfigureAwait(false);
        var by = askedBy.ToLookup(b => (b.Locale, b.Path));
        return new MissingPages(site.Id, period.From, period.To,
            [.. kept.Select(k => new MissingAddress(k.Row.Path, k.Row.Locale.Length == 0 ? null : k.Row.Locale, k.Row.Requests,
                [.. by[(k.Row.Locale, k.Row.Path)].OrderByDescending(b => b.Requests).ThenBy(b => b.Bot, StringComparer.Ordinal).Select(b => new MissingAddressBot(b.Bot, reads.Bots.KindOf(b.Bot), b.Requests))],
                k.Resolves))],
            new StatisticsRequestCount(await store.GetOtherMissingAsync(site.Id, period, bots, ct).ConfigureAwait(false)),
            read < rows.Count ? await reads.Cursors.WriteAsync(list, period, new StatisticsAfter(rows[read - 1].Requests, $"{rows[read - 1].Locale}:{rows[read - 1].Path}"), ct).ConfigureAwait(false) : null);
    }
}

internal sealed class GetSiteReferrersHandler : IOperationHandler<GetSiteReferrers, SiteReferrers>
{
    private const int HostsShown = 100;

    public async ValueTask<SiteReferrers> Handle(GetSiteReferrers op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        StatisticsReads.RequireWholeSite(ctx, site);
        var period = StatisticsReads.Period(ctx, op.Days ?? 28);
        var rows = await ctx.Session.Statistics.GetReferrersAsync(site.Id, period, ct).ConfigureAwait(false);
        // What is past a day's cap is counted under no host, and is in the group of those nobody knows.
        var groups = rows.ToLookup(r => KnownReferrers.GroupOf(r.Host), r => r.Entrances);
        var hosts = rows.Where(r => r.Host.Length > 0 && r.Host != IStatisticsStore.Other).OrderByDescending(r => r.Entrances).ThenBy(r => r.Host, StringComparer.Ordinal).Take(HostsShown).ToList();
        var total = rows.Sum(r => r.Entrances);
        return new SiteReferrers(site.Id, period.From, period.To, total, [.. ReferrerGroups.All.Select(g => new ReferrerGroup(g, groups[g].Sum()))],
            [.. hosts.Select(h => new ReferrerHost(h.Host, KnownReferrers.GroupOf(h.Host), KnownReferrers.NameOf(h.Host), h.Entrances))],
            new StatisticsEntranceCount(total - groups[ReferrerGroups.Direct].Sum() - hosts.Sum(h => h.Entrances)));
    }
}

internal sealed class GetSiteBotsHandler(StatisticsReads reads) : IOperationHandler<GetSiteBots, SiteBots>
{
    public async ValueTask<SiteBots> Handle(GetSiteBots op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        StatisticsReads.RequireWholeSite(ctx, site);
        var period = StatisticsReads.Period(ctx, op.Days ?? 28);
        var before = StatisticsReads.Before(period);
        var store = ctx.Session.Statistics;
        var since = (await store.GetCollectedAsync(site.Id, ct).ConfigureAwait(false)).BotsSince;
        var days = await store.GetBotDaysAsync(site.Id, new StatisticsPeriod(before.From, period.To), ct).ConfigureAwait(false);
        var bots = days.GroupBy(d => d.Bot, StringComparer.Ordinal).Where(g => g.Any(d => d.Day >= period.From)).Select(g =>
        {
            var series = StatisticsReads.Series(period, g.Select(d => (d.Day, d.Fetches)));
            return new BotFetches(g.Key, series.Sum(), StatisticsReads.Change(series, g.Where(d => d.Day < period.From).Sum(d => d.Fetches), since, before), g.Max(d => d.Day));
        }).ToLookup(b => reads.Bots.KindOf(b.Bot));
        return new SiteBots(site.Id, period.From, period.To,
            [.. BotKinds.All.Select(k => new BotKind(k, bots[k].Sum(b => b.Fetches), [.. bots[k].OrderByDescending(b => b.Fetches).ThenBy(b => b.Bot, StringComparer.Ordinal)]))]);
    }
}

internal sealed class GetFindingsHandler(StatisticsReads reads, StatisticsFindings findings) : IOperationHandler<GetFindings, Findings>
{
    public async ValueTask<Findings> Handle(GetFindings op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        var period = StatisticsReads.Period(ctx, StatisticsFindings.Days);
        var items = await findings.ListAsync(ctx, site, period, op.Limit ?? StatisticsFindings.Most, ct).ConfigureAwait(false);
        var collected = await ctx.Session.Statistics.GetCollectedAsync(site.Id, ct).ConfigureAwait(false);
        return new Findings(site.Id, period.From, period.To, items, !StatisticsReads.WholeSite(ctx, site), await reads.CollectingAsync(ctx, site, collected, ct).ConfigureAwait(false));
    }
}

internal sealed class DismissFindingHandler(StatisticsFindings findings) : IOperationHandler<DismissFinding, DismissedFinding>
{
    public async ValueTask<DismissedFinding> Handle(DismissFinding op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        var store = ctx.Session.Statistics;
        await findings.RequireReachAsync(ctx, site, op.Finding, ct).ConfigureAwait(false);
        if (op.Undo == true)
        {
            await store.RemoveDismissalAsync(site.Id, op.Finding, ct).ConfigureAwait(false);
            return new DismissedFinding(site.Id, op.Finding, false, null, null);
        }
        var found = await findings.FindAsync(ctx, site, StatisticsReads.Period(ctx, StatisticsFindings.Days), op.Finding, ct).ConfigureAwait(false);
        // Put away already: it stays as it was, so a call sent twice doesn't move when it comes back.
        var standing = (await store.GetDismissalsAsync(site.Id, ct).ConfigureAwait(false)).FirstOrDefault(d => d.Finding == op.Finding);
        if (standing is null || !StatisticsFindings.Hides(standing, found.Count, ctx.Now))
        {
            standing = new StatisticsDismissal(op.Finding, found.Count, ctx.Now, ctx.Actor.ToRef());
            await store.SetDismissalAsync(site.Id, standing, ct).ConfigureAwait(false);
        }
        return new DismissedFinding(site.Id, op.Finding, true, standing.Count, standing.At.AddDays(StatisticsPruneJob.DismissalDays));
    }
}
