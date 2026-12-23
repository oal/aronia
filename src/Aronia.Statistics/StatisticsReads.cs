using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Reading;
using Aronia.Storage;

namespace Aronia.Statistics;

/// <summary>What the module's operations share: the site and the days asked for, what an actor may see, entries as they are published, and cursors.</summary>
internal sealed class StatisticsReads(StatisticsState state, StatisticsBots bots, StatisticsCursors cursors, ReadScopes scopes, QueryEngine engine)
{
    public StatisticsOptions Options => state.Options;

    public StatisticsBots Bots => bots;

    public StatisticsCursors Cursors => cursors;

    /// <summary>The most pages a call goes through for a reader whose grant doesn't reach them all; a test makes it smaller.</summary>
    public int MostPagesRead { get; set; } = 2000;

    /// <summary>The site asked for, or the only one served.</summary>
    public static SiteDefinition SiteOf(OperationContext ctx, string? named)
    {
        if (named is null)
        {
            var served = ctx.Registry.ServedSites.Where(s => ctx.Actor.ReadsSite(s.Id)).ToList();
            return served.Count == 1 ? served[0]
                : throw Fail.Usage(UsageReason.BadInput, "Name the site: this host serves several.", $"The sites are: {string.Join(", ", served.Select(s => s.Id))}.",
                    [new ProblemError("/site", "badInput", "a site's id")]);
        }
        return (ctx.Actor.ReadsSite(named) ? ctx.Schema.FindSite(named) : null) ?? throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{named}'.",
            $"The sites are: {string.Join(", ", ctx.Schema.Sites.Where(s => ctx.Actor.ReadsSite(s.Id)).Select(s => s.Id))}.");
    }

    public static void CheckLocale(SiteDefinition site, string? locale)
    {
        if (locale is not null && !site.Locales.Contains(locale))
        {
            throw Fail.Usage(UsageReason.BadInput, $"The site '{site.Id}' has no locale '{locale}'.", $"Its locales are: {string.Join(", ", site.Locales)}.",
                [new ProblemError("/locale", "badInput", "not a locale of the site")]);
        }
    }

    /// <summary>Today and the days before it, in UTC.</summary>
    public static StatisticsPeriod Period(OperationContext ctx, int days)
    {
        var today = DateOnly.FromDateTime(ctx.Now.UtcDateTime);
        return new StatisticsPeriod(today.AddDays(1 - days), today);
    }

    public static bool WholeSite(OperationContext ctx, SiteDefinition site) => EntryReach.WholeSite(ctx, Permissions.StatisticsRead, site.Id);

    /// <summary>Refuses an actor whose grant doesn't reach the whole site: these numbers have no entry to judge it by.</summary>
    public static void RequireWholeSite(OperationContext ctx, SiteDefinition site)
    {
        if (!WholeSite(ctx, site))
        {
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"These numbers are for the whole site '{site.Id}', and the grant that gives '{Permissions.StatisticsRead}' is limited to a part of it.",
                "statistics.findings shows what there is to do in that part. For a site's numbers, ask for the permission without a limit, or limited to the site alone.");
        }
    }

    public async ValueTask<StatisticsCollecting> CollectingAsync(OperationContext ctx, SiteDefinition site, StatisticsCollected collected, CancellationToken ct)
    {
        var on = await state.IsOnAsync(ctx.Session, ct).ConfigureAwait(false);
        return new StatisticsCollecting(on, on ? null : state.Enabled ? "restored" : "disabled",
            new StatisticsPart(Options.People, collected.PeopleSince, collected.PeopleLast),
            new StatisticsPart(Options.Search, collected.SearchSince, collected.SearchLast),
            new StatisticsPart(Options.Bots, collected.BotsSince, collected.BotsLast));
    }

    /// <summary>A value for each day of a period.</summary>
    public static long[] Series(StatisticsPeriod period, IEnumerable<(DateOnly Day, long Count)> counts)
    {
        var series = new long[period.To.DayNumber - period.From.DayNumber + 1];
        foreach (var (day, count) in counts)
        {
            if (day >= period.From && day <= period.To)
            {
                series[day.DayNumber - period.From.DayNumber] += count;
            }
        }
        return series;
    }

    /// <summary>
    /// How much a day's average changed from the period before (docs/plans/statistics.md, Semantics): today is left out, since
    /// it has only begun; null when counting began within the period before, or it has nothing.
    /// </summary>
    public static double? Change(IReadOnlyList<long> series, long before, DateOnly? since, StatisticsPeriod previous)
    {
        return Change(series.Take(series.Count - 1).Sum(), series.Count, before, Compares(since, previous));
    }

    /// <summary>The same from a period's count without today's.</summary>
    public static double? Change(long whole, int days, long before, bool compares) =>
        before == 0 || !compares ? null : Math.Round((whole / (double)(days - 1) / (before / (double)days)) - 1, 4);

    /// <summary>Whether counting had begun when the period before did.</summary>
    public static bool Compares(DateOnly? since, StatisticsPeriod previous) => since <= previous.From;

    public static StatisticsPeriod Before(StatisticsPeriod period)
    {
        var days = period.To.DayNumber - period.From.DayNumber + 1;
        return new StatisticsPeriod(period.From.AddDays(-days), period.From.AddDays(-1));
    }

    /// <summary>Entries as they are published in a locale, by both; one that isn't is left out.</summary>
    public static async ValueTask<IReadOnlyDictionary<(Guid Entry, string Locale), StatisticsEntry>> EntriesAsync(OperationContext ctx, SiteDefinition site,
        IEnumerable<(Guid Entry, string Locale)> variants, CancellationToken ct)
    {
        var result = new Dictionary<(Guid, string), StatisticsEntry>();
        foreach (var locale in variants.Distinct().GroupBy(v => v.Locale, StringComparer.Ordinal))
        {
            var rows = await ctx.Content.GetReferencedAsync(site.Id, [locale.Key], [.. locale.Select(v => v.Entry)], [], ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (row.DocumentJson is not { } json)
                {
                    continue;
                }
                var sys = (JsonNode.Parse(json) as JsonObject)?["sys"] as JsonObject;
                var type = ctx.Schema.FindType(row.Type);
                // As everywhere for such an actor: no title that could be a person's name.
                var withheld = ctx.Actor.WithholdsPersonalData && (type is null || type.TitleFields.Any(type.IsPersonal));
                result[(row.Id, locale.Key)] = new StatisticsEntry(row.Id, row.Type, locale.Key, withheld ? null : (string?)sys?["title"], row.Url ?? (string?)sys?["url"]);
            }
        }
        return result;
    }

    /// <summary>
    /// Which of these addresses (a locale, empty where the path says it, and a path) lead somewhere now, as somebody who isn't signed
    /// in would find them: a page, a redirect, or a page that is there and not for them. They are looked up together; only what that
    /// can't decide is asked one at a time.
    /// </summary>
    public async ValueTask<IReadOnlyList<bool>> ResolveAsync(OperationContext ctx, SiteDefinition site, IReadOnlyList<(string Locale, string Path)> addresses, CancellationToken ct)
    {
        if (addresses.Count == 0)
        {
            return [];
        }
        IReadOnlyList<bool?> found;
        try
        {
            var scope = await scopes.CreateAsync(new ReadRequest { Site = site.Id }, ct).ConfigureAwait(false);
            found = await engine.LeadsSomewhereAsync(scope, [.. addresses.Select(a => (Named(site, a.Locale), StatisticsText.Written(a.Path)))], ctx.Now, ct).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Code is ProblemCode.NotFound)
        {
            // A site no longer served.
            return new bool[addresses.Count];
        }
        var result = new bool[addresses.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = found[i] ?? await ResolvesAsync(ctx, site, addresses[i].Locale, addresses[i].Path, ct).ConfigureAwait(false);
        }
        return result;
    }

    private static string? Named(SiteDefinition site, string locale) => site.PathsNameLocale ? null : locale.Length > 0 ? locale : site.DefaultLocale;

    /// <summary>The same for one address, by the read a front end makes for it: what <see cref="ResolveAsync"/> must agree with.</summary>
    internal async ValueTask<bool> ResolvesAsync(OperationContext ctx, SiteDefinition site, string locale, string path, CancellationToken ct)
    {
        try
        {
            var scope = await scopes.CreateAsync(new ReadRequest { Site = site.Id }, ct).ConfigureAwait(false);
            var found = await engine.ResolveAsync(scope, StatisticsText.Written(path), Named(site, locale), null as string, ctx.Now, ct).ConfigureAwait(false);
            return found.Problem is null or { Code: ProblemCode.Unauthenticated or ProblemCode.Refused };
        }
        catch (ProblemException ex) when (ex.Problem.Code is ProblemCode.Usage or ProblemCode.NotFound)
        {
            // An address no page can have.
            return false;
        }
    }
}
