using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Statistics;

/// <summary>A kind of finding: how often what it is about must have happened, and how much it counts beside the others.</summary>
internal sealed record FindingRule(string Kind, string Unit, int Minimum, double Weight, bool OfSite);

/// <summary>The rules (docs/spec/10-platform.md#statistics).</summary>
internal static class FindingRules
{
    public static readonly FindingRule WithoutResults = new("searchWithoutResults", "searches", 3, 1, OfSite: true);
    public static readonly FindingRule FewClicks = new("searchFewClicks", "searches", 10, 1, OfSite: true);
    public static readonly FindingRule MissingPage = new("missingPage", "requests", 3, 1, OfSite: true);
    public static readonly FindingRule ChangedSinceAiSearch = new("changedSinceAiSearch", "fetches", 5, 0.5, OfSite: false);
    public static readonly FindingRule MissingForAi = new("missingForAi", "requests", 3, 0.5, OfSite: true);
    public static readonly FindingRule NotUpdated = new("notUpdated", "views", 50, 0.25, OfSite: false);

    public static readonly IReadOnlyList<FindingRule> All = [WithoutResults, FewClicks, MissingPage, ChangedSinceAiSearch, MissingForAi, NotUpdated];

    /// <summary>A count far over its minimum doesn't make a finding more worth doing without end.</summary>
    public const int CountsTo = 20;
}

/// <summary>What a site's last 28 days say is worth doing.</summary>
internal sealed class StatisticsFindings(StatisticsReads reads)
{
    /// <summary>The days findings are about, always.</summary>
    public const int Days = 28;

    /// <summary>The most findings in all.</summary>
    public const int Most = 20;

    private const int MostOfAKind = 8;

    /// <summary>The most rows a kind goes through for its findings: dismissed ones, addresses that lead somewhere now and entries out of reach are stepped over.</summary>
    private const int MostRead = 1000;

    /// <summary>How many missing addresses are looked up at once.</summary>
    private const int Together = 100;

    /// <summary>The pages under one parent a missing address is compared with.</summary>
    private const int Candidates = 200;

    /// <summary>Whether a dismissal still holds a finding back: until its count has doubled, or its time is out.</summary>
    public static bool Hides(StatisticsDismissal dismissal, long count, DateTimeOffset now) =>
        count < dismissal.Count * 2 && now < dismissal.At.AddDays(StatisticsPruneJob.DismissalDays);

    public async ValueTask<IReadOnlyList<Finding>> ListAsync(OperationContext ctx, SiteDefinition site, StatisticsPeriod period, int limit, CancellationToken ct)
    {
        var dismissed = (await ctx.Session.Statistics.GetDismissalsAsync(site.Id, ct).ConfigureAwait(false)).ToDictionary(d => d.Finding, StringComparer.Ordinal);
        bool Shown(Finding f) => !(dismissed.TryGetValue(f.Id, out var dismissal) && Hides(dismissal, f.Count, ctx.Now));
        var whole = StatisticsReads.WholeSite(ctx, site);
        var all = new List<(double Score, Finding Finding)>();
        foreach (var rule in FindingRules.All.Where(r => whole || !r.OfSite))
        {
            var minimum = MinimumOf(rule);
            foreach (var finding in await OfKindAsync(ctx, site, period, rule, null, Shown, ct).ConfigureAwait(false))
            {
                all.Add((rule.Weight * Math.Min(finding.Count / (double)minimum, FindingRules.CountsTo), finding));
            }
        }
        var items = all.OrderByDescending(f => f.Score).ThenBy(f => f.Finding.Id, StringComparer.Ordinal).Take(limit).Select(f => f.Finding).ToList();
        return await WithSuggestionsAsync(ctx, site, items, ct).ConfigureAwait(false);
    }

    /// <summary>One finding, dismissed or not, when it is one now.</summary>
    public async ValueTask<Finding> FindAsync(OperationContext ctx, SiteDefinition site, StatisticsPeriod period, string id, CancellationToken ct)
    {
        var (rule, locale, value) = Parse(id);
        return (await OfKindAsync(ctx, site, period, rule, (locale, value), static _ => true, ct).ConfigureAwait(false)).FirstOrDefault() ?? throw NotFound();
    }

    /// <summary>Refuses who couldn't be shown the finding: a site's needs the whole site, an entry's the entry.</summary>
    public async ValueTask RequireReachAsync(OperationContext ctx, SiteDefinition site, string id, CancellationToken ct)
    {
        var (rule, locale, value) = Parse(id);
        if (rule.OfSite)
        {
            StatisticsReads.RequireWholeSite(ctx, site);
            return;
        }
        var variant = new EntryVariant(Guid.ParseExact(value, "D"), locale);
        if (!(await EntryReach.WhereAsync(ctx, Permissions.StatisticsRead, [variant], ct).ConfigureAwait(false)).Contains(variant))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, $"The finding is about an entry where you don't have '{Permissions.StatisticsRead}'.",
                "Ask for a role that has it there. Don't try to reach the same result through another operation.");
        }
    }

    private int MinimumOf(FindingRule rule) => rule.Unit == "searches" ? Math.Max(rule.Minimum, reads.Options.MinTermSearches) : rule.Minimum;

    /// <summary><c>kind:locale:text</c>; the text may have more colons. Never repeated in a problem: it can be a stranger's.</summary>
    private static (FindingRule Rule, string Locale, string Value) Parse(string id)
    {
        var parts = id.Split(':', 3);
        var rule = parts.Length == 3 && parts[2].Length > 0 ? FindingRules.All.FirstOrDefault(r => r.Kind == parts[0]) : null;
        return rule is null || (!rule.OfSite && (parts[1].Length == 0 || !Guid.TryParseExact(parts[2], "D", out _))) || id.Any(char.IsControl) || !IsWhole(id)
            ? throw NotFound()
            : (rule, parts[1], parts[2]);
    }

    private static bool IsWhole(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsSurrogate(text[i]) && !(i + 1 < text.Length && char.IsSurrogatePair(text[i], text[++i])))
            {
                return false;
            }
        }
        return true;
    }

    private static ProblemException NotFound() => Fail.NotFound(NotFoundReason.Finding, "There is no such finding on the site now.", "statistics.findings lists those there are, with their ids.");

    private static string Id(FindingRule rule, string locale, string value) => $"{rule.Kind}:{locale}:{value}";

    /// <summary>A kind's findings, most worth doing first; or the one about <paramref name="one"/>.</summary>
    private ValueTask<List<Finding>> OfKindAsync(OperationContext ctx, SiteDefinition site, StatisticsPeriod period, FindingRule rule, (string Locale, string Value)? one,
        Func<Finding, bool> shown, CancellationToken ct) => rule.Kind switch
        {
            "searchWithoutResults" or "searchFewClicks" => SearchesAsync(ctx, site, period, rule, one, shown, ct),
            "missingPage" or "missingForAi" => MissingAsync(ctx, site, period, rule, one, shown, ct),
            _ => PagesAsync(ctx, site, period, rule, one, shown, ct),
        };

    private async ValueTask<List<Finding>> SearchesAsync(OperationContext ctx, SiteDefinition site, StatisticsPeriod period, FindingRule rule, (string Locale, string Value)? one,
        Func<Finding, bool> shown, CancellationToken ct)
    {
        var minimum = MinimumOf(rule);
        var query = new StatisticsSearchQuery(site.Id, period, minimum, 100)
        {
            Locale = one?.Locale, Term = one?.Value, CountedTo = (long)minimum * FindingRules.CountsTo,
            Filter = rule == FindingRules.WithoutResults ? StatisticsSearchFilter.WithoutResults : StatisticsSearchFilter.FewClicks,
        };
        return await WalkAsync(query.Limit, after => ctx.Session.Statistics.GetSearchesAsync(query with { After = after }, ct),
            s => new StatisticsAfter(Math.Min(s.Searches, query.CountedTo), $"{s.Locale}:{s.Term}"),
            rows => ValueTask.FromResult<IEnumerable<Finding>>(rows.Select(s => new Finding(Id(rule, s.Locale, s.Term), rule.Kind, s.Searches, rule.Unit, s.Locale)
            {
                Term = s.Term, Results = s.Results, Clicks = rule == FindingRules.FewClicks ? s.Clicks : null,
            }).Where(shown))).ConfigureAwait(false);
    }

    private async ValueTask<List<Finding>> MissingAsync(OperationContext ctx, SiteDefinition site, StatisticsPeriod period, FindingRule rule, (string Locale, string Value)? one,
        Func<Finding, bool> shown, CancellationToken ct)
    {
        var minimum = MinimumOf(rule);
        var forAi = rule == FindingRules.MissingForAi;
        var query = new StatisticsMissingQuery(site.Id, period, forAi ? new StatisticsBotFilter(reads.Bots.Of(BotKinds.Ai)) : null, minimum, MostRead)
        {
            Locale = one?.Locale, Paths = one is { } o ? [o.Value] : null, CountedTo = (long)minimum * FindingRules.CountsTo,
        };
        // The query's locale is the row's own, empty where the path says it.
        var rows = await ctx.Session.Statistics.GetMissingAsync(query, ct).ConfigureAwait(false);
        var found = new List<Finding>();
        foreach (var chunk in rows.Select(r => (Row: r, Finding: new Finding(Id(rule, r.Locale, r.Path), rule.Kind, r.Requests, rule.Unit, r.Locale.Length == 0 ? null : r.Locale) { Path = r.Path }))
            .Where(r => shown(r.Finding)).Chunk(Together))
        {
            // People asking for it says the same, and says it first.
            var people = !forAi ? [] : (await ctx.Session.Statistics.GetMissingAsync(new StatisticsMissingQuery(site.Id, period, null, FindingRules.MissingPage.Minimum, int.MaxValue)
            { Paths = [.. chunk.Select(r => r.Row.Path)] }, ct).ConfigureAwait(false)).Select(m => (m.Locale, m.Path)).ToHashSet();
            var asked = chunk.Where(r => !people.Contains((r.Row.Locale, r.Row.Path))).ToList();
            var resolves = await reads.ResolveAsync(ctx, site, [.. asked.Select(r => (r.Row.Locale, r.Row.Path))], ct).ConfigureAwait(false);
            found.AddRange(asked.Where((_, i) => !resolves[i]).Select(r => r.Finding).Take(MostOfAKind - found.Count));
            if (found.Count == MostOfAKind)
            {
                break;
            }
        }
        return found;
    }

    private async ValueTask<List<Finding>> PagesAsync(OperationContext ctx, SiteDefinition site, StatisticsPeriod period, FindingRule rule, (string Locale, string Value)? one,
        Func<Finding, bool> shown, CancellationToken ct)
    {
        var minimum = MinimumOf(rule);
        var changed = rule == FindingRules.ChangedSinceAiSearch;
        var query = new StatisticsPageQuery(site.Id, period, ctx.Now.AddDays(changed ? -7 : -365), minimum, 100)
        {
            FetchedBy = changed ? reads.Bots.Of(BotKinds.Ai) : null, Since = changed ? reads.Bots.Of([BotKinds.AiSearch]) : [],
            Page = one is { } o ? (Guid.ParseExact(o.Value, "D"), o.Locale) : null, CountedTo = (long)minimum * FindingRules.CountsTo,
        };
        return await WalkAsync(query.Limit, after => ctx.Session.Statistics.GetPagesAsync(query with { After = after }, ct),
            p => new StatisticsAfter(Math.Min(p.Count, query.CountedTo), $"{p.Locale}:{p.Entry}"),
            async rows =>
            {
                var reach = await EntryReach.WhereAsync(ctx, Permissions.StatisticsRead, [.. rows.Select(r => new EntryVariant(r.Entry, r.Locale))], ct).ConfigureAwait(false);
                var there = rows.Where(r => reach.Contains(new EntryVariant(r.Entry, r.Locale))).ToList();
                var entries = await StatisticsReads.EntriesAsync(ctx, site, there.Select(r => (r.Entry, r.Locale)), ct).ConfigureAwait(false);
                return there.Where(r => entries.ContainsKey((r.Entry, r.Locale))).Select(r => new Finding(Id(rule, r.Locale, r.Entry.ToString()), rule.Kind, r.Count, rule.Unit, r.Locale)
                {
                    Entry = entries[(r.Entry, r.Locale)], Published = r.Published,
                    LastAiSearchFetch = changed && r is { LastBot: { } bot, LastFetched: { } at } ? new StatisticsBotFetch(bot, at) : null,
                }).Where(shown);
            }).ConfigureAwait(false);
    }

    /// <summary>Goes through a kind's rows in order, a page at a time, until there are enough findings.</summary>
    private static async ValueTask<List<Finding>> WalkAsync<TRow>(int page, Func<StatisticsAfter?, ValueTask<IReadOnlyList<TRow>>> read, Func<TRow, StatisticsAfter> at,
        Func<IReadOnlyList<TRow>, ValueTask<IEnumerable<Finding>>> find)
    {
        var found = new List<Finding>();
        StatisticsAfter? after = null;
        for (var seen = 0; seen < MostRead && found.Count < MostOfAKind; seen += page)
        {
            var rows = await read(after).ConfigureAwait(false);
            found.AddRange(rows.Count == 0 ? [] : await find(rows).ConfigureAwait(false));
            if (rows.Count < page)
            {
                break;
            }
            after = at(rows[^1]);
        }
        return found.Count > MostOfAKind ? found[..MostOfAKind] : found;
    }

    /// <summary>
    /// The missing addresses with the page each probably meant: the only one whose address ends in the same segment, else the one
    /// under the same parent whose segment is closest, up to a third of its length away.
    /// </summary>
    private static async ValueTask<IReadOnlyList<Finding>> WithSuggestionsAsync(OperationContext ctx, SiteDefinition site, List<Finding> findings, CancellationToken ct)
    {
        var asked = findings.Where(f => f.Path is { Length: > 1 }).ToDictionary(f => f.Id, f => Split(f.Path!), StringComparer.Ordinal);
        if (asked.Count == 0)
        {
            return findings;
        }
        var addresses = await ctx.Session.Statistics.FindAddressesAsync(site.Id, [.. asked.Values.Select(a => a.Segment).Distinct()], [.. asked.Values.Select(a => a.Parent).Distinct()],
            Candidates, ct).ConfigureAwait(false);
        var byLocale = addresses.Where(a => a.Segment.Length > 0).GroupBy(a => a.Locale, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var row = new int[asked.Values.Max(a => a.Segment.Length) + 1];
        var closest = new Dictionary<string, StatisticsAddress>(StringComparer.Ordinal);
        foreach (var finding in findings.Where(f => asked.ContainsKey(f.Id)))
        {
            var (parent, segment) = asked[finding.Id];
            var locale = finding.Locale ?? site.LocaleOfPath(finding.Path!);
            if (!byLocale.TryGetValue(locale, out var ofLocale))
            {
                continue;
            }
            var same = ofLocale.Where(a => a.Segment == segment).ToList();
            var near = same.Count == 1 ? same[0]
                : ofLocale.Where(a => a.Parent == parent).Select(a => (Address: a, Distance: Distance(a.Segment, segment, segment.Length / 3, row)))
                    .Where(a => a.Distance <= segment.Length / 3).OrderBy(a => a.Distance).ThenBy(a => a.Address.Segment, StringComparer.Ordinal).Select(a => a.Address).FirstOrDefault();
            if (near is not null)
            {
                closest[finding.Id] = near;
            }
        }
        var entries = await StatisticsReads.EntriesAsync(ctx, site, closest.Values.Select(a => (a.Entry, a.Locale)), ct).ConfigureAwait(false);
        return [.. findings.Select(f => closest.TryGetValue(f.Id, out var a) && entries.TryGetValue((a.Entry, a.Locale), out var entry) ? f with { Suggestion = entry } : f)];
    }

    private static (string Parent, string Segment) Split(string path)
    {
        var slash = path.LastIndexOf('/');
        return (path[..(slash + 1)], path[(slash + 1)..]);
    }

    /// <summary>The edits between two segments, or more than <paramref name="most"/> when there are more.</summary>
    internal static int Distance(string a, string b, int most) => Distance(a, b, most, new int[b.Length + 1]);

    /// <summary>The same, reusing <paramref name="row"/>; its length must be at least <c>b.Length + 1</c>.</summary>
    private static int Distance(string a, string b, int most, int[] row)
    {
        if (Math.Abs(a.Length - b.Length) > most)
        {
            return most + 1;
        }
        for (var j = 0; j <= b.Length; j++)
        {
            row[j] = j;
        }
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1));
                corner = above;
            }
        }
        return row[b.Length];
    }
}
