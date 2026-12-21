using Aronia.Operations;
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
        var after = StatisticsReads.Cursor.Read(op.Cursor, list, period);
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
            rows.Count > limit ? StatisticsReads.Cursor.Write(list, period, new StatisticsAfter(page[^1].Searches, $"{page[^1].Locale}:{page[^1].Term}")) : null);
    }
}

internal sealed class GetMissingPagesHandler(StatisticsReads reads) : IOperationHandler<GetMissingPages, MissingPages>
{
    /// <summary>The most addresses a call looks up, however few of them it can show.</summary>
    private const int MostRead = 500;

    public async ValueTask<MissingPages> Handle(GetMissingPages op, OperationContext ctx, CancellationToken ct)
    {
        var site = StatisticsReads.SiteOf(ctx, op.Site);
        StatisticsReads.CheckLocale(site, op.Locale);
        StatisticsReads.RequireWholeSite(ctx, site);
        var period = StatisticsReads.Period(ctx, op.Days ?? 28);
        var bots = op.By == "bots";
        var list = $"statistics.missing|{site.Id}|{op.Locale}|{(bots ? "bots" : "people")}|{op.IncludeResolved == true}";
        var after = StatisticsReads.Cursor.Read(op.Cursor, list, period);
        var limit = op.Limit ?? 50;
        var store = ctx.Session.Statistics;
        var kept = new List<(StatisticsMissingTotal Row, bool Resolves)>();
        var read = 0;
        var more = true;
        while (more && kept.Count < limit && read < MostRead)
        {
            var wanted = Math.Min(100, MostRead - read);
            // Where the path says its locale, no row has one: the path is asked below.
            var rows = await store.GetMissingAsync(new StatisticsMissingQuery(site.Id, period, bots ? new StatisticsBotFilter(null) : null, 1, wanted)
            { Locale = site.PathsNameLocale ? null : op.Locale, After = after }, ct).ConfigureAwait(false);
            more = rows.Count == wanted;
            foreach (var row in rows)
            {
                if (kept.Count == limit)
                {
                    more = true;
                    break;
                }
                read++;
                after = new StatisticsAfter(row.Requests, $"{row.Locale}:{row.Path}");
                if (op.Locale is { } locale && site.PathsNameLocale && site.LocaleOfPath(row.Path) != locale)
                {
                    continue;
                }
                var resolves = await reads.ResolvesAsync(ctx, site, row.Locale, row.Path, ct).ConfigureAwait(false);
                if (!resolves || op.IncludeResolved == true)
                {
                    kept.Add((row, resolves));
                }
            }
        }
        var asked = !bots || kept.Count == 0 ? [] : await store.GetMissingBotsAsync(site.Id, period, [.. kept.Select(k => (k.Row.Locale, k.Row.Path))], ct).ConfigureAwait(false);
        var by = asked.ToLookup(b => (b.Locale, b.Path));
        return new MissingPages(site.Id, period.From, period.To,
            [.. kept.Select(k => new MissingAddress(k.Row.Path, k.Row.Locale.Length == 0 ? null : k.Row.Locale, k.Row.Requests,
                [.. by[(k.Row.Locale, k.Row.Path)].OrderByDescending(b => b.Requests).ThenBy(b => b.Bot, StringComparer.Ordinal).Select(b => new MissingAddressBot(b.Bot, reads.Bots.KindOf(b.Bot), b.Requests))],
                k.Resolves))],
            new StatisticsRequestCount(await store.GetOtherMissingAsync(site.Id, period, bots, ct).ConfigureAwait(false)),
            more && after is { } last ? StatisticsReads.Cursor.Write(list, period, last) : null);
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
