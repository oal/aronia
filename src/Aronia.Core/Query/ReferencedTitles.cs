using System.Security.Cryptography;
using System.Text;
using Aronia.Content;

namespace Aronia.Query;

/// <summary>A target entry a document's searchable reference names, with the weight it was declared at.</summary>
public sealed record SearchReference(Guid Target, string Weight);

/// <summary>A target's published title, resolved for a referrer's site, locale and visibility, with its weight.</summary>
public sealed record ReferencedTitle(Guid Target, string Weight, string Title);

/// <summary>A published target document as storage reads it for referenced titles: its site, locale, type, who may read it and its title.</summary>
public sealed record PublishedTitleRow(Guid EntryId, string? SiteId, string Locale, string Type, string Visibility, string? Title);

/// <summary>
/// The titles of the entries a document's <c>[Searchable]</c> references lead to: the published title in the referrer's
/// reading chain, only when everyone who can read the referrer can read the target (docs/spec/10-platform.md#search).
/// Bounded per document: <see cref="TargetLimit"/> targets and <see cref="SearchTexts.ReferencedTitlesLimit"/>
/// characters, in document order.
/// </summary>
public static class ReferencedTitles
{
    /// <summary>How many referenced targets one document's search text may name, in document order.</summary>
    public const int TargetLimit = 1_000;

    /// <summary>
    /// The titles to index, in document order of each target's first reference, each target once at its highest weight.
    /// <paramref name="titles"/> holds every published document of the referenced entries (by entry id).
    /// </summary>
    public static IReadOnlyList<ReferencedTitle> Resolve(Guid entryId, IReadOnlyList<SearchReference> references, string? siteId, string locale, string visibility,
        SearchRules rules, IReadOnlyDictionary<Guid, IReadOnlyList<PublishedTitleRow>> titles)
    {
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(titles);
        if (references.Count == 0)
        {
            return [];
        }
        // One entry per target, in the order its first reference was read, at the highest weight any reference gave it.
        var wanted = new List<(Guid Target, string Weight)>();
        var index = new Dictionary<Guid, int>();
        foreach (var reference in references)
        {
            if (reference.Target == entryId)
            {
                continue;
            }
            if (index.TryGetValue(reference.Target, out var at))
            {
                if (string.CompareOrdinal(reference.Weight, wanted[at].Weight) < 0)
                {
                    wanted[at] = (reference.Target, reference.Weight);
                }
            }
            else
            {
                index[reference.Target] = wanted.Count;
                wanted.Add((reference.Target, reference.Weight));
            }
        }
        var chain = rules.ReadingChain(siteId, locale);
        var ownVisibility = VisibilityRule.Parse(visibility);
        var resolved = new List<ReferencedTitle>();
        var used = 0;
        foreach (var (target, weight) in wanted)
        {
            if (resolved.Count >= TargetLimit || used >= SearchTexts.ReferencedTitlesLimit)
            {
                break;
            }
            if (!titles.TryGetValue(target, out var documents) || documents.Count == 0)
            {
                continue;
            }
            PublishedTitleRow? chosen = null;
            foreach (var code in chain)
            {
                foreach (var document in documents)
                {
                    if (document.Locale != code || rules.IsAsset(document.Type))
                    {
                        continue;
                    }
                    // A shared referrer reaches only shared targets; a site's referrer, its own site's and shared ones.
                    if (siteId is null ? document.SiteId is not null : document.SiteId is not null && document.SiteId != siteId)
                    {
                        continue;
                    }
                    chosen = document;
                    break;
                }
                if (chosen is not null)
                {
                    break;
                }
            }
            if (chosen is null || !ownVisibility.Implies(VisibilityRule.Parse(chosen.Visibility)) || chosen.Title is not { Length: > 0 } title)
            {
                continue;
            }
            var remaining = SearchTexts.ReferencedTitlesLimit - used;
            var kept = SearchTexts.Truncate(title, remaining);
            if (kept.Length == 0)
            {
                break;
            }
            resolved.Add(new ReferencedTitle(target, weight, kept));
            used += SearchTexts.CodePoints(kept);
        }
        return resolved;
    }

    /// <summary>
    /// A hash of the resolved weights and titles, empty when there are none: what a search document keeps in
    /// <c>referenced_titles</c> so an unchanged referrer isn't written again.
    /// </summary>
    public static string Hash(IReadOnlyList<ReferencedTitle> titles)
    {
        ArgumentNullException.ThrowIfNull(titles);
        if (titles.Count == 0)
        {
            return "";
        }
        var builder = new StringBuilder();
        foreach (var title in titles)
        {
            builder.Append(title.Weight).Append(':').Append(title.Title.Length).Append(':').Append(title.Title).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>The published documents of some entries, grouped by entry id.</summary>
    public static Dictionary<Guid, IReadOnlyList<PublishedTitleRow>> ByEntry(IEnumerable<PublishedTitleRow> rows)
    {
        var grouped = new Dictionary<Guid, List<PublishedTitleRow>>();
        foreach (var row in rows)
        {
            if (!grouped.TryGetValue(row.EntryId, out var list))
            {
                grouped[row.EntryId] = list = [];
            }
            list.Add(row);
        }
        return grouped.ToDictionary(p => p.Key, p => (IReadOnlyList<PublishedTitleRow>)p.Value);
    }
}
