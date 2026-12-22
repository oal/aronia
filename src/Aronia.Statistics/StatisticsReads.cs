using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
internal sealed class StatisticsReads(StatisticsState state, StatisticsBots bots, ReadScopes scopes, QueryEngine engine)
{
    public StatisticsOptions Options => state.Options;

    public StatisticsBots Bots => bots;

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
        var on = await state.IsOnAsync(ct).ConfigureAwait(false);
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
    /// Whether an address leads somewhere now, as somebody who isn't signed in would find it: a page, a redirect, or a page
    /// that is there and not for them.
    /// </summary>
    public async ValueTask<bool> ResolvesAsync(OperationContext ctx, SiteDefinition site, string locale, string path, CancellationToken ct)
    {
        try
        {
            var named = site.PathsNameLocale ? null : locale.Length > 0 ? locale : site.DefaultLocale;
            var scope = await scopes.CreateAsync(new ReadRequest { Site = site.Id, Locale = named }, ct).ConfigureAwait(false);
            var found = await engine.ResolveAsync(scope, path, named, null as string, ctx.Now, ct).ConfigureAwait(false);
            return found.Problem is null or { Code: ProblemCode.Unauthenticated or ProblemCode.Refused };
        }
        catch (ProblemException ex) when (ex.Problem.Code is ProblemCode.Usage or ProblemCode.NotFound)
        {
            // An address no page can have.
            return false;
        }
    }

    /// <summary>
    /// Where a list goes on: the last row's count and key, bound to the operation, its input and the day it was read, since
    /// the counts of another day are in another order.
    /// </summary>
    internal static class Cursor
    {
        private const int CheckLength = 12;

        public static string Write(string list, StatisticsPeriod period, StatisticsAfter last)
        {
            var body = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{last.Count}\n{last.Key}"));
            return OperationExecutor.Base64Url([.. Check(list, period, body), .. body]);
        }

        public static StatisticsAfter? Read(string? cursor, string list, StatisticsPeriod period)
        {
            if (cursor is null)
            {
                return null;
            }
            byte[] bytes;
            try
            {
                var padded = cursor.Replace('-', '+').Replace('_', '/');
                bytes = Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
            }
            catch (FormatException)
            {
                throw Bad();
            }
            if (bytes.Length <= CheckLength || !Check(list, period, bytes.AsSpan(CheckLength)).AsSpan().SequenceEqual(bytes.AsSpan(0, CheckLength)))
            {
                throw Bad();
            }
            var body = Encoding.UTF8.GetString(bytes, CheckLength, bytes.Length - CheckLength);
            var end = body.IndexOf('\n', StringComparison.Ordinal);
            return end > 0 && long.TryParse(body.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? new StatisticsAfter(count, body[(end + 1)..]) : throw Bad();
        }

        private static byte[] Check(string list, StatisticsPeriod period, ReadOnlySpan<byte> body)
        {
            byte[] all = [.. Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{list}\n{period.From:yyyy-MM-dd}\n{period.To:yyyy-MM-dd}\n")), .. body];
            return SHA256.HashData(all)[..CheckLength];
        }

        private static ProblemException Bad() =>
            Fail.Usage(UsageReason.BadCursor, "The cursor isn't one this list gave out today.", "Send back the cursor of the previous page unchanged, with the same input; begin again on a new day.",
                [new ProblemError("/cursor", "badCursor", "not a cursor of this list")]);
    }
}
