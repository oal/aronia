using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Query;
using Aronia.Search;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Fixes from the M4-B verification: batch caching with tokens, statement timeouts, the search candidate cap, token cascade, fts_config rebuilds, type literals.</summary>
public sealed class QueryM4BFixTests
{
    private static void Bearer(HttpRequestMessage r, string token) => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static string Batch(JsonObject batch) => "batch?q=" + Uri.EscapeDataString(batch.ToJsonString());

    [Fact]
    public async Task A_batch_read_with_a_failing_token_or_refused_for_one_is_never_publicly_cacheable()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:PrivateSites:0"] = "main" });
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var batch = new JsonObject { ["authors"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "docs", ["type"] = "author" } } };

        var invalid = (await host.Query.GetJson(Batch(batch), r => Bearer(r, "arr_this_token_does_not_exist_at_all"))).Expect(HttpStatusCode.OK);
        Assert.Equal("invalidToken", (string?)invalid.Json["authors"]!["reason"]);
        Assert.False(invalid.Response.Headers.CacheControl!.Public);
        Assert.True(invalid.Response.Headers.CacheControl.Private);

        // A private site without a token: the sub-query is refused, and the response depends on who asks.
        var refused = new JsonObject { ["main"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "author" } } };
        var anonymous = (await host.Query.GetJson(Batch(refused))).Expect(HttpStatusCode.OK);
        Assert.Equal("missingToken", (string?)anonymous.Json["main"]!["reason"]);
        Assert.False(anonymous.Response.Headers.CacheControl!.Public);

        // Without a token and with nothing refused, a batch stays publicly cacheable.
        Assert.True((await host.Query.GetJson(Batch(batch))).Expect(HttpStatusCode.OK).Response.Headers.CacheControl!.Public);
    }

    [Fact]
    public async Task A_query_api_read_longer_than_the_statement_timeout_is_a_typed_problem()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Makes the read slow with a Postgres table lock (SQLite's twin: ReadLimitTests).");
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:StatementTimeout"] = "00:00:00.300" });
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // Another session holds the documents table, so the read waits until its statement timeout cancels it.
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var command = new NpgsqlCommand("LOCK TABLE aronia.published_documents IN ACCESS EXCLUSIVE MODE", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        (await host.Query.GetJson("entries?site=docs&type=author")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "queryTimeout");
        var batch = new JsonObject
        {
            ["a"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "docs", ["type"] = "author" } },
            ["b"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "docs", ["type"] = "article" } },
        };
        var reply = (await host.Query.GetJson(Batch(batch))).Expect(HttpStatusCode.OK);
        Assert.Equal("queryTimeout", (string?)reply.Json["a"]!["reason"]);
        Assert.Equal("queryTimeout", (string?)reply.Json["b"]!["reason"]);
        Assert.NotNull(reply.Header("Aronia-Schema"));
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        (await host.Query.GetJson("entries?site=docs&type=author")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_search_matching_most_of_the_site_ranks_only_the_newest_candidates()
    {
        await using var host = await Hosts.StartAsync();
        await Database.ExecuteAsync(host, TestDb.Either("""
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), 'article', 'docs', 'active', now(), '{"kind":"system","id":"seed"}' FROM generate_series(1, 1100) RETURNING id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', id, 'en', 'article', jsonb_build_object('sys', jsonb_build_object('title', 'Common words everywhere'), 'fields', jsonb_build_object('heading', 'Common words everywhere')),
                   'seed', now(), 'seed'
            FROM e
            """, """
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            WITH n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1100)
            SELECT uuidv7(), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}' FROM n;
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', id, 'en', 'article', '{"sys":{"title":"Common words everywhere"},"fields":{"heading":"Common words everywhere"}}', 'seed', '2026-01-01T00:00:00.000000Z', 'seed'
            FROM entries WHERE created_by ->> 'id' = 'seed'
            """));
        // Bulk seeds write the find keys of what they made, as the store does at commit (they have no parts, so none here).
        await Database.ExecuteAsync(host, TestDb.Either("SELECT aronia.refresh_entry_find_keys(ARRAY(SELECT id FROM aronia.entries WHERE created_by ->> 'id' = 'seed'), '{}')", "SELECT 1"));
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(TestContext.Current.CancellationToken);
        var found = 0;
        string? cursor = null;
        do
        {
            var page = (await host.Query.GetJson("search?site=docs&q=common&limit=500" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)))).Expect(HttpStatusCode.OK).Json;
            found += page["items"]!.AsArray().Count;
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(1000, found);
    }

    [Fact]
    public async Task Revoking_a_token_revokes_the_preview_tokens_it_created()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var created = (await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Mine" })).Expect(HttpStatusCode.Created).Json;
        using var mine = host.CreateAuthoringClient((string)created["secret"]!);
        var preview = (string)(await mine.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json["secret"]!;
        // Created by the development token (no token id): unaffected.
        var other = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Expect(HttpStatusCode.Created).Json["secret"]!;
        (await host.Query.GetJson("sites/main/resolve?path=/", r => Bearer(r, preview))).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"tokens/{(string)created["token"]!["id"]!}/revoke")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson("sites/main/resolve?path=/", r => Bearer(r, preview))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenRevoked");
        (await host.Query.GetJson("sites/main/resolve?path=/", r => Bearer(r, other))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Changing_a_locales_text_search_configuration_rebuilds_the_search_documents()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("riding", "Riding bikes", author));
        var indexer = host.Services.GetRequiredService<SearchIndexer>();
        await indexer.RunAsync(TestContext.Current.CancellationToken);
        // english stems "riding" to "ride"; simple doesn't.
        Assert.Single(Ids((await host.Query.GetJson("search?site=docs&q=ride")).Expect(HttpStatusCode.OK).Json));

        await Database.ExecuteAsync(host, "UPDATE aronia.locales SET fts_config = 'simple' WHERE code = 'en'");
        await indexer.RunAsync(TestContext.Current.CancellationToken);
        Assert.Empty(Ids((await host.Query.GetJson("search?site=docs&q=ride")).Expect(HttpStatusCode.OK).Json));
        Assert.Single(Ids((await host.Query.GetJson("search?site=docs&q=riding")).Expect(HttpStatusCode.OK).Json));
        Assert.False(await host.Services.GetRequiredService<IStorage>().Query.RebuildSearchIfConfigurationChangedAsync(
            QueryEngine.SearchFields(host.Services.GetRequiredService<QueryEngine>().Schema), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_change_of_the_search_rules_stamp_builds_the_search_documents_again()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("riding", "Riding bikes", author));
        var store = host.Services.GetRequiredService<IStorage>().Query;
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var fields = QueryEngine.SearchFields(schema);
        var now = DateTimeOffset.UtcNow;
        Assert.True(await store.RebuildSearchIfConfigurationChangedAsync(fields, now, TestContext.Current.CancellationToken));
        Assert.False(await store.RebuildSearchIfConfigurationChangedAsync(fields, now, TestContext.Current.CancellationToken));
        // One deploy adding a searchable field changes the stamp; an older host may have left the old stamp behind.
        var changed = fields.WithoutField("article", "summary");
        Assert.True(await store.RebuildSearchIfConfigurationChangedAsync(changed, now, TestContext.Current.CancellationToken));
        Assert.False(await store.RebuildSearchIfConfigurationChangedAsync(changed, now, TestContext.Current.CancellationToken));
        // A fingerprint an older Aronia wrote (locales only, no rules stamp) is rebuilt too.
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.system_keys SET value = (SELECT convert_to(coalesce(string_agg(code || '=' || fts_config::text, ',' ORDER BY code), ''), 'UTF8') FROM aronia.locales) WHERE name = 'search.fts'",
            "UPDATE system_keys SET value = CAST((SELECT group_concat(x, ',') FROM (SELECT code || '=' || fts_config AS x FROM locales ORDER BY code)) AS BLOB) WHERE name = 'search.fts'"));
        Assert.True(await store.RebuildSearchIfConfigurationChangedAsync(fields, now, TestContext.Current.CancellationToken));
        Assert.False(await store.RebuildSearchIfConfigurationChangedAsync(fields, now, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_listing_over_a_fallback_chain_finds_a_type_whose_key_contains_type()
    {
        await using var host = await Hosts.StartAsync();
        var id = Guid.CreateVersion7();
        await Database.ExecuteAsync(host, $$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by) VALUES ('{{id}}', 'prototype', 'docs', 'active', now(), '{"kind":"system","id":"seed"}'::jsonb);
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            VALUES ('docs', '{{id}}', 'en', 'prototype', '{"fields": {} }', 'seed', now(), 'seed');
            """);
        var store = host.Services.GetRequiredService<IStorage>().Query;
        foreach (var chain in new[] { new[] { "en" }, ["nb", "en"] })
        {
            var page = await store.QueryDocumentsAsync(new DocumentQuery(ReadSource.Published, "docs", chain, ["prototype"], null, [], null, 10), TestContext.Current.CancellationToken);
            Assert.True(page.Items.Count == 1 && page.Items[0].EntryId == id, string.Join(",", chain));
        }
    }

    [Fact]
    public async Task A_search_where_filters_before_the_newest_candidates_are_chosen()
    {
        await using var host = await Hosts.StartAsync();
        const string old = "00000000-0000-7000-8000-000000000001";
        await Database.ExecuteAsync(host, TestDb.Either($$$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            VALUES ('{{{old}}}'::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}');
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT ('01990000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}'
                FROM generate_series(1, 1100) AS n RETURNING id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', id, 'en', 'article',
                   jsonb_build_object('id', id::text, 'type', 'article', 'locale', 'en', 'sys', jsonb_build_object('title', 'Common words'),
                       'fields', jsonb_build_object('heading', 'Common words', 'summary', 'Common words', 'publishedOn', '2027-01-01')),
                   'seed', '2026-01-01T00:00:00.000000Z', 'seed'
            FROM e;
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            VALUES ('docs', '{{{old}}}'::uuid, 'en', 'article',
                    '{"id":"{{{old}}}","type":"article","locale":"en","sys":{"title":"Common words"},"fields":{"heading":"Common words","summary":"Common words","publishedOn":"2020-01-01"}}'::jsonb,
                    'seed', '2026-01-01T00:00:00.000000Z', 'seed');
            """, $$$"""
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            VALUES ('{{{old}}}', 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}');
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1100)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('01990000-0000-7000-8000-%012d', i), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}' FROM n;
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', id, 'en', 'article',
                   json_object('id', id, 'type', 'article', 'locale', 'en', 'sys', json_object('title', 'Common words'),
                       'fields', json_object('heading', 'Common words', 'summary', 'Common words', 'publishedOn', '2027-01-01')),
                   'seed', '2026-01-01T00:00:00.000000Z', 'seed'
            FROM entries WHERE created_by ->> 'id' = 'seed' AND id <> '{{{old}}}';
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            VALUES ('docs', '{{{old}}}', 'en', 'article',
                    '{"id":"{{{old}}}","type":"article","locale":"en","sys":{"title":"Common words"},"fields":{"heading":"Common words","summary":"Common words","publishedOn":"2020-01-01"}}',
                    'seed', '2026-01-01T00:00:00.000000Z', 'seed');
            """));
        // Bulk seeds write the find keys of what they made, as the store does at commit (they have no parts, so none here).
        await Database.ExecuteAsync(host, TestDb.Either("SELECT aronia.refresh_entry_find_keys(ARRAY(SELECT id FROM aronia.entries WHERE created_by ->> 'id' = 'seed'), '{}')", "SELECT 1"));
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(TestContext.Current.CancellationToken);

        // Without a where, the oldest match is past the 1,000 candidates the search ranks.
        var found = 0;
        var sawOld = false;
        string? cursor = null;
        do
        {
            var page = (await host.Query.GetJson("search?site=docs&type=article&q=common&limit=500" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)))).Expect(HttpStatusCode.OK).Json;
            var ids = Ids(page);
            found += ids.Count;
            sawOld |= ids.Contains(old);
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(1000, found);
        Assert.False(sawOld);

        // The filter is part of choosing the candidates, so the older match isn't lost.
        var filtered = (await host.Query.GetJson("search?site=docs&type=article&q=common&limit=50&where[publishedOn][lt]=2021-01-01")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([old], Ids(filtered));
        var many = (await host.Query.GetJson("search?site=docs&type=article&q=common&limit=50&where[publishedOn][gte]=2027-01-01")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(50, Ids(many).Count);
        Assert.DoesNotContain(old, Ids(many));
    }

    private static List<string> Ids(JsonObject list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];
}
