# Search

Built-in full-text search with snippets, plus optional semantic and hybrid search with pgvector.

> **At a glance**
>
> Full-text search works out of the box on both PostgreSQL and SQLite with no external search cluster. Semantic and hybrid search are optional add-ons for PostgreSQL using `Aronia.Search.Vector` and `pgvector`.
>
> - Every entry's `[Title]` is indexed automatically at weight `A`; [mark extra fields as `[Searchable]`](/docs/topics/search#marking-fields-as-searchable) with weights `A` through `D` (fields with a visibility are never indexed) so the background indexer includes them after publish, on its next pass.
> - [Full-text search](/docs/topics/search#full-text-search-and-snippets) reads one locale at a time with no cross-locale fallback, honors visitor visibility, and supports `where` filters, `prefix=true`, and plain-text `snippet=true` excerpts; use `dotnet aronia search` to search drafts.
> - [Semantic and hybrid search](/docs/topics/search#semantic-and-hybrid-vector-search) chunk the title and `[Searchable]` fields into an HNSW index (up to 2,000 dimensions), except personal-data fields, a personal-data title, and fields with a visibility. They rebuild the index automatically on startup of a host with the CMS when you change `Model` or `Dimensions`.
> - If a replica's query-embedding budget is exhausted (rate or concurrency), [vector fallback](/docs/topics/search#how-vector-indexing-and-fallback-work) drops back to full-text search instead of failing: with `Aronia-Search-Fallback: fts` on REST and batch, or a `searchFallback` warning in GraphQL `extensions.warnings`, while provider errors return `503` on REST (GraphQL reports them in `errors` with HTTP 200).

Search finds published content by words on both PostgreSQL and [SQLite storage](/docs/how-to/sqlite), with no external search cluster. On PostgreSQL, `Aronia.Search.Vector` adds semantic search by meaning and hybrid search that combines both. To set up semantic search, see [Add semantic search](/docs/how-to/semantic-search). The settings and limits are listed in [Configuration](/docs/ref/configuration), and the query parameters in the [Query API](/docs/ref/query-api) and [GraphQL](/docs/ref/graphql) references.

## Marking fields as searchable

Every entry's `[Title]` field is indexed automatically at weight `A` (highest). Add `[Searchable]` to any text, slug, rich-text, or reference field you want included in search results, with an optional `SearchWeight` (`A`, `B`, `C`, or `D`; default `B`):

```csharp
[Page("article"), Localized]
public sealed partial record Article : IPage<Article>
{
    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    [MaxLength(300), Searchable(SearchWeight.B)]
    public string? Summary { get; init; }

    [Searchable(SearchWeight.C)]
    public RichText Body { get; init; } = RichText.Empty;
}
```

You can also place `[Searchable]` on fields inside embedded components and plain objects at any depth, including components embedded in rich text. Their text is indexed into the parent entry with each field's own weight, up to 100,000 characters of nested text per entry, cut in document order.

Rich text stops at an embedded component: its text is searched only through the component's own `[Searchable]` fields.

Upgrading to a version with this rule rebuilds the search index, and rich text inside an embedded component now needs `[Searchable]` on the component's field. On PostgreSQL, a word split by a mark (`Half**word**`) is now indexed as `Halfword` rather than `Half` and `word`, even in models without components (matching SQLite). Stop old hosts before starting new ones in a rolling deploy, because old hosts disagree on the index fingerprint. See [Upgrade Aronia](/docs/how-to/upgrading).

Shared components are separate entries and are never followed, so their text stays out of the page's index. A field with a visibility, a nested field inside a component or plain object that asks for a permission, and everything nested below such a field are excluded from the index. An entry's own searchable field that asks for an edit permission is still indexed.

When content is published, a background search indexer in the worker role extracts plain text from rich-text nodes and updates the database search index using each locale's language rules.

### Searchable references

Marking a `Ref<T>` or `Refs<T>` field with `[Searchable]` indexes the target's **published title** one level deep in the reader's locale (following its fallback chain). Asset references are rejected at build time, shared components are not followed, and self-references are skipped. A title is indexed only when the referrer's effective visibility is at least as restrictive as the target's. Each entry stores up to 1,000 referenced titles and 10,000 characters in document order. Referenced titles are excluded from snippets; a match found only via a referenced title shows the start of the entry's own text.

Renaming, first publishing, unpublishing, deleting, restoring, changing visibility on, or moving an ancestor of a target updates the search index for its referrers. A newly restricted target can still match until the next indexer pass, though the target itself is hidden immediately.

## Personal data

Full-text search indexes personal data too, so an entry can be found by a searchable personal field. Vector search never sends personal data to an embedding provider, and it drops a title that is a personal-data field's text. Semantic ranking therefore does not use personal data, and neither does the vector side of hybrid ranking; hybrid's full-text half is ranked from the personal-inclusive full-text index. Only an `entries.search` snippet read as an actor that withholds personal data is cut from the other searchable fields.

## Full-text search and snippets

Query published content through the [Query API](/docs/ref/query-api) (`GET /api/query/v1/search`) or [GraphQL](/docs/ref/graphql) (`search(...)`):

```http
GET /api/query/v1/search?site=main&locale=en&q="field-level"+merge+-draft&type=article&snippet=true
```

The `q` parameter (1–256 characters) accepts web-search syntax: keywords, quoted `"phrases"`, `or`, and `-excluded` terms.

Results are ranked best match first and honor visitor visibility rules. Search reads a single locale with no cross-locale fallback, and supports `select` projection and cursor pagination. On [SQLite storage](/docs/how-to/sqlite), search takes the same queries and ranks by the same rules; word forms work in 28 languages, while stop words apply only in English.

Search accepts a listing's [`where` filter](/docs/ref/query-api) to narrow results to a section, a category, a date range, or any other filterable field:

```http
GET /api/query/v1/search?site=main&locale=en&q=merge&type=article&where[ancestor]=<section-id>&where[publishedOn][gte]=2026-01-01
```

The filter runs before candidates are chosen (the newest 1,000 full-text matches or the nearest vector documents), so excluded documents do not crowd out matches. A vector search ranks at most `Candidates` documents, each by its nearest matching chunk; see [Exact ranking and its deadline](/docs/topics/search#exact-ranking-and-its-deadline).

Content fields must be `[Filterable]` in every searched type. Filtering on a hidden field returns `fieldHidden`, and filtering on a field with a visibility marks the response `private`. The filter is also bound to the pagination cursor.

Search pages with cursors by default: follow `next`. For numbered pages, pass `offset` with `count=exact` (see [Paging](/docs/ref/query-api#paging)). The answer then has `total` and `totalKind`:

- `exact`: every match is counted.
- `moreThan`: there are more than 1,000 matches (full text ranks at most the newest 1,000), so `total` is 1,000: show "more than 1 000 results".
- `ranked`: semantic and hybrid search return how many documents were ranked, not how many match.

For example, page 2 with 20 results per page:

```http
GET /api/query/v1/search?site=main&locale=en&q=hiking&limit=20&offset=20&count=exact
```

An offset past the ranked hits returns an empty list and, when asked, the real total. If a search falls back to full text (`searchFallback`) or exact ranking times out (`searchApproximate`), an offset page can repeat or miss hits from the page before; following `next` avoids that.

To find part of a text rather than ranked whole-word matches, use the `containsText` filter in `where` (see the [Query API](/docs/ref/query-api)). It ignores case and Unicode composition, combines with other filters and sorts, and reads every entry of the type, so it suits small and medium catalogs.

Two optional query parameters control matching and excerpts:

- `prefix=true` (`prefix: true` in GraphQL) enables search-as-you-type prefix matching on the last term.
- `snippet=true` (or selecting `hits { node snippet { text section matches { start end } } }` in GraphQL) returns plain-text excerpts with the matching `section` and UTF-16 `start`/`end` offsets instead of raw HTML, so your front end controls escaping. A match in a component's rich-text field names the nearest heading above it; a component embedded in rich text inherits the heading above it when its own field has none.

A results list that displays only titles, URLs, and snippets does not need full document fields. Pass `select=sys` to omit fields, or use `.Select(...)` on a [typed search in a Razor site](/docs/topics/razor).

To search drafts and unpublished entries in the active changeset or shared draft, editors and agents can run `dotnet aronia search <words>` (Authoring API `entries.search`), which filters results by the caller's permissions. Words that are all stop words in a language, such as `about` in English, are looked for in titles in that language, so a page titled "About" is found. This does not apply to the public `GET /search`.

## Semantic and hybrid vector search

`Aronia.Search.Vector` enables semantic (`mode=semantic`) and hybrid (`mode=hybrid`) search on PostgreSQL with the `pgvector` extension. Semantic mode ranks by meaning alone. Hybrid mode combines full-text and vector results using reciprocal-rank fusion. The JavaScript client's `search` and the Razor `SiteReader`'s `Search` run full-text search only; to search by meaning from a front end, call the REST endpoint or GraphQL.

Referenced titles are never sent to the embedding provider, so renaming a referenced entry does not re-embed its referrers; hybrid search still finds them through its full-text half.

What vector search embeds is each entry's `[Title]` and its `[Searchable]` fields without a visibility, including those of embedded components and plain objects (shared components are not followed). It drops `[PersonalData]` fields, a title that is a `[PersonalData]` field's text, and `[Searchable]` fields inside components or plain objects that ask for a permission (and everything below such a field). Only published entries have embeddings.

### What the provider receives

- The title and `[Searchable]` text of every published entry, **including members-only entries**, so members can find them by meaning.
- What visitors search for in `semantic` and `hybrid` mode.

Fields with `[Visibility]` or `[PersonalData]` are never sent. Full-text search, which stays in your database, still indexes `[PersonalData]` fields marked `[Searchable]`. If members-only text must not leave your network, use a model on your own machine, such as with [Ollama](/docs/how-to/semantic-search#ollama).

### How vector indexing and fallback work

The first time a host starts with vector search enabled, it creates the index and the worker embeds every published document. After that, the indexer embeds changed entries a few seconds after each publish and removes unpublished entries from the index. Until a document is embedded, semantic search will not find it, so vector search trails publishing just as full-text search does.

Long text is split into overlapping chunks, and a document ranks by its nearest chunk. The chunk length, overlap, and the most chunks embedded per document are `Aronia:Search:Vector` settings in [Configuration](/docs/ref/configuration). Text past `MaxChunksPerDocument` chunks is not embedded, though full-text search still finds it. The index is HNSW and accepts up to 2,000 dimensions.

> **Note: Changing the model or dimensions rebuilds the index**
>
> Changing `Model` or `Dimensions` drops the index at the next startup of a host with the CMS and rebuilds it from the published documents, which embeds every published document again.

Unchanged text is not re-embedded, so republishing an entry or rebuilding after a schema change asks the provider only for text it has not embedded yet.

If the provider fails, the indexer fails that pass and retries on the next pass without losing changes. While retrying, the indexer lags. Once the oldest pending event is older than `Aronia:Health:MaxOutboxLag` (10 minutes by default), `/health/ready` reports degraded status while the host stays ready.

Each chunk stores its entry's visibility, so semantic nearest-neighbor scans only consider documents the caller is allowed to see.

Query embeddings are cached in memory (`QueryCacheSize`: `1024`). Each replica also limits calls with `MaxQueryEmbeddingsPerMinute` (`120`) and `MaxConcurrentQueryEmbeddings` (`4`). When that budget runs out, `semantic` and `hybrid` queries fall back to full-text search instead of failing. The REST Query API response includes `Aronia-Search-Fallback: fts` and `Cache-Control: no-store`; GraphQL instead adds a `searchFallback` warning to `extensions.warnings`. If the embedding provider fails or returns the wrong vector size, the REST Query API returns `503` (`unavailable` / `embeddingsUnavailable`); GraphQL returns the same problem in `errors` with HTTP 200. The full list of budgets and limits is in [Add semantic search](/docs/how-to/semantic-search).

### Exact ranking and its deadline

A semantic search ranks at most `Candidates` nearest documents (200 by default), each by its nearest matching chunk. Its approximate index scan reads up to `Candidates * 4` chunks (800 by default) and groups them into documents. If that leaves fewer than `Candidates` documents while more matching chunks exist, the host ranks every matching document by its nearest chunk instead, taking at most `Candidates` documents.

The exact ranking has its own deadline: `Aronia:Query:ExactSearchTimeout` (default 1 second, or what is left of `Aronia:Query:StatementTimeout` if that is less). If the deadline runs out, the search returns the hits its vector index scan found instead of failing. A hybrid search keeps its full-text hits too. The response has `Cache-Control: no-store` and a `searchApproximate` warning in `meta.warnings` (REST and each batch sub-query) or `extensions.warnings` (GraphQL), beside `searchFallback`.

A non-production host with a database restored from another environment does not call the embedding provider until the database is adopted: the indexer pauses, and semantic and hybrid searches fall back to full text. A production host keeps calling providers. Full-text indexing runs either way. See [Restored databases](/docs/how-to/semantic-search#restored-databases).

In a preview session, `hybrid` ranks drafted entries by full text while published entries keep their vector scores. In `semantic` mode, drafted entries are not returned: only published documents have embeddings.

To track what visitors search for and which queries return no results, [turn on statistics](/docs/how-to/statistics).

Source: https://getaronia.com/docs/topics/search
