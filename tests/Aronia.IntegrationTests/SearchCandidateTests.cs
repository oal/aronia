using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Which matches a published search ranks (docs/spec/06-api.md#preview-stacks-batch-and-search): the newest 1,000 that have a published document, are of a
/// type asked for and admit the reader. On Postgres a search without <c>where</c> cuts its matches before it looks them all up, so
/// each way of choosing them is checked against the documents seeded here.
/// </summary>
public sealed class SearchCandidateTests
{
    private const int Articles = 6000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Seeded(int N, string Type, string? Site, string Locale, string Visibility, bool Published = true)
    {
        public string Id => "019f0000-0000-7000-8000-" + N.ToString("D12", CultureInfo.InvariantCulture);
    }

    /// <summary>Entry ids follow <c>N</c>: the higher, the newer.</summary>
    private static List<Seeded> Layout()
    {
        var all = new List<Seeded>();
        for (var n = 1; n <= Articles; n++)
        {
            // Few landing pages among many articles; a hundred of the newest only members may see; ten of the newest
            // public ones have a search document and no published document (unpublished, and not indexed again yet).
            all.Add(new(n, n % 200 == 0 && n <= 5000 ? "landingPage" : "article", "docs", "en",
                n > Articles - 100 ? "members" : "public", Published: n <= Articles - 110 || n > Articles - 100));
        }
        all.Add(new(Articles + 1, "author", null, "en", "public"));
        all.Add(new(Articles + 2, "article", "main", "en", "public"));
        all.Add(new(Articles + 3, "article", "docs", "nb", "public"));
        all.Add(new(2 * Articles, "author", null, "en", "members"));
        return all;
    }

    private static async Task SeedAsync(AroniaTestHost host, List<Seeded> entries)
    {
        foreach (var batch in entries.Chunk(500))
        {
            var sql = new StringBuilder();
            sql.Append("INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by) VALUES ");
            sql.AppendJoin(", ", batch.Select(e => $"('{e.Id}', '{e.Type}', {(e.Site is null ? "NULL" : $"'{e.Site}'")}, 'active', '2026-01-01T00:00:00.000000Z', '{{\"kind\":\"system\",\"id\":\"seed\"}}')"));
            sql.Append("; INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag) VALUES ");
            sql.AppendJoin(", ", batch.Select(e =>
            {
                var rare = e.N % 1000 == 1 ? " quokkax" : "";
                var doc = new JsonObject
                {
                    ["id"] = e.Id,
                    ["type"] = e.Type,
                    ["locale"] = e.Locale,
                    ["sys"] = new JsonObject { ["title"] = $"Matchword {e.N}{rare}", ["url"] = $"/en/p{e.N}" },
                    ["fields"] = new JsonObject { ["heading"] = $"Matchword {e.N}{rare}" },
                };
                return $"({(e.Site is null ? "NULL" : $"'{e.Site}'")}, '{e.Id}', '{e.Locale}', '{e.Type}', '{e.Visibility}', '{doc.ToJsonString()}', 'seed', '2026-01-01T00:00:00.000000Z', 'etag-{e.N}')";
            }));
            await Database.ExecuteAsync(host, sql.ToString());
        }
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        // Unpublished after they were indexed.
        await Database.ExecuteAsync(host, "DELETE FROM aronia.published_documents WHERE entry_id IN (" + string.Join(", ", entries.Where(e => !e.Published).Select(e => $"'{e.Id}'")) + ")");
        await Database.ExecuteAsync(host, "ANALYZE");
    }

    private static async Task SeedBoundedAsync(AroniaTestHost host)
    {
        var rows = new List<(string Id, string Type, string Visibility, string Word, int N)>();
        var next = 1;
        void Add(string prefix, string type, string visibility, string word, int count)
        {
            for (var i = 1; i <= count; i++)
            {
                rows.Add(($"019f0000-0000-7000-8000-{next:D12}", type, visibility, word, i));
                next++;
            }
        }
        Add("nine", "article", "public", "Nineword", 999);
        Add("exact", "article", "public", "Exactword", 1_000);
        // 1,001 Moreword entries: 600 public articles, 101 public landing pages and 300 members-only articles.
        Add("more", "article", "public", "Moreword", 600);
        Add("more", "landingPage", "public", "Moreword", 101);
        Add("more", "article", "members", "Moreword", 300);
        foreach (var batch in rows.Chunk(500))
        {
            var sql = new StringBuilder();
            sql.Append("INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, visibility, effective_visibility) VALUES ");
            sql.AppendJoin(", ", batch.Select(e => $"('{e.Id}', '{e.Type}', 'docs', 'active', '2026-01-01T00:00:00.000000Z', '{{\"kind\":\"system\",\"id\":\"seed\"}}', '{e.Visibility}', '{e.Visibility}')"));
            sql.Append("; INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag) VALUES ");
            sql.AppendJoin(", ", batch.Select(e =>
            {
                var title = $"{e.Word} {e.N}";
                var doc = new JsonObject
                {
                    ["id"] = e.Id,
                    ["type"] = e.Type,
                    ["locale"] = "en",
                    ["sys"] = new JsonObject { ["title"] = title, ["url"] = $"/en/p{e.N}" },
                    ["fields"] = new JsonObject { ["heading"] = title },
                };
                return $"('docs', '{e.Id}', 'en', '{e.Type}', '{e.Visibility}', '{doc.ToJsonString()}', 'seed', '2026-01-01T00:00:00.000000Z', 'etag-{e.Id}')";
            }));
            await Database.ExecuteAsync(host, sql.ToString());
        }
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        await Database.ExecuteAsync(host, "ANALYZE");
    }

    /// <summary>The newest 1,000 of the matches, as the ids the search must return in whatever order it ranks them.</summary>
    private static List<string> Newest(IEnumerable<Seeded> entries, string[]? types = null, bool members = false, Func<Seeded, bool>? matches = null) =>
    [.. entries
        .Where(e => e.Published && e.Locale == "en" && e.Site is null or "docs")
        .Where(e => types is null || types.Contains(e.Type))
        .Where(e => members || e.Visibility == "public")
        .Where(e => matches is null || matches(e))
        .OrderByDescending(e => e.N)
        .Take(1000)
        .Select(e => e.Id)
        .Order(StringComparer.Ordinal)];

    private static async Task<List<string>> FindAsync(AroniaTestHost host, string q, string? type = null, bool members = false, bool prefix = false)
    {
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var reader = members ? new Reader(new HashSet<string>(StringComparer.Ordinal) { Reader.PublicVisibility, "members" }) : Reader.Anonymous;
        var scope = new ReadScope(new PublishedSource(), engine.Schema.FindSite("docs")!, reader);
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var result = await engine.SearchAsync(scope, new SearchRequest { Q = q, Type = type, Limit = 500, Cursor = cursor, Prefix = prefix }, Ct);
            Assert.Null(result.Problem);
            ids.AddRange(result.Body!["items"]!.AsArray().Select(i => (string)i!["id"]!));
            cursor = (string?)result.Body!["next"];
        }
        while (cursor is not null);
        // No duplicates across the pages.
        Assert.Equal(ids.Count, ids.Distinct().Count());
        return [.. ids.Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task The_newest_1000_matches_the_reader_may_see_are_ranked()
    {
        await using var host = await Hosts.StartAsync();
        var entries = Layout();
        await SeedAsync(host, entries);

        // Without types, the hidden and the unpublished newest leave their places to older matches.
        var expected = Newest(entries);
        Assert.Equal(1000, expected.Count);
        Assert.Equal(expected, await FindAsync(host, "matchword"));
        Assert.Equal(expected, await FindAsync(host, "matchw", prefix: true));
        Assert.Equal(Newest(entries, members: true), await FindAsync(host, "matchword", members: true));
        // Types with many documents and with few, one type and several.
        foreach (var types in new[] { "article", "landingPage", "article,landingPage", "author", "article,author" })
        {
            Assert.Equal(Newest(entries, types.Split(',')), await FindAsync(host, "matchword", types));
            Assert.Equal(Newest(entries, types.Split(','), members: true), await FindAsync(host, "matchword", types, members: true));
        }
        // A rare word.
        var rare = Newest(entries, matches: e => e.N % 1000 == 1);
        Assert.NotEmpty(rare);
        Assert.Equal(rare, await FindAsync(host, "quokkax"));
        Assert.Equal(Newest(entries, ["article"], matches: e => e.N % 1000 == 1), await FindAsync(host, "quokkax", "article"));

        // What a document says now decides, not what its search document said when it was indexed.
        var newest = expected[^1];
        await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{newest}'");
        Assert.DoesNotContain(newest, await FindAsync(host, "matchword"));
        Assert.DoesNotContain(newest, await FindAsync(host, "matchword", "article"));
        // Its type too, where the two differ.
        var retyped = expected[^2];
        Assert.Contains(retyped, await FindAsync(host, "matchword", "article"));
        await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET type = 'landingPage' WHERE entry_id = '{retyped}'");
        Assert.DoesNotContain(retyped, await FindAsync(host, "matchword", "article"));
    }

    /// <summary>
    /// Search's offset and total (docs/spec/06-api.md#preview-stacks-batch-and-search): exact up to the newest 1,000 matches and moreThan past it,
    /// with types, visibility and prefix, on both storages. Offset pages walk the same hits as cursors, and asking for the
    /// count never changes the hits.
    /// </summary>
    [Fact]
    public async Task Count_and_offset_cover_the_bounds_and_match_the_cursor_walk()
    {
        await using var host = await Hosts.StartAsync();
        await SeedBoundedAsync(host);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        async Task<(List<string> Ids, string? Next, long? Total, string? Kind)> SearchAsync(SearchRequest request, bool members = false)
        {
            var reader = members ? new Reader(new HashSet<string>(StringComparer.Ordinal) { Reader.PublicVisibility, "members" }) : Reader.Anonymous;
            var scope = new ReadScope(new PublishedSource(), engine.Schema.FindSite("docs")!, reader);
            var result = await engine.SearchAsync(scope, request, Ct);
            Assert.Null(result.Problem);
            return ([.. result.Body!["items"]!.AsArray().Select(i => (string)i!["id"]!)], (string?)result.Body["next"],
                (long?)result.Body["total"], (string?)result.Body["totalKind"]);
        }
        async Task<List<string>> WalkAsync(string q, int limit, bool members = false)
        {
            var ids = new List<string>();
            string? cursor = null;
            do
            {
                var page = await SearchAsync(new SearchRequest { Q = q, Limit = limit, Cursor = cursor }, members);
                ids.AddRange(page.Ids);
                cursor = page.Next;
            }
            while (cursor is not null);
            return ids;
        }

        // 999 and exactly 1,000 matches are exact.
        var nine = await SearchAsync(new SearchRequest { Q = "nineword", Count = true });
        Assert.Equal(("exact", 999L), (nine.Kind, nine.Total!.Value));
        var exact = await SearchAsync(new SearchRequest { Q = "exactword", Count = true });
        Assert.Equal(("exact", 1000L), (exact.Kind, exact.Total!.Value));
        // The word in 1,001 documents: 1,000 are ranked and moreThan says there are more.
        var more = await SearchAsync(new SearchRequest { Q = "moreword", Count = true }, members: true);
        Assert.Equal(("moreThan", 1000L), (more.Kind, more.Total!.Value));

        // Types and visibility narrow what is counted, as they narrow the hits.
        var landing = await SearchAsync(new SearchRequest { Q = "moreword", Type = "landingPage", Count = true }, members: true);
        Assert.Equal(("exact", 101L), (landing.Kind, landing.Total!.Value));
        var publicMore = await SearchAsync(new SearchRequest { Q = "moreword", Count = true });
        Assert.Equal(("exact", 701L), (publicMore.Kind, publicMore.Total!.Value));
        var publicArticles = await SearchAsync(new SearchRequest { Q = "moreword", Type = "article", Count = true });
        Assert.Equal(("exact", 600L), (publicArticles.Kind, publicArticles.Total!.Value));
        var memberArticles = await SearchAsync(new SearchRequest { Q = "moreword", Type = "article", Count = true }, members: true);
        Assert.Equal(("exact", 900L), (memberArticles.Kind, memberArticles.Total!.Value));

        // Prefix search counts the same matches as whole-word search.
        var prefixExact = await SearchAsync(new SearchRequest { Q = "exactwor", Prefix = true, Count = true });
        Assert.Equal(("exact", 1000L), (prefixExact.Kind, prefixExact.Total!.Value));
        var prefixMore = await SearchAsync(new SearchRequest { Q = "morewor", Prefix = true, Count = true }, members: true);
        Assert.Equal(("moreThan", 1000L), (prefixMore.Kind, prefixMore.Total!.Value));

        // Offset pages walk exactly the cursor walk's hits, and count them on every page.
        foreach (var (q, members, total, kind) in new[] { ("exactword", false, 1000L, "exact"), ("moreword", true, 1000L, "moreThan"), ("nineword", false, 999L, "exact") })
        {
            var walked = await WalkAsync(q, 137, members);
            Assert.Equal(total, walked.Count);
            var offsetPages = new List<string>();
            for (var offset = 0; ; offset += 137)
            {
                var page = await SearchAsync(new SearchRequest { Q = q, Limit = 137, Offset = offset, Count = true }, members);
                Assert.Equal((total, kind), (page.Total, page.Kind));
                offsetPages.AddRange(page.Ids);
                if (page.Next is null)
                {
                    break;
                }
            }
            Assert.Equal(walked, offsetPages);

            // Past the end: no items, no next, and the total still says how many.
            var past = await SearchAsync(new SearchRequest { Q = q, Limit = 10, Offset = 1_000, Count = true }, members);
            Assert.Empty(past.Ids);
            Assert.Null(past.Next);
            Assert.Equal((total, kind), (past.Total, past.Kind));

            // Counting never changes the hits or the next cursor.
            var without = await SearchAsync(new SearchRequest { Q = q, Limit = 137, Offset = 137 }, members);
            var with = await SearchAsync(new SearchRequest { Q = q, Limit = 137, Offset = 137, Count = true }, members);
            Assert.Equal(without.Ids, with.Ids);
            Assert.Equal(without.Next, with.Next);
        }
    }

    /// <summary>The type <c>tag</c> as an older model stored it, under the key <c>label</c>, in the tables of <paramref name="derived"/> too.</summary>
    internal static async Task PretendTagWasLabelAsync(AroniaTestHost host, params string[] derived)
    {
        // Stored under the earlier key, as the older model wrote it.
        foreach (var table in new[] { "entries", "published_documents", "draft_documents" }.Concat(derived))
        {
            var doc = table is "published_documents" or "draft_documents" ? ", doc = jsonb_set(doc, '{type}', '\"label\"')" : "";
            await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET type = 'label'{doc} WHERE type = 'tag'");
        }
        await SchemaPlanTests.PretendAppliedAsync(host, m =>
        {
            var type = SchemaPlanTests.Type(m, "tag");
            type["key"] = "label";
            type.Remove("renamedFrom");
            foreach (var field in m["types"]!.AsArray().OfType<JsonObject>().SelectMany(t => t["fields"]!.AsArray().OfType<JsonObject>()))
            {
                if (field["targets"] is JsonArray targets)
                {
                    for (var i = 0; i < targets.Count; i++)
                    {
                        if ((string?)targets[i] == "tag")
                        {
                            targets[i] = "label";
                        }
                    }
                }
            }
        });
    }

    /// <summary>
    /// A typed search filters on the search documents' own type, so a renamed type key is in them as soon as the plan commits,
    /// not when the indexer has read it.
    /// </summary>
    [Fact]
    public async Task A_renamed_types_entries_are_found_by_its_new_key_before_the_indexer_runs()
    {
        await using var host = await Hosts.StartAsync();
        var published = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Quokka" } });
        var drafted = (string)(await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Quokka drafts" } }))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        await PretendTagWasLabelAsync(host, "search_documents", "draft_search_documents");

        await SchemaPlanTests.ApplyAsync(host);

        Assert.Equal([published], await FindAsync(host, "quokka", "tag"));
        var found = (await host.Authoring.GetJson("entries/search?q=quokka&type=tag")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(new[] { published, drafted }.Order(StringComparer.Ordinal), found.Select(i => (string)i!["entry"]!["id"]!).Order(StringComparer.Ordinal));
    }

    /// <summary>A word every document has: the documents looked up are about as many as are ranked, not as many as match.</summary>
    [Fact]
    public async Task A_common_word_is_cut_before_its_documents_are_looked_up()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' plans. SQLite takes its matches newest first and stops at the cap (SearchSql.Published).");
        await using var host = await Hosts.StartAsync();
        var entries = Layout();
        await SeedAsync(host, entries);
        var fields = QueryEngine.SearchFields(host.Services.GetRequiredService<QueryEngine>().Schema);

        // The documents looked up by the matches, as EXPLAIN counts them.
        async Task<long> LookedUpAsync(IReadOnlyList<string>? types)
        {
            var query = new SearchQuery(new PublishedSource(), "docs", "en", types, "matchword", [Reader.PublicVisibility], 10, fields);
            var (sql, parameters) = SearchSql.Compile(query);
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using (var path = new NpgsqlCommand("SET search_path = aronia", connection))
            {
                await path.ExecuteNonQueryAsync(Ct);
            }
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + sql, connection);
            command.Parameters.AddRange(parameters.ToArray());
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            var plan = JsonNode.Parse(reader.GetString(0))![0]!["Plan"]!;
            return Lookups(plan);
        }

        static long Lookups(JsonNode node)
        {
            var own = (string?)node["Relation Name"] == "published_documents" && (string?)node["Alias"] is { } alias && alias.StartsWith("pd", StringComparison.Ordinal)
                ? (long)node["Actual Loops"]!.GetValue<double>()
                : 0;
            return own + (node["Plans"]?.AsArray().Sum(child => Lookups(child!)) ?? 0);
        }

        // Matches of other types aren't looked up: the 25 landing pages among some 5,900.
        Assert.InRange(await LookedUpAsync(["landingPage"]), 25, 25);
        // Some 5,900 matches; 100 of the newest are hidden and 10 are gone.
        foreach (var types in new IReadOnlyList<string>?[] { null, ["article"], ["article", "landingPage"] })
        {
            Assert.InRange(await LookedUpAsync(types), 1000, 1200);
        }
    }
}
