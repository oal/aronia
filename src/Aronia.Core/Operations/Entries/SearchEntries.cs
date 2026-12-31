using System.Text;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

[McpTool("search", Assistant = true, Title = "Search entries", Description = "Full-text search over entries as the shared drafts (or a changeset) have them, drafts and unpublished entries included: each match with its title, status and a snippet. Read one with get_entry.")]
[Operation("entries.search", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Full-text search over entries in a layer (the shared drafts, or a changeset), drafts and unpublished entries included. Entries whose title matches come before those that match only in their text, best match first in both. Each entry comes once, with its summary, the locale it matched in and a snippet. Draft documents are indexed by the search indexer, so a draft write shows up after its interval.")]
[HttpEndpoint("GET", "entries/search")]
[OperationExample("Search the shared drafts", """{ "q": "spring campaign" }""")]
[OperationExample("Articles in nb, in a changeset", """{ "q": "vår", "locale": "nb", "type": ["article"], "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Changeset, NotFoundReason.Site, UsageReason.UnknownType, UsageReason.BadInput, UsageReason.BadCursor)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SearchEntries : IOperation<EntrySearchResult>, IValidatableOperation
{
    public const int MaxQuery = 200;

    /// <summary>The words to find, as a web search reads them: quoted phrases, <c>or</c>, <c>-word</c>. Words that are all stop words in a language are looked for in titles there.</summary>
    public required string Q { get; init; }

    /// <summary>Only this locale's documents; every locale's when left out.</summary>
    public string? Locale { get; init; }

    /// <summary>Only entries of these content types (keys or aliases).</summary>
    public IReadOnlyList<string>? Type { get; init; }

    /// <summary>Only entries of this site (and shared entries).</summary>
    public string? Site { get; init; }

    /// <summary>The changeset whose view to search; the shared drafts' when left out.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>Matches per page: 1 to 50, default 20.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 50)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? Cursor { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (string.IsNullOrWhiteSpace(Q))
        {
            yield return new ProblemError("/q", "badInput", "words to search for");
        }
        else if (Q.Length > MaxQuery)
        {
            yield return new ProblemError("/q", "badInput", $"at most {MaxQuery} characters");
        }
        if (Limit is < 1 or > 50)
        {
            yield return new ProblemError("/limit", "badInput", "between 1 and 50");
        }
    }
}

/// <summary>A page of entries.search's matches, best first; <see cref="Next"/> continues it.</summary>
public sealed record EntrySearchResult(IReadOnlyList<EntrySearchHit> Items, string? Next);

/// <summary>
/// A match: the entry's summary in the view (in the locale it matched in), whether the document matched is the layer's
/// draft (<see cref="Drafted"/>) or the published one, whether its title alone matches (<see cref="InTitle"/>: these come first), its rank, and a snippet of its searchable text with the matches marked.
/// </summary>
public sealed record EntrySearchHit(EntrySummary Entry, string MatchedLocale, bool Drafted, bool InTitle, float Rank, SearchSnippet Snippet);

/// <summary>A snippet's text and where in it the matches are (character offsets, end exclusive).</summary>
public sealed record SearchSnippet(string Text, IReadOnlyList<SnippetMatch> Matches);

public sealed record SnippetMatch(int Start, int End);

/// <summary>
/// entries.search (docs/spec/06-api.md#searching-entries-and-the-authoring-tree). Drafts become searchable through the search indexer, which
/// keeps <c>draft_search_documents</c> beside <c>search_documents</c> from the same events; a search reads the layer's
/// drafted documents from the first and the rest from the second, so its cost is that of two GIN lookups per locale
/// (which grow with the matches), ranking cut at the newest 1 000 matches of each, plus the page.
/// </summary>
internal sealed class SearchEntriesHandler : IOperationHandler<SearchEntries, EntrySearchResult>
{
    public async ValueTask<EntrySearchResult> Handle(SearchEntries op, OperationContext ctx, CancellationToken ct)
    {
        var types = op.Type is { Count: > 0 } keys ? keys.Select(key => (ctx.Schema.FindTypeOrAlias(key)
            ?? throw Fail.Usage(UsageReason.UnknownType, $"There is no content type '{key}'.",
                $"The content types are: {string.Join(", ", ctx.Schema.Types.Where(t => t.CanBeEntry).Select(t => t.Key))}.")).Key).ToList() : null;
        if (op.Site is { } site && (ctx.Schema.FindSite(site) is null || !ctx.Actor.ReadsSite(site)))
        {
            throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{site}'.", $"The sites are: {ctx.SiteIds}.");
        }
        if (op.Locale is { } wanted && !ctx.Schema.AllLocales.Contains(wanted))
        {
            throw Fail.Usage(UsageReason.BadInput, $"No site has the locale '{wanted}'.", $"The locales are: {string.Join(", ", ctx.Schema.AllLocales)}.",
                [new ProblemError("/locale", "badInput", "not a locale of any site")]);
        }
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        var limit = op.Limit ?? 20;
        var query = new EntrySearchQuery(op.Q.Trim(), op.Changeset ?? ChangesetRules.SharedLayer, op.Locale is { } one ? [one] : [.. ctx.Schema.AllLocales], limit)
        {
            Types = types,
            SiteId = op.Site,
            ReadableSites = ctx.Actor.ReadableSites,
            After = DecodeCursor(op.Cursor),
            // What the snippets are cut from. The match itself is by the whole index (docs/spec/08-agents.md#personal-data).
            Fields = QueryEngine.SearchFields(ctx.Schema, personal: !ctx.Actor.WithholdsPersonalData),
        };
        var rows = await ctx.Content.SearchEntriesAsync(query, ct).ConfigureAwait(false);
        var page = rows.Take(limit).ToList();
        var ids = page.Select(r => r.EntryId).ToList();
        var inputs = await EntryLoader.SummaryInputsAsync(ctx, ids, ct).ConfigureAwait(false);
        var addresses = (await ctx.Content.GetPageAddressesAsync(op.Changeset ?? ChangesetRules.SharedLayer, ids, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var items = new List<EntrySearchHit>();
        foreach (var row in page)
        {
            if (!inputs.TryGetValue(row.EntryId, out var input))
            {
                continue;
            }
            var (loaded, shared) = FindEntriesHandler.LoadForSummary(ctx, input, op.Changeset);
            var summary = FindEntriesHandler.Summarize(ctx, loaded, FindEntriesHandler.LocaleFor(ctx, loaded, row.Locale), addresses[row.EntryId]) with
            {
                Layer = shared ? FindEntriesHandler.SharedLayerName : null,
            };
            var snippet = SearchSnippets.ToJson(row.Snippet);
            items.Add(new EntrySearchHit(summary, row.Locale, row.Drafted, row.InTitle, float.Parse(row.Rank, System.Globalization.CultureInfo.InvariantCulture),
                new SearchSnippet((string)snippet["text"]!, [.. snippet["matches"]!.AsArray().Select(m => new SnippetMatch((int)m!["start"]!, (int)m["end"]!))])));
        }
        var next = rows.Count > limit ? EncodeCursor(page[^1]) : null;
        return new EntrySearchResult(items, next);
    }

    private static string EncodeCursor(EntrySearchRow row) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"s|{(row.InTitle ? 1 : 0)}|{row.Rank}|{row.EntryId:N}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (bool InTitle, string Rank, Guid Id)? DecodeCursor(string? cursor)
    {
        if (cursor is null)
        {
            return null;
        }
        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='))).Split('|');
            return parts.Length == 4 && parts[0] == "s" && parts[1] is "0" or "1" && float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
                ? (parts[1] == "1", parts[2], Guid.ParseExact(parts[3], "N"))
                : throw new FormatException("not a search cursor");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw Fail.Usage(UsageReason.BadCursor, "'cursor' isn't a cursor entries.search gave out.", "Pass the 'next' of the previous page, unchanged, with the same query.",
                [new ProblemError("/cursor", "badCursor", "not a cursor from entries.search")]);
        }
    }
}
