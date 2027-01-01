using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// Full-text search: FTS5 finds the search documents with the words asked for, and the newest of them are ranked here, by
/// their own words (<see cref="SearchTerms"/>).
/// </summary>
internal static class SearchSql
{
    /// <summary>The most matches a search ranks (docs/spec/06-api.md#preview-stacks-batch-and-search), the newest: a word most documents have costs no more to rank.</summary>
    public const int MaxCandidates = SearchQuery.MaxRanked;

    /// <summary>Test seam: runs after a stack search's batch of drafted documents is read and ranked.</summary>
    internal static Action? AfterDraftBatch { get; set; }

    private static string Config(SqliteDb db, string locale) =>
        db.List("SELECT fts_config FROM locales WHERE code = $1", r => r.GetString(0), Sql.Text(locale)).FirstOrDefault() ?? SearchText.Simple;

    /// <summary>The same for several locales, in one statement.</summary>
    private static Dictionary<string, string> Configs(SqliteDb db, IReadOnlyCollection<string> locales)
    {
        var configs = locales.Distinct(StringComparer.Ordinal).ToDictionary(l => l, _ => SearchText.Simple, StringComparer.Ordinal);
        foreach (var (code, config) in db.List("SELECT code, fts_config FROM locales WHERE code IN (SELECT value FROM json_each($1))", r => (r.GetString(0), r.GetString(1)),
            Sql.TextArray(configs.Keys)))
        {
            configs[code] = config;
        }
        return configs;
    }

    private sealed record Hit(Guid Entry, string? Site, string Locale, bool Drafted, float Rank)
    {
        /// <summary>Whether the document's title alone matches (entries.search).</summary>
        public bool InTitle { get; init; }
    }

    /// <summary>The parameters of a statement, in the order they are named.</summary>
    private sealed class Parameters
    {
        private readonly List<SqliteParameter> _all = [];

        public List<SqliteParameter> All => _all;

        public string Add(SqliteParameter parameter)
        {
            _all.Add(parameter);
            return Sql.ParameterName(_all.Count);
        }

        public SqliteParameter[] ToArray() => [.. _all];
    }

    // --- The Query API's search

    public static DocumentPage Page(SqliteDb db, SearchQuery query)
    {
        var config = Config(db, query.Locale);
        var terms = new SearchTerms(config, query.Prefix is { } prefix ? prefix.Head : query.Text, query.Prefix?.Word);
        if (terms.IsEmpty)
        {
            return new DocumentPage([], query.Count ? 0 : null);
        }
        var hits = Published(db, query, terms);
        if (query.Source is StackSource)
        {
            hits.AddRange(Drafted(db, query, terms, config));
        }
        // The newest 1,000 are ranked; a counted search reads one more to tell exactly 1,000 from more.
        hits = [.. hits.OrderByDescending(h => h.Entry)];
        var moreThan = query.Count && hits.Count > MaxCandidates;
        if (hits.Count > MaxCandidates)
        {
            hits.RemoveRange(MaxCandidates, hits.Count - MaxCandidates);
        }
        long? total = query.Count ? hits.Count : null;
        var after = query.After is { } position ? (position.Values[0] ?? "0", position.EntryId) : ((string, Guid)?)null;
        var documents = PreviewStack.Documents(query.Source);
        var cut = query.Cut;
        var pageHits = Best(hits, after).Skip(query.Offset).Take(query.Limit + 1).ToList();
        if (pageHits.Count == 0)
        {
            return new DocumentPage([], total) { MoreThanTotal = moreThan };
        }
        string?[] Key(int index) => [Sql.Id(pageHits[index].Entry), pageHits[index].Locale, pageHits[index].Site];
        var parameters = new Parameters();
        var keys = parameters.Add(Sql.TextRows(Enumerable.Range(0, pageHits.Count).Select(Key)));
        // The hit past the page only says there is another: it needs no document, nor a snippet.
        var shown = Math.Min(pageHits.Count, query.Limit);
        var shownParameter = parameters.Add(Sql.Int(shown));
        var document = DocumentCutSql.Expression("d", "d.type", cut, p => parameters.Add(p));
        var found = new Dictionary<long, DocumentHit>();
        foreach (var (key, hit) in db.List(
            $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, CASE WHEN k.key < {shownParameter} THEN {document} END, k.key
            FROM json_each({keys}) k
            CROSS JOIN {documents} d ON d.entry_id = k.value ->> 0 AND d.locale = k.value ->> 1 AND d.site_id IS (k.value ->> 2)
            ORDER BY k.key
            """, r => (Key: r.GetInt64(6), Hit: SqliteQueryStore.MapHit(r)), parameters.ToArray()))
        {
            found.TryAdd(key, hit);
        }
        var ranked = new DocumentHit[pageHits.Count];
        for (var i = 0; i < pageHits.Count; i++)
        {
            ranked[i] = found[i] with { SortValues = [RankText(pageHits[i].Rank)] };
        }
        if (!query.Snippet)
        {
            return new DocumentPage(ranked, total) { MoreThanTotal = moreThan };
        }
        var stamp = SearchSections.Stamp(query.Fields);
        var sources = new SnippetSource?[shown];
        var keptIndexes = new List<int>();
        for (var i = 0; i < shown; i++)
        {
            if (!pageHits[i].Drafted)
            {
                keptIndexes.Add(i);
            }
        }
        if (keptIndexes.Count > 0)
        {
            foreach (var (key, source) in db.List(
                """
                SELECT k.key, s.snippet_text, s.snippet_outline
                FROM json_each($1) k
                CROSS JOIN search_documents s ON s.entry_id = k.value ->> 0 AND s.locale = k.value ->> 1 AND coalesce(s.site_id, '') = coalesce(k.value ->> 2, '')
                CROSS JOIN published_documents d ON coalesce(d.site_id, '') = coalesce(s.site_id, '') AND d.entry_id = s.entry_id AND d.locale = s.locale AND d.etag = s.snippet_etag
                WHERE s.snippet_fields = $2
                ORDER BY k.key
                """, r => (Key: (int)r.GetInt64(0), Source: SnippetSource.Stored(r.GetString(1), r.GetString(2))),
                Sql.TextRows(keptIndexes.Select(Key)), Sql.Text(stamp)))
            {
                sources[keptIndexes[key]] ??= source;
            }
        }
        var fallbackIndexes = new List<int>();
        for (var i = 0; i < shown; i++)
        {
            if (sources[i] is null)
            {
                fallbackIndexes.Add(i);
            }
        }
        if (fallbackIndexes.Count > 0)
        {
            Dictionary<int, string>? raw = null;
            if (cut is not null)
            {
                raw = [];
                foreach (var (key, doc) in db.List(
                    $"""
                    SELECT k.key, d.doc
                    FROM json_each($1) k
                    CROSS JOIN {documents} d ON d.entry_id = k.value ->> 0 AND d.locale = k.value ->> 1 AND d.site_id IS (k.value ->> 2)
                    ORDER BY k.key
                    """, r => (Key: (int)r.GetInt64(0), Doc: r.GetString(1)), Sql.TextRows(fallbackIndexes.Select(Key))))
                {
                    raw.TryAdd(key, doc);
                }
            }
            for (var i = 0; i < fallbackIndexes.Count; i++)
            {
                var index = fallbackIndexes[i];
                var hit = ranked[index];
                sources[index] = SearchSections.SourceOf(cut is null ? hit.DocumentJson : raw![i], query.Fields, hit.Type);
            }
        }
        for (var i = 0; i < shown; i++)
        {
            var source = sources[i]!;
            ranked[i] = ranked[i] with { Snippet = terms.Excerpt(source.Text, 30, 12), SnippetSource = source };
        }
        return new DocumentPage(ranked, total) { MoreThanTotal = moreThan };
    }

    /// <summary>The published documents found, with their rank: those the source reads as they are published.</summary>
    private static List<Hit> Published(SqliteDb db, SearchQuery query, SearchTerms terms)
    {
        var p = new Parameters();
        var where = query.Where is null ? "" : " AND " + QuerySql.CompileWhere(db, query.Where, query.Source, query.SiteId, p.All);
        return db.List(
            $"""
            SELECT s.entry_id, s.site_id, s.locale, s.tsv, {(query.Prefix is null ? "NULL" : "s.words")}
            FROM {Newest(db, terms, p, $"s.locale = {p.Add(Sql.Text(query.Locale))} AND (s.site_id = {p.Add(Sql.Text(query.SiteId))} OR s.site_id IS NULL)")} m
            CROSS JOIN search_documents s ON s.id = m.id
            CROSS JOIN published_documents d ON coalesce(d.site_id, '') = coalesce(s.site_id, '') AND d.entry_id = s.entry_id AND d.locale = s.locale
            WHERE {Readable(query, p)}{where}{(query.Source is StackSource ? " AND " + PreviewStack.Untouched : "")}
            LIMIT {(query.Count ? MaxCandidates + 1 : MaxCandidates)}
            """,
            r =>
            {
                var (entry, site, locale) = (r.GetGuid(0), r.GetText(1), r.GetString(2));
                var vector = r.GetUtf8(3);
                var written = r.IsDBNull(4) ? vector : r.GetUtf8(4);
                return new Hit(entry, site, locale, false, terms.Rank(vector, written) ?? 0);
            }, p.ToArray());
    }

    /// <summary>
    /// How many stack documents are read and ranked in one batch. It stays this size until the cap is reached: a batch
    /// shrunk to the places left would read one document per query near the cap.
    /// </summary>
    internal const int DraftBatch = 1000;

    /// <summary>
    /// A stack's own documents, read as they are now, newest first in batches until the newest <see cref="MaxCandidates"/>
    /// matching documents are found (one more for a counted search), so a stack with many drafts costs no more to rank
    /// than the cap. Only the reader's visibility and the query's type and <c>where</c> admit a row before it is read.
    /// </summary>
    private static List<Hit> Drafted(SqliteDb db, SearchQuery query, SearchTerms terms, string config)
    {
        var cap = query.Count ? MaxCandidates + 1 : MaxCandidates;
        var hits = new List<Hit>();
        Guid? afterEntry = null;
        string? afterSite = null;
        while (hits.Count < cap)
        {
            var p = new Parameters();
            var where = query.Where is null ? "" : " AND " + QuerySql.CompileWhere(db, query.Where, query.Source, query.SiteId, p.All);
            var keyset = afterEntry is { } entry
                ? $" AND (d.entry_id < {p.Add(Sql.Uuid(entry))} OR (d.entry_id = {p.Add(Sql.Uuid(entry))} AND coalesce(d.site_id, '') < {p.Add(Sql.Text(afterSite ?? ""))}))"
                : "";
            const int limit = DraftBatch;
            var read = db.List(
                $"""
                SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, d.head -> 'sys' ->> 'title', d.doc FROM stack_own_documents d
                WHERE d.locale = {p.Add(Sql.Text(query.Locale))} AND (d.site_id = {p.Add(Sql.Text(query.SiteId))} OR d.site_id IS NULL) AND {Readable(query, p)}{where}{keyset}
                ORDER BY d.entry_id DESC, coalesce(d.site_id, '') DESC
                LIMIT {p.Add(Sql.Int(limit))}
                """, r => (Entry: r.GetGuid(0), Site: r.GetText(1), Locale: r.GetString(2), Type: r.GetString(3), Visibility: r.GetString(4), Title: r.GetText(5), Document: r.GetBytes(6)), p.ToArray());
            if (read.Count == 0)
            {
                break;
            }
            var last = read[^1];
            afterEntry = last.Entry;
            afterSite = last.Site ?? "";
            var parsed = new List<(Guid Entry, string? Site, string Locale, string Type, string Visibility, SearchWeightedText Weighted, IReadOnlyList<SearchReference> References)>();
            var targets = new HashSet<Guid>();
            foreach (var row in read)
            {
                var weighted = SearchTexts.Title(row.Title);
                IReadOnlyList<SearchReference> references = [];
                try
                {
                    using var document = JsonDocument.Parse(row.Document, SearchSections.Stored);
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        (weighted, references) = SearchTexts.CollectWeightedWithReferences(document.RootElement, query.Fields, row.Type);
                    }
                }
                catch (JsonException)
                {
                    // Too deep for the reader: still found by its title (from the head), as the indexer does.
                }
                foreach (var reference in references)
                {
                    targets.Add(reference.Target);
                }
                parsed.Add((row.Entry, row.Site, row.Locale, row.Type, row.Visibility, weighted, references));
            }
            var titles = PublishedTitles(db, targets);
            foreach (var row in parsed)
            {
                var resolved = ReferencedTitles.Resolve(row.Entry, row.References, row.Site, row.Locale, row.Visibility, query.Fields, titles);
                var (vector, words) = Vectors(SearchTexts.WithReferencedTitles(row.Weighted, resolved), config);
                if (terms.Rank(vector, words) is { } rank)
                {
                    hits.Add(new Hit(row.Entry, row.Site, row.Locale, true, rank));
                }
            }
            AfterDraftBatch?.Invoke();
            if (read.Count < DraftBatch)
            {
                break;
            }
        }
        return hits;
    }

    /// <summary>That a document (<c>d</c>) is of a type asked for, and one the reader is admitted to.</summary>
    private static string Readable(SearchQuery query, Parameters p) =>
        "true"
        + (query.Types is { Count: > 0 } types ? $" AND d.type IN (SELECT value FROM json_each({p.Add(Sql.TextArray(types))}))" : "")
        + (query.Visibility is { } seen ? $" AND visibility_admits(d.visibility, {p.Add(Sql.TextArray(seen))})" : "");

    /// <summary>
    /// The ids of the search documents (<c>s</c>) that match and meet a condition, the newest entry's first (ids are UUIDv7). The
    /// limit is no limit: with it SQLite keeps the order, so that a statement reading on from here stops when it has enough. Many
    /// matches are met walking a locale's documents from the newest, since sorting them would read every one; a few are looked up by
    /// the ids that telling many from a few has read, so the index is asked once.
    /// With <paramref name="titles"/>, those whose title matches.
    /// </summary>
    private static string Newest(SqliteDb db, SearchTerms terms, Parameters p, string condition, bool drafts = false, bool titles = false, bool titleOnly = false)
    {
        var (table, index) = drafts ? ("draft_search_documents", "draft_search_index") : ("search_documents", "search_index");
        // A title can match and its text not: "rain -hood" with a hood in the text. With titles alone, an exclusion
        // applies to the title too, never the text.
        string Match(Parameters to) => string.Join(" AND ", new[]
        {
            titles ? terms.Where("s.id", drafts ? "draft_search_title_index" : "search_title_index", text => to.Add(Sql.Text(text)), "title") : null,
            titles && (titleOnly || !terms.Excludes) ? null : terms.Where("s.id", index, text => to.Add(Sql.Text(text))),
        }.OfType<string>());
        var (match, newest) = ("", "");
        if (!drafts)
        {
            var asked = new Parameters();
            var ids = db.List($"SELECT s.id FROM {table} s WHERE {Match(asked)} LIMIT {MaxCandidates + 1}", r => r.GetInt64(0), asked.ToArray());
            if (ids.Count <= MaxCandidates)
            {
                match = $"s.id IN (SELECT value FROM json_each({p.Add(Sql.Text($"[{string.Join(',', ids)}]"))}))";
            }
            else
            {
                newest = " INDEXED BY search_documents_newest";
            }
        }
        if (match.Length == 0)
        {
            match = Match(p);
        }
        return $"(SELECT s.id FROM {table} s{newest} WHERE {match} AND {condition} ORDER BY s.entry_id DESC LIMIT -1)";
    }

    /// <summary>Best rank first, then by id; after the last hit of the page before.</summary>
    private static IEnumerable<Hit> Best(IEnumerable<Hit> hits, (string Rank, Guid Id)? after)
    {
        // Guids compare as their text does.
        if (after is { } last)
        {
            var rank = float.Parse(last.Rank, CultureInfo.InvariantCulture);
            hits = hits.Where(h => h.Rank < rank || (h.Rank == rank && h.Entry.CompareTo(last.Id) > 0));
        }
        return hits.OrderByDescending(h => h.Rank).ThenBy(h => h.Entry);
    }

    private static string RankText(float rank) => rank.ToString("R", CultureInfo.InvariantCulture);

    // --- entries.search

    /// <summary>
    /// The search documents (<c>s</c>) a layer (<c>$layer</c>) reads: its drafted documents through theirs, the rest through the
    /// published ones, and in a changeset's view the shared drafts it reads. <c>Of</c> is the layer the draft documents are of.
    /// </summary>
    private static IEnumerable<(bool Drafted, string From, string Where, string? Of)> Sides(string layer)
    {
        const string draft = """
             CROSS JOIN draft_documents dd ON dd.layer_id = s.layer_id AND coalesce(dd.site_id, '') = coalesce(s.site_id, '') AND dd.entry_id = s.entry_id
                AND dd.locale = s.locale AND NOT dd.tombstone
            """;
        yield return (false, "", """
            NOT EXISTS (SELECT 1 FROM draft_documents dd WHERE dd.layer_id = $layer AND coalesce(dd.site_id, '') = coalesce(s.site_id, '') AND dd.entry_id = s.entry_id
                        AND dd.locale = s.locale)
            """, null);
        yield return (true, draft, "$layer = s.layer_id", layer);
        if (Sql.Id(StackSource.SharedLayer) is var shared && layer != shared)
        {
            // An entry the changeset holds no draft of and that was never published reads from its shared draft.
            yield return (true, draft, """
                NOT EXISTS (SELECT 1 FROM drafts x WHERE x.entry_id = s.entry_id AND x.changeset_id = $layer)
                AND NOT EXISTS (SELECT 1 FROM changes xc WHERE xc.entry_id = s.entry_id AND xc.changeset_id = $layer AND xc.kind IN ('delete', 'unpublish'))
                AND EXISTS (SELECT 1 FROM parts pi WHERE pi.entry_id = s.entry_id AND pi.locale = '' AND pi.first_published_at IS NULL)
                """, shared);
        }
    }

    /// <summary>
    /// A statement for the entries entries.search finds for <see cref="EntryFindQuery.Words"/> in the layer, all of them: entries.find's
    /// own filters and sort choose among them. Null when nothing is asked for in any locale (only stop words or punctuation).
    /// </summary>
    public static string? Worded(SqliteDb db, EntryFindQuery query, Func<SqliteParameter, string> param)
    {
        if (query.Words is not { } words)
        {
            return null;
        }
        var layerId = Sql.Id(query.Changeset ?? StackSource.SharedLayer);
        var layer = param(Sql.Text(layerId));
        var only = (query.Types is { } types ? $" AND s.type IN (SELECT value FROM json_each({param(Sql.TextArray(types))}))" : "")
            + (query.ReadableSites is { } sites ? $" AND (s.site_id IS NULL OR s.site_id IN (SELECT value FROM json_each({param(Sql.TextArray(sites))})))" : "");
        var found = new List<string>();
        var configs = Configs(db, words.Locales);
        foreach (var locale in words.Locales)
        {
            var terms = new SearchTerms(configs[locale], words.Text);
            if (terms.IsEmpty)
            {
                continue;
            }
            var code = param(Sql.Text(locale));
            foreach (var (drafted, from, where, of) in Sides(layerId))
            {
                var (table, index) = drafted ? ("draft_search_documents", "draft_search_index") : ("search_documents", "search_index");
                found.Add($"""
                    SELECT s.entry_id FROM {table} s{from}
                    WHERE {terms.Where("s.id", index, text => param(Sql.Text(text)))} AND s.locale = {code}{(of is null ? "" : $" AND s.layer_id = {param(Sql.Text(of))}")}{only}
                      AND {where.Replace("$layer", layer, StringComparison.Ordinal)}
                    """);
            }
        }
        return found.Count == 0 ? null : string.Join("\nUNION\n", found);
    }

    public static IReadOnlyList<EntrySearchRow> Entries(SqliteDb db, EntrySearchQuery query)
    {
        var layer = Sql.Id(query.Layer);
        var configs = Configs(db, query.Locales);
        var terms = new Dictionary<string, SearchTerms>(StringComparer.Ordinal);
        var hits = new List<Hit>();
        foreach (var locale in query.Locales)
        {
            var config = configs[locale];
            var asked = terms[locale] = new SearchTerms(config, query.Text);
            var written = false;
            if (asked.IsEmpty)
            {
                // A query of only stop words in this locale is looked up as written in the title alone. One that asks
                // only for words not to have finds nothing.
                var stop = new SearchTerms(config, query.Text, stopWords: true);
                if (stop.IsEmpty || !stop.HasWords)
                {
                    continue;
                }
                asked = stop;
                written = true;
            }
            List<Hit> Read(bool titles, bool drafted, string from, string where, string? of)
            {
                var p = new Parameters();
                var table = drafted ? "draft_search_documents" : "search_documents";
                var condition = $"s.locale = {p.Add(Sql.Text(locale))}"
                    + (of is null ? "" : $" AND s.layer_id = {p.Add(Sql.Text(of))}")
                    + (query.SiteId is { } site ? $" AND (s.site_id = {p.Add(Sql.Text(site))} OR s.site_id IS NULL)" : "")
                    + (query.ReadableSites is { } sites ? $" AND (s.site_id IS NULL OR s.site_id IN (SELECT value FROM json_each({p.Add(Sql.TextArray(sites))})))" : "")
                    + (query.Types is { Count: > 0 } types ? $" AND s.type IN (SELECT value FROM json_each({p.Add(Sql.TextArray(types))}))" : "");
                return db.List(
                    $"""
                    SELECT s.entry_id, s.site_id, s.locale, s.tsv, s.title FROM {Newest(db, asked, p, condition, drafted, titles, written)} m CROSS JOIN {table} s ON s.id = m.id{from}
                    WHERE {where.Replace("$layer", p.Add(Sql.Text(layer)), StringComparison.Ordinal)} LIMIT {MaxCandidates}
                    """,
                    r =>
                    {
                        var (entry, site, locale) = (r.GetGuid(0), r.GetText(1), r.GetString(2));
                        if (written)
                        {
                            var rank = r.IsDBNull(4) ? 0 : asked.TitleRank(r.GetUtf8(4)) ?? 0;
                            return new Hit(entry, site, locale, drafted, rank) { InTitle = true };
                        }
                        var normal = asked.Rank(r.GetUtf8(3)) ?? 0;
                        var inTitle = !r.IsDBNull(4) && asked.Rank(r.GetUtf8(4)) is not null;
                        return new Hit(entry, site, locale, drafted, normal) { InTitle = inTitle };
                    }, p.ToArray());
            }
            // The newest matches, and the newest titles that match, whatever their age. The titles are only looked up when the
            // matches were cut and not all of them were titles: otherwise they are among them. A written-only search reads
            // titles alone.
            IEnumerable<Hit> Side(bool drafted, string from, string where, string? of = null)
            {
                if (written)
                {
                    return Read(true, drafted, from, where, of);
                }
                var found = Read(false, drafted, from, where, of);
                return found.Count < MaxCandidates || found.TrueForAll(h => h.InTitle) ? found : found.Concat(Read(true, drafted, from, where, of));
            }
            foreach (var (drafted, from, where, of) in Sides(layer))
            {
                hits.AddRange(Side(drafted, from, where, of));
            }
        }
        // The best document of each live entry; a snippet only for the page's, from the document matched.
        var best = hits.GroupBy(h => h.Entry).Select(g => g.OrderByDescending(h => h.InTitle).ThenByDescending(h => h.Rank).ThenByDescending(h => h.Drafted).ThenBy(h => h.Locale, StringComparer.Ordinal).First());
        var ordered = TitlesFirst(best.ToList(), query.After).ToList();
        var rows = new List<EntrySearchRow>();
        var stamp = SearchSections.Stamp(query.Fields);
        // As many as the page still needs at a time: once as a rule, again when some of them aren't live. The row past the page only
        // says there is another: it needs no snippet.
        for (var next = 0; next < ordered.Count && rows.Count <= query.Limit;)
        {
            var asked = ordered.GetRange(next, Math.Min(query.Limit + 1 - rows.Count, ordered.Count - next));
            next += asked.Count;
            var shown = query.Limit - rows.Count;
            var live = Live(db, asked, layer, stamp, shown);
            var documents = SearchedDocuments(db, asked, [.. live.Take(shown).Where(l => l.Kept is null).Select(l => l.Index)], layer);
            for (var i = 0; i < live.Count; i++)
            {
                var (index, source) = live[i];
                if (i < shown && source is null)
                {
                    if (!documents.TryGetValue(index, out var read))
                    {
                        // Taken away since the statement before.
                        continue;
                    }
                    source = SearchSections.SourceOf(read.Document, query.Fields, read.Type);
                }
                var hit = asked[index];
                rows.Add(new EntrySearchRow(hit.Entry, hit.Site, hit.Locale, hit.Drafted, hit.InTitle, RankText(hit.Rank), terms[hit.Locale].Excerpt(source?.Text ?? "", 24, 10)));
            }
        }
        return rows;
    }

    private static string?[] Key(Hit hit) => [Sql.Id(hit.Entry), hit.Locale, hit.Site, hit.Drafted ? "1" : "0"];

    /// <summary>
    /// The hits whose entries are live in the layer (and a published one's document still there), by their index and in order. The first
    /// <paramref name="shown"/> published ones have the text kept with their search document, when it was made from the document as it is now
    /// (<c>snippet_etag</c>) by the searchable fields the reader goes by (<paramref name="stamp"/>, <see cref="SearchSections.Stamp"/>). The
    /// search document trails publishing; a snippet never does, so it can't show what an earlier version said to readers it had.
    /// </summary>
    private static List<(int Index, SnippetSource? Kept)> Live(SqliteDb db, IReadOnlyList<Hit> hits, string layer, string stamp, int shown) => db.List(
        """
        SELECT k.key, s.snippet_text, s.snippet_outline
        FROM json_each($1) k
        CROSS JOIN entries e ON e.id = k.value ->> 0
        LEFT JOIN published_documents d ON k.value ->> 3 = '0' AND d.entry_id = e.id AND d.locale = k.value ->> 1 AND coalesce(d.site_id, '') = coalesce(k.value ->> 2, '')
        LEFT JOIN search_documents s ON k.key < $4 AND s.entry_id = d.entry_id AND s.locale = d.locale AND coalesce(s.site_id, '') = coalesce(d.site_id, '')
            AND s.snippet_etag = d.etag AND s.snippet_fields = $3
        WHERE e.lifecycle = 'active' AND (e.created_in IS NULL OR e.created_in = $2) AND (k.value ->> 3 = '1' OR d.entry_id IS NOT NULL)
        ORDER BY k.key
        """, r => (r.GetInt32(0), r.IsDBNull(1) ? null : SnippetSource.Stored(r.GetString(1), r.GetString(2))),
        Sql.TextRows(hits.Select(Key)), Sql.Text(layer), Sql.Text(stamp), Sql.Int(shown));

    /// <summary>The documents some of the hits (<paramref name="indexes"/>) were found by, by their index: one statement for the drafted, one for the published.</summary>
    private static Dictionary<int, (string Type, string Document)> SearchedDocuments(SqliteDb db, IReadOnlyList<Hit> hits, IReadOnlyList<int> indexes, string layer)
    {
        var found = new Dictionary<int, (string Type, string Document)>();
        void Read(bool drafted, string sql, params SqliteParameter[] more)
        {
            var asked = indexes.Where(i => hits[i].Drafted == drafted).ToList();
            if (asked.Count == 0)
            {
                return;
            }
            foreach (var (key, type, document) in db.List(sql, r => (r.GetInt32(0), r.GetString(1), r.GetString(2)), [Sql.TextRows(asked.Select(i => Key(hits[i]))), .. more]))
            {
                found[asked[key]] = (type, document);
            }
        }
        // A drafted hit is the layer's own document, else the shared draft's.
        Read(true,
            """
            SELECT k.key, d.type, d.doc FROM json_each($1) k
            CROSS JOIN draft_documents d ON d.entry_id = k.value ->> 0 AND d.locale = k.value ->> 1 AND d.site_id IS (k.value ->> 2) AND d.layer_id = (
                SELECT x.layer_id FROM draft_documents x WHERE x.layer_id IN ($2, $3) AND x.entry_id = k.value ->> 0 AND x.locale = k.value ->> 1 AND x.site_id IS (k.value ->> 2) AND NOT x.tombstone
                ORDER BY x.layer_id = $2 DESC LIMIT 1)
            """, Sql.Text(layer), Sql.Text(Sql.Id(StackSource.SharedLayer)));
        Read(false,
            """
            SELECT k.key, d.type, d.doc FROM json_each($1) k
            CROSS JOIN published_documents d ON d.entry_id = k.value ->> 0 AND d.locale = k.value ->> 1 AND d.site_id IS (k.value ->> 2)
            """);
        return found;
    }

    /// <summary>The matches whose title has what is asked for, then the rest, each best first; after the last hit of the page before.</summary>
    private static IEnumerable<Hit> TitlesFirst(IReadOnlyList<Hit> hits, (bool InTitle, string Rank, Guid Id)? after)
    {
        var last = after is { } position ? (position.Rank, position.Id) : ((string, Guid)?)null;
        var titles = after is { InTitle: false } ? [] : Best(hits.Where(h => h.InTitle), last);
        return titles.Concat(Best(hits.Where(h => !h.InTitle), after is { InTitle: true } ? null : last));
    }

    // --- What is searched

    /// <summary>A document's words as its locale has them, and as written where that differs.</summary>
    private static (string Vector, string? Words) Vectors(SearchDocumentText text, string config) =>
        (SearchText.Vector(text, config), WordForms.Has(config) ? SearchText.Vector(text, SearchText.Simple) : null);

    private static (string Vector, string? Words) Vectors(SearchWeightedText text, string config) =>
        (SearchText.Vector(text, config), WordForms.Has(config) ? SearchText.Vector(text, SearchText.Simple) : null);

    /// <summary>The words of a document's title alone (<c>search_documents.title</c>).</summary>
    private static string TitleVector(string? title, string config) => SearchText.Vector(SearchTexts.Title(title), config);

    /// <summary>The published side, titles and visibility of a set of entries, as referenced titles read them (one statement).</summary>
    public static Dictionary<Guid, IReadOnlyList<PublishedTitleRow>> PublishedTitles(SqliteDb db, IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<PublishedTitleRow>>();
        }
        var rows = db.List(
            """
            SELECT entry_id, site_id, locale, type, visibility, head -> 'sys' ->> 'title'
            FROM published_documents WHERE entry_id IN (SELECT value FROM json_each($1))
            """,
            r => new PublishedTitleRow(r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetText(5)), Sql.UuidArray(ids));
        return ReferencedTitles.ByEntry(rows);
    }

    /// <summary>
    /// Brings the search documents of entries, published and drafted in every layer, in line with their documents. This
    /// runs inside the caller's single-writer transaction, so no other writer can change a document between its read and
    /// its write (unlike Postgres, where the indexer guards the etag and rereads a changed document).
    /// </summary>
    public static void Index(SqliteDb db, IReadOnlyCollection<Guid> ids, SearchRules fields, DateTimeOffset now)
    {
        var configs = new Dictionary<string, string>(StringComparer.Ordinal);
        string ConfigFor(string locale) => configs.TryGetValue(locale, out var config) ? config : configs[locale] = Config(db, locale);
        var stamp = SearchSections.Stamp(fields);
        var published = new List<(Guid Entry, string? Site, string Locale, string Type, string Visibility, string Etag, SearchDocumentText? Text, string? Title)>();
        var drafts = new List<(string Layer, string? Site, Guid Entry, string Locale, string Type, string Visibility, SearchWeightedText? Text, IReadOnlyList<SearchReference> References, string? Title)>();
        var targets = new HashSet<Guid>();
        foreach (var id in ids)
        {
            foreach (var row in db.List("SELECT site_id, locale, type, visibility, doc, etag, head -> 'sys' ->> 'title' FROM published_documents WHERE entry_id = $1",
                r => (Site: r.GetText(0), Locale: r.GetString(1), Type: r.GetString(2), Visibility: r.GetString(3), Document: r.GetBytes(4), Etag: r.GetString(5), Title: r.GetText(6)), Sql.Uuid(id)))
            {
                SearchDocumentText? text = null;
                try
                {
                    using var parsed = JsonDocument.Parse(row.Document, SearchSections.Stored);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        text = SearchTexts.Collect(parsed.RootElement, fields, row.Type);
                        foreach (var reference in text.References)
                        {
                            targets.Add(reference.Target);
                        }
                    }
                }
                catch (JsonException)
                {
                    // Too deep for the reader: index its title alone with the empty hash.
                }
                published.Add((id, row.Site, row.Locale, row.Type, row.Visibility, row.Etag, text, row.Title));
            }
            foreach (var row in db.List("SELECT layer_id, site_id, locale, type, visibility, doc, head -> 'sys' ->> 'title' FROM draft_documents WHERE entry_id = $1 AND NOT tombstone",
                r => (Layer: r.GetString(0), Site: r.GetText(1), Locale: r.GetString(2), Type: r.GetString(3), Visibility: r.GetString(4), Document: r.GetBytes(5), Title: r.GetText(6)), Sql.Uuid(id)))
            {
                SearchWeightedText? text = null;
                IReadOnlyList<SearchReference> references = [];
                try
                {
                    using var parsed = JsonDocument.Parse(row.Document, SearchSections.Stored);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        (text, references) = SearchTexts.CollectWeightedWithReferences(parsed.RootElement, fields, row.Type);
                        foreach (var reference in references)
                        {
                            targets.Add(reference.Target);
                        }
                    }
                }
                catch (JsonException)
                {
                    // Too deep for the reader: index its title alone with the empty hash.
                }
                drafts.Add((row.Layer, row.Site, id, row.Locale, row.Type, row.Visibility, text, references, row.Title));
            }
        }
        var titles = PublishedTitles(db, targets);
        foreach (var row in published)
        {
            var resolved = row.Text is null ? [] : ReferencedTitles.Resolve(row.Entry, row.Text.References, row.Site, row.Locale, row.Visibility, fields, titles);
            var text = row.Text?.WithReferencedTitles(resolved);
            var config = ConfigFor(row.Locale);
            var (vector, words) = text is null ? Vectors(SearchTexts.Title(row.Title), config) : Vectors(text, config);
            db.Execute(
                """
                INSERT INTO search_documents (site_id, entry_id, locale, type, visibility, indexed_at, tsv, words, title, snippet_text, snippet_outline, snippet_etag, snippet_fields, referenced_titles)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
                ON CONFLICT (coalesce(site_id, ''), entry_id, locale) DO UPDATE SET type = excluded.type, visibility = excluded.visibility, indexed_at = excluded.indexed_at,
                    tsv = excluded.tsv, words = excluded.words, title = excluded.title, snippet_text = excluded.snippet_text, snippet_outline = excluded.snippet_outline, snippet_etag = excluded.snippet_etag,
                    snippet_fields = excluded.snippet_fields, referenced_titles = excluded.referenced_titles
                """, Sql.Text(row.Site), Sql.Uuid(row.Entry), Sql.Text(row.Locale), Sql.Text(row.Type), Sql.Text(row.Visibility), Sql.Time(now), Sql.Text(vector), Sql.Text(words),
                Sql.Text(TitleVector(row.Title, config)), Sql.Text(text?.Source.Text ?? ""), Sql.Text(text?.Source.OutlineJson() ?? SnippetSource.NoOutline), Sql.Text(row.Etag), Sql.Text(stamp),
                Sql.Text(ReferencedTitles.Hash(resolved)));
        }
        foreach (var row in drafts)
        {
            var resolved = row.Text is null ? [] : ReferencedTitles.Resolve(row.Entry, row.References, row.Site, row.Locale, row.Visibility, fields, titles);
            var text = row.Text is null ? SearchTexts.Title(row.Title) : SearchTexts.WithReferencedTitles(row.Text, resolved);
            var config = ConfigFor(row.Locale);
            db.Execute(
                """
                INSERT INTO draft_search_documents (layer_id, site_id, entry_id, locale, type, indexed_at, tsv, title, referenced_titles) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                ON CONFLICT (layer_id, coalesce(site_id, ''), entry_id, locale) DO UPDATE SET type = excluded.type, indexed_at = excluded.indexed_at, tsv = excluded.tsv,
                    title = excluded.title, referenced_titles = excluded.referenced_titles
                """, Sql.Text(row.Layer), Sql.Text(row.Site), Sql.Uuid(row.Entry), Sql.Text(row.Locale), Sql.Text(row.Type), Sql.Time(now), Sql.Text(SearchText.Vector(text, config)),
                Sql.Text(TitleVector(row.Title, config)), Sql.Text(ReferencedTitles.Hash(resolved)));
        }
        var these = Sql.UuidArray(ids);
        db.Execute(
            """
            DELETE FROM search_documents AS s WHERE entry_id IN (SELECT value FROM json_each($1)) AND NOT EXISTS (
                SELECT 1 FROM published_documents d WHERE d.site_id IS s.site_id AND d.entry_id = s.entry_id AND d.locale = s.locale)
            """, these);
        db.Execute(StaleDrafts("entry_id"), Sql.UuidArray(ids));
    }

    /// <summary>
    /// The entries among <paramref name="ids"/> whose published or draft search documents' <c>referenced_titles</c>
    /// hash differs from what their documents' searchable references resolve to now.
    /// </summary>
    public static List<Guid> OutdatedReferencedTitles(SqliteDb db, IReadOnlyCollection<Guid> ids, SearchRules fields)
    {
        if (ids.Count == 0 || !fields.HasAnyReferences)
        {
            return [];
        }
        var cut = new DocumentFieldCut(fields.EntryTypes.ToDictionary(f => f.Key, f => (IReadOnlyList<string>?)fields.ReferenceRootKeys(f.Key), StringComparer.Ordinal));
        var outdated = new HashSet<Guid>();
        foreach (var chunk in ids.Distinct().Chunk(OutdatedBatch))
        {
            outdated.UnionWith(OutdatedReferencedTitles(db, chunk, fields, cut));
        }
        return [.. outdated.Order()];
    }

    private const int OutdatedBatch = 100;

    private static List<Guid> OutdatedReferencedTitles(SqliteDb db, IReadOnlyList<Guid> ids, SearchRules fields, DocumentFieldCut cut)
    {
        var read = new List<(Guid Entry, string? Site, string Locale, string Type, string Visibility, string? Stored, byte[] Document)>();
        var parameters = new List<SqliteParameter> { Sql.UuidArray(ids) };
        string Next(SqliteParameter parameter)
        {
            parameters.Add(parameter);
            return Sql.ParameterName(parameters.Count);
        }
        var publishedDocument = DocumentCutSql.Expression("d", "d.type", cut, Next);
        read.AddRange(db.List(
            $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, s.referenced_titles, {publishedDocument}
            FROM published_documents d
            LEFT JOIN search_documents s ON s.entry_id = d.entry_id AND s.locale = d.locale AND coalesce(s.site_id, '') = coalesce(d.site_id, '')
            WHERE d.entry_id IN (SELECT value FROM json_each($1))
            """, r => (r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetText(5), r.GetBytes(6)), parameters.ToArray()));
        parameters = [Sql.UuidArray(ids)];
        var draftDocument = DocumentCutSql.Expression("d", "d.type", cut, Next);
        read.AddRange(db.List(
            $"""
            SELECT d.entry_id, d.site_id, d.locale, d.type, d.visibility, s.referenced_titles, {draftDocument}
            FROM draft_documents d
            LEFT JOIN draft_search_documents s ON s.layer_id = d.layer_id AND s.site_id IS d.site_id AND s.entry_id = d.entry_id AND s.locale = d.locale
            WHERE NOT d.tombstone AND d.entry_id IN (SELECT value FROM json_each($1))
            """, r => (r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetText(5), r.GetBytes(6)), parameters.ToArray()));
        var parsed = new List<(Guid Entry, string? Site, string Locale, string Visibility, string? Stored, IReadOnlyList<SearchReference> References)>();
        var targets = new HashSet<Guid>();
        foreach (var row in read)
        {
            IReadOnlyList<SearchReference> references = [];
            try
            {
                using var document = JsonDocument.Parse(row.Document, SearchSections.Stored);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    references = SearchTexts.CollectReferences(document.RootElement, fields, row.Type);
                    foreach (var reference in references)
                    {
                        targets.Add(reference.Target);
                    }
                }
            }
            catch (JsonException)
            {
                // Too deep to parse: the index writes the empty hash.
            }
            parsed.Add((row.Entry, row.Site, row.Locale, row.Visibility, row.Stored, references));
        }
        var titles = PublishedTitles(db, targets);
        var outdated = new HashSet<Guid>();
        foreach (var row in parsed)
        {
            var resolved = ReferencedTitles.Resolve(row.Entry, row.References, row.Site, row.Locale, row.Visibility, fields, titles);
            var hash = ReferencedTitles.Hash(resolved);
            if (row.Stored is null || row.Stored != hash)
            {
                outdated.Add(row.Entry);
            }
        }
        return [.. outdated.Order()];
    }

    /// <summary>Removes the draft search documents of layers or entries (<c>$1</c>) whose draft document is gone.</summary>
    public static string StaleDrafts(string column) => $"""
        DELETE FROM draft_search_documents AS s WHERE {column} IN (SELECT value FROM json_each($1)) AND NOT EXISTS (
            SELECT 1 FROM draft_documents d WHERE d.layer_id = s.layer_id AND d.site_id IS s.site_id AND d.entry_id = s.entry_id AND d.locale = s.locale AND NOT d.tombstone)
        """;

    // --- The match operator

    /// <summary>How many queries a thread keeps read: more than a listing's <c>where</c> asks in the locales of its chain, as a rule.</summary>
    private const int MaxAsked = 32;

    [ThreadStatic]
    private static Dictionary<(string Config, string Text), SearchTerms>? _asked;

    /// <summary>Whether one text matches a web search (<c>where[field][match]</c>). A statement asks the same few of every row, so they are kept as read.</summary>
    public static bool Matches(string text, string? config, string query)
    {
        config ??= SearchText.Simple;
        _asked ??= [];
        if (!_asked.TryGetValue((config, query), out var terms))
        {
            if (_asked.Count == MaxAsked)
            {
                _asked.Clear();
            }
            _asked[(config, query)] = terms = new SearchTerms(config, query);
        }
        if (terms.IsEmpty)
        {
            return false;
        }
        var vector = SearchText.Vector(SearchTexts.Title(text), config);
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetByteCount(vector));
        try
        {
            var length = Encoding.UTF8.GetBytes(vector.AsSpan(), rented);
            return terms.Rank(rented.AsSpan(0, length)) is not null;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            terms.ReleaseLargeScratch();
        }
    }
}
