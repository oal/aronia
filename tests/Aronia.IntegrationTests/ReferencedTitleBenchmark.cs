using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Search;
using Aronia.Sqlite;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Renaming, moving and republishing a target with <c>ARONIA_PERF_ENTRIES</c> referrers (default 10,000), on both
/// storages. Reports the statements, the publish time and the time until the search index is current. Runs only with
/// <c>ARONIA_PERF=1</c>. The numbers go in the pull request; docs/perf holds only what scripts/perf writes.
/// </summary>
public sealed class ReferencedTitleBenchmark(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly StringBuilder _report = new();

    private void Line(string text)
    {
        output.WriteLine(text);
        _report.AppendLine(text);
    }

    private static string Ms(double milliseconds) => milliseconds.ToString("F1", CultureInfo.InvariantCulture);

    private static async Task<long> StatementsAsync(AroniaTestHost host, Func<Task> act)
    {
        if (SqliteTestStorage.Selected)
        {
            var storage = host.Services.GetRequiredService<SqliteStorage>();
            var before = storage.StatementCount;
            await act();
            return storage.StatementCount - before;
        }
        return await DerivedDraftRouteTests.RoundTripsAsync(host, act);
    }

    private static Task<string?> StampAsync(AroniaTestHost host, string sql, params object[] args) =>
        Database.ScalarTextAsync(host, sql, args);

    private static async Task SeedReferrersAsync(AroniaTestHost host, int count, string author, string page, string schemaHash)
    {
        var escaped = schemaHash.Replace("'", "''", StringComparison.Ordinal);
        var authorId = author.ToLowerInvariant();
        var pageId = page.ToLowerInvariant();
        var postgres = $$"""
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, revision)
            SELECT ('019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'article', 'docs', 'active', '2026-01-01T00:00:00Z',
                   '{"kind":"system","id":"seed"}'::jsonb, 1
            FROM generate_series(1, {{count}}) n;
            INSERT INTO aronia.parts (entry_id, locale, created_at, updated_at, revision)
            SELECT ('019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', 1
            FROM generate_series(1, {{count}}) n;
            INSERT INTO aronia.versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at)
            SELECT ('019b0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, ('019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid,
                   '', 1, 'published', '{}'::jsonb, '{{escaped}}', '{"kind":"system","id":"seed"}'::jsonb, '2026-01-01T00:00:00Z'
            FROM generate_series(1, {{count}}) n;
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag)
            SELECT 'docs', ('019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', 'article', 'public',
                   jsonb_build_object('id', '019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'), 'type', 'article', 'locale', 'en',
                       'sys', jsonb_build_object('title', 'Referrer ' || n, 'url', '/referrer-' || n),
                       'fields', jsonb_build_object('heading', 'Referrer ' || n, 'summary', 'Referrer own text ' || n,
                           'author', jsonb_build_object('id', '{{authorId}}', 'type', 'author'),
                           'related', jsonb_build_object('id', '{{pageId}}', 'type', 'landingPage'))),
                   '{{escaped}}', '2026-01-01T00:00:00Z', 'bench-' || n
            FROM generate_series(1, {{count}}) n;
            INSERT INTO aronia.reference_index (from_entry_id, from_locale, from_version_id, from_changeset_id, draft, published, field_path, to_entry_id, kind, required, latest)
            SELECT ('019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', ('019b0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid,
                   NULL, false, true, 'author', '{{authorId}}', 'ref', true, true
            FROM generate_series(1, {{count}}) n;
            INSERT INTO aronia.reference_index (from_entry_id, from_locale, from_version_id, from_changeset_id, draft, published, field_path, to_entry_id, kind, required, latest)
            SELECT ('019a0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'en', ('019b0000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid,
                   NULL, false, true, 'related', '{{pageId}}', 'ref', false, true
            FROM generate_series(1, {{count}}) n;
            ANALYZE aronia.entries, aronia.versions, aronia.published_documents, aronia.search_documents;
            """;
        var sqlite = $$"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
            SELECT printf('019a0000-0000-7000-8000-%012d', i), 'article', 'docs', 'active', '2026-01-01T00:00:00.000000Z',
                   '{"kind":"system","id":"seed"}', 1 FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO parts (entry_id, locale, created_at, updated_at, revision)
            SELECT printf('019a0000-0000-7000-8000-%012d', i), '', '2026-01-01T00:00:00.000000Z', '2026-01-01T00:00:00.000000Z', 1 FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at)
            SELECT printf('019b0000-0000-7000-8000-%012d', i), printf('019a0000-0000-7000-8000-%012d', i),
                   '', 1, 'published', '{}', '{{escaped}}', '{"kind":"system","id":"seed"}', '2026-01-01T00:00:00.000000Z' FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag)
            SELECT 'docs', printf('019a0000-0000-7000-8000-%012d', i), 'en', 'article', 'public',
                   json_object('id', printf('019a0000-0000-7000-8000-%012d', i), 'type', 'article', 'locale', 'en',
                       'sys', json_object('title', 'Referrer ' || i, 'url', '/referrer-' || i),
                       'fields', json_object('heading', 'Referrer ' || i, 'summary', 'Referrer own text ' || i,
                           'author', json_object('id', '{{authorId}}', 'type', 'author'),
                           'related', json_object('id', '{{pageId}}', 'type', 'landingPage'))),
                   '{{escaped}}', '2026-01-01T00:00:00.000000Z', 'bench-' || i
            FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO reference_index (from_entry_id, from_locale, from_version_id, from_changeset_id, draft, published, field_path, to_entry_id, kind, required, latest)
            SELECT printf('019a0000-0000-7000-8000-%012d', i), 'en', printf('019b0000-0000-7000-8000-%012d', i),
                   NULL, 0, 1, 'author', '{{authorId}}', 'ref', 1, 1 FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {{count}})
            INSERT INTO reference_index (from_entry_id, from_locale, from_version_id, from_changeset_id, draft, published, field_path, to_entry_id, kind, required, latest)
            SELECT printf('019a0000-0000-7000-8000-%012d', i), 'en', printf('019b0000-0000-7000-8000-%012d', i),
                   NULL, 0, 1, 'related', '{{pageId}}', 'ref', 0, 1 FROM n;
            """;
        await using var db = await TestDb.OpenAsync(host);
        await using var transaction = await db.BeginAsync();
        await db.ExecuteAsync(db.Of(postgres, sqlite));
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task Renaming_moving_and_publishing_targets_with_ten_thousand_referrers()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure referenced titles at size.");
        var count = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), out var given) && given > 0 ? given : 10_000;
        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "article", "author")["searchable"] = "B";
            EditedModel.Field(m, "article", "related")["searchable"] = "D";
        });
        await using var host = await EditedModel.StartAsync();
        var storageName = SqliteTestStorage.Selected ? "SQLite" : "Postgres";
        var owner = await Entries.CreateAndPublishAsync(host, Entries.Author("Owner"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var panel = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("panel", "Panel", site: "docs", parent: root));
        var other = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", "Other", site: "docs", parent: root));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("target", "Target Title", site: "docs", parent: panel));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Author One"));
        var schemaHash = await Database.ScalarTextAsync(host, "SELECT schema_hash FROM aronia.published_documents WHERE entry_id = $1 LIMIT 1", Guid.Parse(root))
            ?? throw new InvalidOperationException("The root has no published document.");
        var seeded = Stopwatch.StartNew();
        await SeedReferrersAsync(host, count, author, page, schemaHash);
        Line($"Storage: {storageName}; seeded {count:N0} referrers in {seeded.Elapsed.TotalSeconds:F1} s");

        var indexer = host.Services.GetRequiredService<SearchIndexer>();
        var built = Stopwatch.StartNew();
        await indexer.RebuildAsync(Ct);
        await host.WaitForEventsAsync(Ct);
        await indexer.RunAsync(Ct);
        await indexer.RunAsync(Ct);
        Line($"Built the search documents in {built.Elapsed.TotalSeconds:F1} s: {await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE referenced_titles IS NOT NULL AND referenced_titles <> ''"):N0} with referenced titles");

        Line("");
        Line("| Change | Publish statements | Publish time (ms) | Indexer statements | Time until the index is current (ms) | Referrers rewritten |");
        Line("|---|---|---|---|---|---|");
        const string prefix = "019a0000-0000-7000-8000-";
        async Task MeasureAsync(string what, string target, Func<Task> change)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            var targetBefore = await StampAsync(host, "SELECT CAST(indexed_at AS TEXT) FROM aronia.search_documents WHERE entry_id = $1 AND locale = 'en' LIMIT 1", Guid.Parse(target));
            var referrerBefore = await StampAsync(host, "SELECT CAST(min(indexed_at) AS TEXT) FROM aronia.search_documents WHERE CAST(entry_id AS TEXT) LIKE $1", prefix + "%");
            Assert.NotNull(targetBefore);
            Assert.NotNull(referrerBefore);

            var started = Stopwatch.GetTimestamp();
            var publishStatements = await StatementsAsync(host, change);
            var publishElapsed = Stopwatch.GetElapsedTime(started);

            await host.WaitForEventsAsync(Ct);
            var indexStarted = Stopwatch.GetTimestamp();
            long indexStatements = 0;
            while (true)
            {
                indexStatements += await StatementsAsync(host, () => indexer.RunAsync(Ct));
                var targetAfter = await StampAsync(host, "SELECT CAST(indexed_at AS TEXT) FROM aronia.search_documents WHERE entry_id = $1 AND locale = 'en' LIMIT 1", Guid.Parse(target));
                if (targetAfter != targetBefore)
                {
                    break;
                }
                Assert.True(Stopwatch.GetElapsedTime(indexStarted).TotalSeconds < 120, $"{what}: the index didn't become current in time.");
                await Task.Delay(20, Ct);
            }
            var indexElapsed = Stopwatch.GetElapsedTime(indexStarted);
            var rewritten = await Database.ScalarAsync(host,
                "SELECT count(*) FROM aronia.search_documents WHERE CAST(entry_id AS TEXT) LIKE $1 AND CAST(indexed_at AS TEXT) <> $2", prefix + "%", referrerBefore!);
            Line($"| {what} | {publishStatements} | {Ms(publishElapsed.TotalMilliseconds)} | {indexStatements} | {Ms(indexElapsed.TotalMilliseconds)} | {rewritten:N0} of {count:N0} |");
        }

        await MeasureAsync("Rename the author (a new title)", author, async () =>
        {
            (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Author Two" } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        });
        Assert.Equal(count, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE CAST(entry_id AS TEXT) LIKE $1 AND referenced_titles <> ''", prefix + "%"));

        await MeasureAsync("Move the target page (no title change)", page, async () =>
            (await Routes.MoveAsync(host, page, new JsonObject { ["parent"] = other })).Expect(HttpStatusCode.OK));

        await MeasureAsync("Publish a change to the author's text only", author, async () =>
        {
            (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["bio"] = "Only the bio changed" } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        });

        Line("");
        Line("Referrers still found by their target's title: " + await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE CAST(entry_id AS TEXT) LIKE $1 AND referenced_titles <> ''", prefix + "%"));
        EditedModel.Use(_ => { });
    }
}
