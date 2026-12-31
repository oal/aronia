using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Search;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A preview stack's search caps its matches, not the drafts read before matching (docs/spec/06-api.md#preview-stacks-batch-and-search): the
/// newest 1,000 documents that match and meet the reader's visibility, type and <c>where</c> are ranked.
/// </summary>
public sealed class SearchStackCapTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<string> Ids(JsonObject list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    private static async Task SeedAsync(AroniaTestHost host)
    {
        // The matching draft has the lowest entry id; the fillers and the three excluded groups are newer, and creation
        // order is not id order. Each excluded group is kept out by exactly one filter at the main query below.
        const string seed = """'{"kind":"system","id":"seed"}'""";
        const string layer = "'00000000-0000-0000-0000-000000000000'";
        await Database.ExecuteAsync(host, TestDb.Either($$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            VALUES ('00000000-0000-7000-8000-000000000001'::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb);
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT ('01990000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb
            FROM generate_series(1, 1005) n;
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT ('019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb
            FROM generate_series(1, 1001) n;
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT ('019b0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'landingPage', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb
            FROM generate_series(1, 1001) n;
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT ('019c0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb
            FROM generate_series(1, 1001) n;

            INSERT INTO aronia.draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            VALUES ({{layer}}::uuid, 'docs', '00000000-0000-7000-8000-000000000001'::uuid, 'en', 'article', 'public',
                jsonb_build_object('id', '00000000-0000-7000-8000-000000000001', 'type', 'article', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'Rare article', 'url', '/en/rare'),
                    'fields', jsonb_build_object('heading', 'Rare article', 'summary', 'quokkax rare', 'publishedOn', '2027-01-01')),
                'seed', 'etag-rare');
            INSERT INTO aronia.draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT {{layer}}::uuid, 'docs', ('01990000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', 'article', 'public',
                jsonb_build_object('id', '01990000-0000-7000-8000-' || lpad(n::text, 12, '0'), 'type', 'article', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'Filler ' || n, 'url', '/en/filler-' || n),
                    'fields', jsonb_build_object('heading', 'Filler ' || n, 'summary', 'filler common text', 'publishedOn', '2027-01-01')),
                'seed', 'etag-filler-' || n
            FROM generate_series(1, 1005) n;
            INSERT INTO aronia.draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT {{layer}}::uuid, 'docs', ('019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', 'article', 'members',
                jsonb_build_object('id', '019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'), 'type', 'article', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'Quokkax hidden ' || n, 'url', '/en/hidden-' || n),
                    'fields', jsonb_build_object('heading', 'Quokkax hidden ' || n, 'summary', 'hidden text', 'publishedOn', '2027-01-01')),
                'seed', 'etag-hidden-' || n
            FROM generate_series(1, 1001) n;
            INSERT INTO aronia.draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT {{layer}}::uuid, 'docs', ('019b0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', 'landingPage', 'public',
                jsonb_build_object('id', '019b0000-0000-7000-8000-' || lpad(n::text, 12, '0'), 'type', 'landingPage', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'quokkaxtype ' || n, 'url', '/en/type-' || n),
                    'fields', jsonb_build_object('heading', 'quokkaxtype ' || n, 'summary', 'type text', 'publishedOn', '2027-01-01')),
                'seed', 'etag-type-' || n
            FROM generate_series(1, 1001) n;
            INSERT INTO aronia.draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT {{layer}}::uuid, 'docs', ('019c0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', 'article', 'public',
                jsonb_build_object('id', '019c0000-0000-7000-8000-' || lpad(n::text, 12, '0'), 'type', 'article', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'quokkaxwhere ' || n, 'url', '/en/where-' || n),
                    'fields', jsonb_build_object('heading', 'quokkaxwhere ' || n, 'summary', 'where text', 'publishedOn', '2020-01-01')),
                'seed', 'etag-where-' || n
            FROM generate_series(1, 1001) n;
            """, $$"""
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            VALUES ('00000000-0000-7000-8000-000000000001', 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}});
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1005)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('01990000-0000-7000-8000-%012d', i), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}} FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('019a0000-0000-7000-8000-%012d', i), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}} FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('019b0000-0000-7000-8000-%012d', i), 'landingPage', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}} FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('019c0000-0000-7000-8000-%012d', i), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}} FROM n;

            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            VALUES ('00000000-0000-0000-0000-000000000000', 'docs', '00000000-0000-7000-8000-000000000001', 'en', 'article', 'public',
                json_object('id', '00000000-0000-7000-8000-000000000001', 'type', 'article', 'locale', 'en',
                    'sys', json_object('title', 'Rare article', 'url', '/en/rare'),
                    'fields', json_object('heading', 'Rare article', 'summary', 'quokkax rare', 'publishedOn', '2027-01-01')),
                'seed', 'etag-rare');
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1005)
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'docs', printf('01990000-0000-7000-8000-%012d', i), 'en', 'article', 'public',
                json_object('id', printf('01990000-0000-7000-8000-%012d', i), 'type', 'article', 'locale', 'en',
                    'sys', json_object('title', 'Filler ' || i, 'url', '/en/filler-' || i),
                    'fields', json_object('heading', 'Filler ' || i, 'summary', 'filler common text', 'publishedOn', '2027-01-01')),
                'seed', 'etag-filler-' || i FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'docs', printf('019a0000-0000-7000-8000-%012d', i), 'en', 'article', 'members',
                json_object('id', printf('019a0000-0000-7000-8000-%012d', i), 'type', 'article', 'locale', 'en',
                    'sys', json_object('title', 'Quokkax hidden ' || i, 'url', '/en/hidden-' || i),
                    'fields', json_object('heading', 'Quokkax hidden ' || i, 'summary', 'hidden text', 'publishedOn', '2027-01-01')),
                'seed', 'etag-hidden-' || i FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'docs', printf('019b0000-0000-7000-8000-%012d', i), 'en', 'landingPage', 'public',
                json_object('id', printf('019b0000-0000-7000-8000-%012d', i), 'type', 'landingPage', 'locale', 'en',
                    'sys', json_object('title', 'quokkaxtype ' || i, 'url', '/en/type-' || i),
                    'fields', json_object('heading', 'quokkaxtype ' || i, 'summary', 'type text', 'publishedOn', '2027-01-01')),
                'seed', 'etag-type-' || i FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'docs', printf('019c0000-0000-7000-8000-%012d', i), 'en', 'article', 'public',
                json_object('id', printf('019c0000-0000-7000-8000-%012d', i), 'type', 'article', 'locale', 'en',
                    'sys', json_object('title', 'quokkaxwhere ' || i, 'url', '/en/where-' || i),
                    'fields', json_object('heading', 'quokkaxwhere ' || i, 'summary', 'where text', 'publishedOn', '2020-01-01')),
                'seed', 'etag-where-' || i FROM n;
            """));
    }

    private static async Task SeedTinyDraftsAsync(AroniaTestHost host, int count)
    {
        const string seed = """'{"kind":"system","id":"seed"}'""";
        await Database.ExecuteAsync(host, TestDb.Either($$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT ('019e0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb
            FROM generate_series(1, {{count}}) n;
            INSERT INTO aronia.draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000'::uuid, 'docs', ('019e0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', 'article', 'public',
                jsonb_build_object('id', '019e0000-0000-7000-8000-' || lpad(n::text, 12, '0'), 'type', 'article', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'Draft ' || n, 'url', '/en/draft-' || n),
                    'fields', jsonb_build_object('heading', 'Draft ' || n, 'summary', 'nothing here', 'publishedOn', '2027-01-01')),
                'seed', 'etag-' || n
            FROM generate_series(1, {{count}}) n;
            """, $$"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('019e0000-0000-7000-8000-%012d', i), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}} FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'docs', printf('019e0000-0000-7000-8000-%012d', i), 'en', 'article', 'public',
                json_object('id', printf('019e0000-0000-7000-8000-%012d', i), 'type', 'article', 'locale', 'en',
                    'sys', json_object('title', 'Draft ' || i, 'url', '/en/draft-' || i),
                    'fields', json_object('heading', 'Draft ' || i, 'summary', 'nothing here', 'publishedOn', '2027-01-01')),
                'seed', 'etag-' || i FROM n;
            """));
    }

    [Fact]
    public async Task The_preview_stack_matches_the_newest_1000_documents_and_filters_before_reading_texts()
    {
        await using var host = await Hosts.StartAsync();
        await SeedAsync(host);
        const string rare = "00000000-0000-7000-8000-000000000001";
        var engine = host.Services.GetRequiredService<QueryEngine>();
        // The reader is public: a preview token sees every visibility, so this stack read uses the anonymous reader to
        // hold the visibility filter beside the type and where filters the batch text reads apply.
        var scope = new ReadScope(new StackSource([StackSource.SharedLayer]), engine.Schema.FindSite("docs")!, Reader.Anonymous);
        var where = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-01-01" } };

        async Task<List<string>> FindAsync(string q, bool prefix = false)
        {
            var result = await engine.SearchAsync(scope, new SearchRequest { Q = q, Type = "article", Where = where, Limit = 50, Prefix = prefix }, Ct);
            Assert.Null(result.Problem);
            return Ids(result.Body!);
        }

        async Task<List<string>> FindAllAsync(string q)
        {
            var ids = new List<string>();
            string? cursor = null;
            do
            {
                var result = await engine.SearchAsync(scope, new SearchRequest { Q = q, Type = "article", Where = where, Limit = 500, Cursor = cursor }, Ct);
                Assert.Null(result.Problem);
                ids.AddRange(Ids(result.Body!));
                cursor = (string?)result.Body!["next"];
            }
            while (cursor is not null);
            return ids;
        }

        Assert.Equal([rare], await FindAsync("quokkax"));
        Assert.Equal([rare], await FindAsync("quokk", prefix: true));
        Assert.Equal([rare], await FindAsync("-filler"));

        // All 1,005 admitted fillers match, and the newest 1,000 are ranked.
        var fillers = await FindAllAsync("filler");
        Assert.Equal(1000, fillers.Count);
        Assert.DoesNotContain("01990000-0000-7000-8000-000000000001", fillers);
        Assert.Contains("01990000-0000-7000-8000-000000001005", fillers);
        // Counting the matches finds the 1,001st, so it says there are more than 1,000; an offset past them is empty.
        var counted = await engine.SearchAsync(scope, new SearchRequest { Q = "filler", Type = "article", Where = where, Limit = 50, Count = true }, Ct);
        Assert.Equal(("moreThan", 1000L), ((string?)counted.Body!["totalKind"], (long?)counted.Body["total"]));
        var past = await engine.SearchAsync(scope, new SearchRequest { Q = "filler", Type = "article", Where = where, Limit = 50, Offset = 1000, Count = true }, Ct);
        Assert.Empty(Ids(past.Body!));
        Assert.Null(past.Body!["next"]);
        Assert.Equal(("moreThan", 1000L), ((string?)past.Body["totalKind"], (long?)past.Body["total"]));
    }

    /// <summary>
    /// Published and draft matches share the newest 1,000 cap and its count: exactly 1,000 together are exact, and one
    /// more match makes it moreThan.
    /// </summary>
    [Fact]
    public async Task A_preview_stack_counts_published_and_draft_matches_on_both_sides_of_the_cap()
    {
        await using var host = await Hosts.StartAsync();
        const string seed = """'{"kind":"system","id":"seed"}'""";
        await SeedTinyDraftsAsync(host, 500);
        await Database.ExecuteAsync(host, TestDb.Either($$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT ('01981000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb
            FROM generate_series(1, 500) n;
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', ('01981000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', 'article',
                jsonb_build_object('id', '01981000-0000-7000-8000-' || lpad(n::text, 12, '0'), 'type', 'article', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'Published Draft ' || n, 'url', '/en/pub-draft-' || n),
                    'fields', jsonb_build_object('heading', 'Published Draft ' || n, 'summary', 'draft', 'publishedOn', '2027-01-01')),
                'seed', '2026-01-01T00:00:00.000000Z', 'etag-pub-draft-' || n
            FROM generate_series(1, 500) n;
            """, $$"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 500)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('01981000-0000-7000-8000-%012d', i), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}} FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 500)
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', printf('01981000-0000-7000-8000-%012d', i), 'en', 'article',
                json_object('id', printf('01981000-0000-7000-8000-%012d', i), 'type', 'article', 'locale', 'en',
                    'sys', json_object('title', 'Published Draft ' || i, 'url', '/en/pub-draft-' || i),
                    'fields', json_object('heading', 'Published Draft ' || i, 'summary', 'draft', 'publishedOn', '2027-01-01')),
                'seed', '2026-01-01T00:00:00.000000Z', 'etag-pub-draft-' || i FROM n;
            """));
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var scope = new ReadScope(new StackSource([StackSource.SharedLayer]), engine.Schema.FindSite("docs")!, Reader.Anonymous);
        async Task<(int Items, long? Total, string? Kind)> CountAsync()
        {
            var result = await engine.SearchAsync(scope, new SearchRequest { Q = "draft", Type = "article", Limit = 50, Count = true }, Ct);
            Assert.Null(result.Problem);
            Assert.Equal(50, Ids(result.Body!).Count);
            return (50, (long?)result.Body!["total"], (string?)result.Body["totalKind"]);
        }
        Assert.Equal((50, 1000L, "exact"), await CountAsync());

        // One more published match takes it over the cap.
        await Database.ExecuteAsync(host, TestDb.Either($$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            VALUES ('01981000-0000-7000-8000-000000000501'::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb);
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            VALUES ('docs', '01981000-0000-7000-8000-000000000501'::uuid, 'en', 'article',
                jsonb_build_object('id', '01981000-0000-7000-8000-000000000501', 'type', 'article', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'Published Draft 501', 'url', '/en/pub-draft-501'),
                    'fields', jsonb_build_object('heading', 'Published Draft 501', 'summary', 'draft', 'publishedOn', '2027-01-01')),
                'seed', '2026-01-01T00:00:00.000000Z', 'etag-pub-draft-501');
            """, $$"""
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            VALUES ('01981000-0000-7000-8000-000000000501', 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}});
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            VALUES ('docs', '01981000-0000-7000-8000-000000000501', 'en', 'article',
                json_object('id', '01981000-0000-7000-8000-000000000501', 'type', 'article', 'locale', 'en',
                    'sys', json_object('title', 'Published Draft 501', 'url', '/en/pub-draft-501'),
                    'fields', json_object('heading', 'Published Draft 501', 'summary', 'draft', 'publishedOn', '2027-01-01')),
                'seed', '2026-01-01T00:00:00.000000Z', 'etag-pub-draft-501');
            """));
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        Assert.Equal((50, 1000L, "moreThan"), await CountAsync());
    }

    [Fact]
    public async Task Published_matches_and_draft_matches_share_the_newest_1000_cap()
    {
        await using var host = await Hosts.StartAsync();
        const string seed = """'{"kind":"system","id":"seed"}'""";
        const string layer = "'00000000-0000-0000-0000-000000000000'";
        await Database.ExecuteAsync(host, TestDb.Either($$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT ('01910000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb
            FROM generate_series(1, 1005) n;
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', ('01910000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', 'article',
                jsonb_build_object('id', '01910000-0000-7000-8000-' || lpad(n::text, 12, '0'), 'type', 'article', 'locale', 'en',
                    'sys', jsonb_build_object('title', 'Published matchword ' || n, 'url', '/en/pub-' || n),
                    'fields', jsonb_build_object('heading', 'Published matchword ' || n, 'summary', 'matchword', 'publishedOn', '2027-01-01')),
                'seed', '2026-01-01T00:00:00.000000Z', 'etag-pub-' || n
            FROM generate_series(1, 1005) n;
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by) VALUES
                ('019d0000-0000-7000-8000-000000000001'::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb),
                ('00000000-0000-7000-8000-000000000002'::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}::jsonb);
            INSERT INTO aronia.draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag) VALUES
                ({{layer}}::uuid, 'docs', '019d0000-0000-7000-8000-000000000001'::uuid, 'en', 'article', 'public',
                    jsonb_build_object('id', '019d0000-0000-7000-8000-000000000001', 'type', 'article', 'locale', 'en',
                        'sys', jsonb_build_object('title', 'Newest draft matchword', 'url', '/en/newest'),
                        'fields', jsonb_build_object('heading', 'Newest draft matchword', 'summary', 'matchword', 'publishedOn', '2027-01-01')),
                    'seed', 'etag-newest'),
                ({{layer}}::uuid, 'docs', '00000000-0000-7000-8000-000000000002'::uuid, 'en', 'article', 'public',
                    jsonb_build_object('id', '00000000-0000-7000-8000-000000000002', 'type', 'article', 'locale', 'en',
                        'sys', jsonb_build_object('title', 'Oldest draft matchword', 'url', '/en/oldest'),
                        'fields', jsonb_build_object('heading', 'Oldest draft matchword', 'summary', 'matchword', 'publishedOn', '2027-01-01')),
                    'seed', 'etag-oldest');
            """, $$"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1005)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('01910000-0000-7000-8000-%012d', i), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}} FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1005)
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', printf('01910000-0000-7000-8000-%012d', i), 'en', 'article',
                json_object('id', printf('01910000-0000-7000-8000-%012d', i), 'type', 'article', 'locale', 'en',
                    'sys', json_object('title', 'Published matchword ' || i, 'url', '/en/pub-' || i),
                    'fields', json_object('heading', 'Published matchword ' || i, 'summary', 'matchword', 'publishedOn', '2027-01-01')),
                'seed', '2026-01-01T00:00:00.000000Z', 'etag-pub-' || i FROM n;
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by) VALUES
                ('019d0000-0000-7000-8000-000000000001', 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}}),
                ('00000000-0000-7000-8000-000000000002', 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', {{seed}});
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag) VALUES
                ('00000000-0000-0000-0000-000000000000', 'docs', '019d0000-0000-7000-8000-000000000001', 'en', 'article', 'public',
                    json_object('id', '019d0000-0000-7000-8000-000000000001', 'type', 'article', 'locale', 'en',
                        'sys', json_object('title', 'Newest draft matchword', 'url', '/en/newest'),
                        'fields', json_object('heading', 'Newest draft matchword', 'summary', 'matchword', 'publishedOn', '2027-01-01')),
                    'seed', 'etag-newest'),
                ('00000000-0000-0000-0000-000000000000', 'docs', '00000000-0000-7000-8000-000000000002', 'en', 'article', 'public',
                    json_object('id', '00000000-0000-7000-8000-000000000002', 'type', 'article', 'locale', 'en',
                        'sys', json_object('title', 'Oldest draft matchword', 'url', '/en/oldest'),
                        'fields', json_object('heading', 'Oldest draft matchword', 'summary', 'matchword', 'publishedOn', '2027-01-01')),
                    'seed', 'etag-oldest');
            """));
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var scope = new ReadScope(new StackSource([StackSource.SharedLayer]), engine.Schema.FindSite("docs")!, Reader.Anonymous);
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var result = await engine.SearchAsync(scope, new SearchRequest { Q = "matchword", Type = "article", Limit = 500, Cursor = cursor }, Ct);
            Assert.Null(result.Problem);
            ids.AddRange(Ids(result.Body!));
            cursor = (string?)result.Body!["next"];
        }
        while (cursor is not null);
        Assert.Equal(1000, ids.Count);
        Assert.Contains("019d0000-0000-7000-8000-000000000001", ids);
        Assert.DoesNotContain("00000000-0000-7000-8000-000000000002", ids);
        var counted = await engine.SearchAsync(scope, new SearchRequest { Q = "matchword", Type = "article", Limit = 50, Count = true }, Ct);
        Assert.Equal(("moreThan", 1000L), ((string?)counted.Body!["totalKind"], (long?)counted.Body["total"]));
    }

    [Fact]
    public async Task The_whole_preview_stack_search_shares_one_deadline()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres statement_timeout; SQLite reads happen in process.");
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:StatementTimeout"] = "00:00:30" });
        await SeedTinyDraftsAsync(host, 450);
        var store = (PostgresQueryStore)host.Services.GetRequiredService<PostgresStorage>().Query;
        var elapsed = TimeSpan.Zero;
        store.SearchElapsed = () => elapsed;
        store.AfterStackBatch = () => elapsed = TimeSpan.FromSeconds(31);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);
        (await host.Query.GetJson("search?site=docs&type=article&q=nomatchword&limit=20", PreviewTests.With(token)))
            .Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "queryTimeout");

        // The next search is unharmed: the setting was local to the transaction and left with it.
        store.SearchElapsed = null;
        store.AfterStackBatch = null;
        (await host.Query.GetJson("search?site=docs&type=article&q=nomatchword&limit=20", PreviewTests.With(token)))
            .Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_zero_preview_stack_statement_timeout_is_off()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres statement_timeout; SQLite reads happen in process.");
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:StatementTimeout"] = "00:00:00" });
        await SeedTinyDraftsAsync(host, 450);
        var store = (PostgresQueryStore)host.Services.GetRequiredService<PostgresStorage>().Query;
        var elapsed = TimeSpan.Zero;
        store.SearchElapsed = () => elapsed;
        store.AfterStackBatch = () => elapsed = TimeSpan.FromSeconds(2);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);
        (await host.Query.GetJson("search?site=docs&type=article&q=nomatchword&limit=20", PreviewTests.With(token)))
            .Expect(HttpStatusCode.OK);
    }
}
