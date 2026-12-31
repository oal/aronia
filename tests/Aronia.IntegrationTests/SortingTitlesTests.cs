using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Titles sort by the language's alphabet (#497, docs/spec/05-storage.md#sort-keys-497): the fixture lists through a published listing, a
/// preview stack and entries.find; paging in both directions over mixed languages, ties, long titles and untitled
/// entries; cursor keys; and the startup rebuild of missing keys.
/// </summary>
public sealed class SortingTitlesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }

    private static IReadOnlyList<(string Name, string Locale, string[] Words)> Lists()
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "tests", "fixtures", "sorting", "words.json")))!;
        return [.. json["lists"]!.AsArray().Select(list => (
            (string)list!["name"]!,
            (string)list["locale"]!,
            list["words"]!.AsArray().Select(w => (string)w!).ToArray()))];
    }

    private static string LocaleKey(int index, string name, string locale) =>
        name.StartsWith("general order", StringComparison.Ordinal) ? $"und-general{index}"
        : name.StartsWith("numbers", StringComparison.Ordinal) ? $"und-numbers{index}"
        : locale;

    private static string ActorJson => """{"kind":"system","id":"seed","client":null}""";

    private static string DocumentJson(Guid id, string type, string locale, string? title) =>
        new JsonObject
        {
            ["id"] = id.ToString(),
            ["type"] = type,
            ["locale"] = locale,
            ["sys"] = new JsonObject { ["title"] = title },
            ["fields"] = title is null ? new JsonObject() : new JsonObject { ["name"] = title },
        }.ToJsonString();

    private static async Task InsertEntryAsync(TestDb db, Guid id, string type, string locale, string? title)
    {
        await db.ExecuteAsync(
            "INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1, $2, NULL, 'active', '2027-01-01T00:00:00.000000Z', $3::jsonb, 1)",
            id, type, ActorJson);
        var document = DocumentJson(id, type, locale, title);
        var sortKeys = DocumentSortKeys.ToJson(title, locale);
        await db.ExecuteAsync(db.Of(
            "INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES (NULL, $1, $2, $3, $4::jsonb, 'seed', '2027-01-01T00:00:00.000000Z', $5, $6::jsonb)",
            "INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES (NULL, $1, $2, $3, $4, 'seed', '2027-01-01T00:00:00.000000Z', $5, $6)"),
            id, locale, type, document, id.ToString(), sortKeys);
        var key = DocumentSortKeys.TitleKey(title, locale);
        await InsertFindKeyAsync(db, id, type, locale, key);
        await InsertFindKeyAsync(db, id, type, "", key);
    }

    private static async Task InsertFindKeyAsync(TestDb db, Guid id, string type, string locale, string? key)
    {
        var keySql = key is null ? "NULL" : "$5";
        var sql = $"""
            INSERT INTO entry_find_keys (entry_id, shared, locale, type, site_id, lifecycle, status, title_key, default_title_key, edited_at, editor, tree_parent, tree_key)
            VALUES ($1, $2, $3, $4, NULL, 'active', 'published', {keySql}, {keySql}, '2027-01-01T00:00:00.000000Z', NULL, NULL, NULL)
            """;
        if (key is null)
        {
            await db.ExecuteAsync(sql, id, true, locale, type);
        }
        else
        {
            await db.ExecuteAsync(sql, id, true, locale, type, key);
        }
    }

    [Fact]
    public async Task Word_fixture_lists_sort_through_a_published_listing_a_preview_stack_and_entries_find()
    {
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var lists = Lists();
        // One unique type per list so entries.find without a locale can still ask one list.
        var seeded = new List<(string Type, string Locale, Guid[] Ids, string[] Words, Dictionary<Guid, string> Titles)>();
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            for (var i = 0; i < lists.Count; i++)
            {
                var (name, _, words) = lists[i];
                var locale = LocaleKey(i, name, lists[i].Locale);
                var type = $"sortlist{i}";
                var ids = new Guid[words.Length];
                var titles = new Dictionary<Guid, string>();
                for (var w = 0; w < words.Length; w++)
                {
                    ids[w] = Guid.NewGuid();
                    titles[ids[w]] = words[w];
                    await InsertEntryAsync(db, ids[w], type, locale, words[w]);
                }
                seeded.Add((type, locale, ids, words, titles));
            }
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }

        await using (var session = await storage.BeginReadAsync(Ct))
        {
            foreach (var (type, locale, ids, words, _) in seeded)
            {
                // A published listing, ascending and descending, in the document's own language.
                async Task<string[]> ListingAsync(ReadSource source, bool descending)
                {
                    var sort = QueryParser.ParseSort(descending ? "-title" : "title", []);
                    var query = new DocumentQuery(source, "main", [locale], [type], null, sort, null, words.Length + 1) { EntryIds = ids };
                    var page = await storage.Query.QueryDocumentsAsync(query, Ct);
                    return [.. page.Items.Select(h => h.EntryId.ToString())];
                }
                var expected = ids.Select(id => id.ToString()).ToArray();
                Assert.Equal(expected, await ListingAsync(PublishedSource.Published, descending: false));
                Assert.Equal(expected.Reverse(), await ListingAsync(PublishedSource.Published, descending: true));
                // A preview stack over the same documents.
                var stack = new StackSource([Guid.Empty]);
                Assert.Equal(expected, await ListingAsync(stack, descending: false));
                Assert.Equal(expected.Reverse(), await ListingAsync(stack, descending: true));

                // entries.find with the locale chosen and without one (the entry's own/default title key).
                async Task<string[]> FindAsync(string? wanted, bool descending)
                {
                    var query = new EntryFindQuery(null, words.Length + 1)
                    {
                        Types = [type],
                        Locale = wanted,
                        TitleLocale = wanted,
                        VariantTypes = [type],
                        DefaultLocales = new Dictionary<string, string>(),
                        SharedDefaultLocale = locale,
                        Sort = EntrySorts.Title,
                        Descending = descending,
                    };
                    var rows = await session.Content.FindEntriesAsync(query, Ct);
                    return [.. rows.Select(r => r.Id.ToString())];
                }
                Assert.Equal(expected, await FindAsync(locale, descending: false));
                Assert.Equal(expected.Reverse(), await FindAsync(locale, descending: true));
                Assert.Equal(expected, await FindAsync(null, descending: false));
                Assert.Equal(expected.Reverse(), await FindAsync(null, descending: true));
            }
        }
    }

    [Fact]
    public async Task Fixture_words_sort_in_entries_find_in_a_changeset_with_and_without_a_locale()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var words = Lists().Single(list => list.Name.StartsWith("English", StringComparison.Ordinal)).Words;
        var changeset = await Cs.CreateAsync(host, "Words");
        var ids = new List<string>();
        for (var i = 0; i < words.Length; i++)
        {
            var body = Entries.Article($"word-{i}", words[i], author, parent: root);
            body["changeset"] = changeset;
            ids.Add(await Entries.CreateAsync(host, body));
        }
        async Task<string[]> OrderAsync(string query, bool descending)
        {
            var items = (await host.Authoring.GetJson($"entries?site=docs&type=article&changeset={changeset}&sort={(descending ? "-" : "")}title&limit=100{query}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return [.. items.Select(i => (string)i!["id"]!).Where(ids.Contains)];
        }
        Assert.Equal(ids, await OrderAsync("", descending: false));
        Assert.Equal(ids.AsEnumerable().Reverse(), await OrderAsync("", descending: true));
        Assert.Equal(ids, await OrderAsync("&locale=en", descending: false));
        Assert.Equal(ids.AsEnumerable().Reverse(), await OrderAsync("&locale=en", descending: true));
    }

    [Fact]
    public async Task A_changeset_title_sort_with_unprojected_titles_reads_them_in_one_statement_whatever_its_size()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips.");
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var drafts = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            drafts.Add(await Entries.CreateAsync(host, Entries.Article($"draft-{i}", $"Title {i}", author, parent: root)));
        }
        async Task<long> TripsAsync(string changeset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                (await Cs.PatchAsync(host, drafts[i], changeset, new JsonObject { ["heading"] = $"Alpha {i}" }, "en")).Expect(HttpStatusCode.OK);
            }
            Assert.Equal(0L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_documents WHERE layer_id = $1::uuid", Guid.Parse(changeset)));
            return await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
                (await host.Authoring.GetJson($"entries?site=docs&type=article&changeset={changeset}&sort=title&limit=1")).Expect(HttpStatusCode.OK));
        }
        var one = await Cs.CreateAsync(host, "One");
        var many = await Cs.CreateAsync(host, "Many");
        Assert.Equal(await TripsAsync(one, 1), await TripsAsync(many, 20));
    }

    [Fact]
    public async Task Paging_returns_every_row_once_in_both_directions_with_mixed_languages_ties_long_titles_and_untitled_entries()
    {
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var titles = new (string Locale, string? Title, Guid Id)[]
        {
            ("nb", "Ørsta", Guid.NewGuid()), ("en", "Orchard", Guid.NewGuid()), ("nb", "Åsen", Guid.NewGuid()),
            ("en", "Aardvark", Guid.NewGuid()), ("nb", "Aasen", Guid.NewGuid()), ("de", "Äpfel", Guid.NewGuid()),
            ("en", "Tie", Guid.NewGuid()), ("en", "Tie", Guid.NewGuid()), ("sv", "Örebro", Guid.NewGuid()),
            ("en", new string('a', 130) + "x", Guid.NewGuid()), ("en", new string('a', 130) + "y", Guid.NewGuid()),
            ("nb", null, Guid.NewGuid()), ("en", "", Guid.NewGuid()), ("fi", "Yrjö", Guid.NewGuid()),
            ("nb", "Blåbær", Guid.NewGuid()), ("en", "Chapter 2", Guid.NewGuid()), ("en", "Chapter 10", Guid.NewGuid()),
            ("nb", null, Guid.NewGuid()),
        };
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            foreach (var (locale, title, id) in titles)
            {
                var rowType = "pagemix";
                await db.ExecuteAsync(
                    "INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1, $2, NULL, 'active', '2027-01-01T00:00:00.000000Z', $3::jsonb, 1)",
                    id, rowType, ActorJson);
                await db.ExecuteAsync(db.Of(
                    "INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES (NULL, $1, $2, $3, $4::jsonb, 'seed', '2027-01-01T00:00:00.000000Z', $5, $6::jsonb)",
                    "INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES (NULL, $1, $2, $3, $4, 'seed', '2027-01-01T00:00:00.000000Z', $5, $6)"),
                    id, locale, rowType, DocumentJson(id, rowType, locale, title), id.ToString(), DocumentSortKeys.ToJson(title, locale));
                var key = DocumentSortKeys.TitleKey(title, locale);
                await InsertFindKeyAsync(db, id, rowType, "", key);
            }
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }

        // The same key order on both storages: the key as bytes, entry id as tie-break; untitled last in both directions
        // in entries.find and in listings (NULLS LAST for the listing's ascending, DESC NULLS FIRST for its descending).
        static string KeyOf(string? title, string locale) => DocumentSortKeys.TitleKey(title, locale) ?? "";
        List<Guid> Expected(bool descending, bool entriesFind)
        {
            // entries.find breaks ties by id in the sort's direction; a listing's keyset always ascends by id.
            var idOrder = entriesFind && descending ? -1 : 1;
            var present = titles.Where(t => DocumentSortKeys.TitleKey(t.Title, t.Locale) is not null).ToList();
            present.Sort((a, b) =>
            {
                var byKey = string.CompareOrdinal(KeyOf(a.Title, a.Locale), KeyOf(b.Title, b.Locale));
                if (descending)
                {
                    byKey = -byKey;
                }
                return byKey != 0 ? byKey : idOrder * string.CompareOrdinal(a.Id.ToString("D"), b.Id.ToString("D"));
            });
            var untitled = titles.Where(t => DocumentSortKeys.TitleKey(t.Title, t.Locale) is null)
                .Select(t => t.Id).ToList();
            untitled.Sort((a, b) => idOrder * string.CompareOrdinal(a.ToString("D"), b.ToString("D")));
            return entriesFind || !descending ? [.. present.Select(t => t.Id), .. untitled] : [.. untitled, .. present.Select(t => t.Id)];
        }

        var type = "pagemix";
        foreach (var descending in new[] { false, true })
        {
            // entries.find, two at a time.
            var expectedFind = Expected(descending, entriesFind: true);
            var seenFind = new List<Guid>();
            EntryFindPosition? position = null;
            while (true)
            {
                var query = new EntryFindQuery(null, 3)
                {
                    Types = [type], VariantTypes = [type], DefaultLocales = new Dictionary<string, string>(), SharedDefaultLocale = "en",
                    Sort = EntrySorts.Title, Descending = descending, After = position,
                };
                await using var session = await storage.BeginReadAsync(Ct);
                var rows = await session.Content.FindEntriesAsync(query, Ct);
                seenFind.AddRange(rows.Take(2).Select(r => r.Id));
                if (rows.Count <= 2)
                {
                    break;
                }
                position = new EntryFindPosition(null, rows[1].TitleKey ?? "", rows[1].Id);
            }
            Assert.Equal(expectedFind, seenFind);

            // The published listing, two at a time.
            var expectedListing = Expected(descending, entriesFind: false);
            var seenListing = new List<Guid>();
            KeysetPosition? after = null;
            while (true)
            {
                var sort = QueryParser.ParseSort(descending ? "-title" : "title", []);
                var query = new DocumentQuery(PublishedSource.Published, "main", ["en", "nb", "de", "sv", "fi"], [type], null, sort, null, 3)
                {
                    EntryIds = [.. titles.Select(t => t.Id)],
                    After = after,
                };
                var page = await storage.Query.QueryDocumentsAsync(query, Ct);
                seenListing.AddRange(page.Items.Take(2).Select(h => h.EntryId));
                if (page.Items.Count <= 2)
                {
                    break;
                }
                after = new KeysetPosition(page.Items[1].SortValues, page.Items[1].EntryId);
            }
            Assert.Equal(expectedListing, seenListing);
        }
    }

    [Fact]
    public async Task A_title_sort_uses_its_index()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite's plan is in ListingTests.");
        await using var host = await Hosts.StartAsync();
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            await db.ExecuteAsync("""
                CREATE TEMP TABLE seed_sort AS SELECT n, uuidv7() AS id FROM generate_series(1, 5000) n;
                INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                    SELECT id, 'landingPage', 'main', 'active', now(), '{"kind":"system","id":"seed","client":null}'::jsonb, 1 FROM seed_sort;
                INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys)
                    SELECT 'main', id, 'en', 'landingPage',
                           jsonb_build_object('id', id::text, 'type', 'landingPage', 'locale', 'en',
                               'sys', jsonb_build_object('title', 'Title ' || n), 'fields', '{}'::jsonb),
                           'seed', now(), id::text,
                           jsonb_build_object('sys.title', 'A' || lpad(n::text, 8, '0') || '!a!' || lpad(n::text, 8, '0'))
                    FROM seed_sort;
                INSERT INTO entry_find_keys (entry_id, shared, locale, type, site_id, lifecycle, status, title_key, default_title_key, edited_at, editor, tree_parent, tree_key)
                    SELECT id, true, 'en', 'landingPage', 'main', 'active', 'published',
                           'A' || lpad(n::text, 8, '0') || '!a!' || lpad(n::text, 8, '0'),
                           'A' || lpad(n::text, 8, '0') || '!a!' || lpad(n::text, 8, '0'),
                           now(), NULL, NULL, NULL
                    FROM seed_sort;
                ANALYZE published_documents;
                ANALYZE entry_find_keys;
                """);
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var setup = new Npgsql.NpgsqlCommand("SET search_path = aronia", connection))
        {
            await setup.ExecuteNonQueryAsync(Ct);
        }
        async Task<string> PlanAsync(string sql, IReadOnlyList<Npgsql.NpgsqlParameter> parameters)
        {
            await using var command = new Npgsql.NpgsqlCommand("EXPLAIN " + sql, connection);
            command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(0));
            }
            return string.Join("\n", lines);
        }
        var schema = host.Services.GetRequiredService<SchemaRegistry>().Schema;
        var type = schema.FindType("landingPage")!;
        var query = new DocumentQuery(PublishedSource.Published, "main", ["en"], ["landingPage"], null, QueryParser.ParseSort("title", [type]), null, 50)
        {
            SiteScopedOnly = true,
        };
        var (page, _, parameters) = QuerySql.Compile(query);
        Assert.Contains("published_documents_title", await PlanAsync(page, parameters), StringComparison.Ordinal);

        var find = new EntryFindQuery(null, 50)
        {
            Types = ["landingPage"], SiteId = "main", VariantTypes = ["landingPage"], Sort = EntrySorts.Title,
            Status = "published", Locale = "en",
            DefaultLocales = schema.Sites.ToDictionary(s => s.Id, s => s.DefaultLocale, StringComparer.Ordinal),
            SharedDefaultLocale = "en",
        };
        var findPlan = await PlanAsync(PostgresContentStore.FindSql(find), PostgresContentStore.FindParameters(find));
        Assert.True(findPlan.Contains("entry_find_keys_title", StringComparison.Ordinal), findPlan);
    }

    [Fact]
    public async Task Two_hosts_starting_at_once_rebuild_the_keys_once_and_a_site_only_host_waits_for_the_marker()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A second host is a second process on the database, which SQLite storage refuses.");
        await using var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
            cms.AddSite<Aronia.TestModel.MainSite>().AddSite<Aronia.TestModel.DocsSite>().Services.AddSingleton(new Aronia.AspNetCore.RenderedSite("main")));
        var (author, root) = await Entries.DocsRootAsync(host);
        await Entries.CreateAndPublishAsync(host, Entries.Article("page", "Zebra", author, parent: root));
        var schema = host.Services.GetRequiredService<SchemaRegistry>().Schema;
        var marker = DocumentSortKeys.MarkerFor(schema);
        await using (var db = await TestDb.OpenAsync(host))
        {
            await db.ExecuteAsync("SET search_path = aronia");
            await db.ExecuteAsync("UPDATE published_documents SET sort_keys = NULL");
            await db.ExecuteAsync("DELETE FROM entry_find_keys");
            await db.ExecuteAsync("DELETE FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey);
        }
        // One startup rebuild holds the lock and its transaction while a site-only host starts: until the commit it isn't ready.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var rebuilding = await storage.BeginAsync(Ct))
        {
            await rebuilding.Content.RebuildSortKeysAsync(marker, schema, Ct);
            await using var site = await host.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Roles"] = "site" });
            var follower = site.Services.GetRequiredService<SchemaFollower>();
            Assert.False(follower.Ready);
            await rebuilding.CommitAsync(Ct);
            Assert.True(await follower.FollowAsync(Ct));
            Assert.True(follower.Ready);
        }
        await using (var db = await TestDb.OpenAsync(host))
        {
            await db.ExecuteAsync("SET search_path = aronia");
            Assert.Equal(1L, await db.NumberAsync("SELECT count(*) FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey));
            Assert.Equal(0L, await db.NumberAsync("SELECT count(*) FROM published_documents WHERE sort_keys IS NULL"));
        }
        // Two hosts starting at once over a database without the marker both finish, with the keys written.
        await using (var db = await TestDb.OpenAsync(host))
        {
            await db.ExecuteAsync("SET search_path = aronia");
            await db.ExecuteAsync("UPDATE published_documents SET sort_keys = NULL");
            await db.ExecuteAsync("DELETE FROM entry_find_keys");
            await db.ExecuteAsync("DELETE FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey);
        }
        var replicas = await Task.WhenAll(host.StartReplicaAsync(), host.StartReplicaAsync());
        try
        {
            await using var db = await TestDb.OpenAsync(host);
            await db.ExecuteAsync("SET search_path = aronia");
            Assert.Equal(1L, await db.NumberAsync("SELECT count(*) FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey));
            Assert.Equal(0L, await db.NumberAsync("SELECT count(*) FROM published_documents WHERE sort_keys IS NULL"));
        }
        finally
        {
            foreach (var replica in replicas)
            {
                await replica.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Cursor_keys_are_bounded_and_an_old_sort_tag_is_bad_input()
    {
        await using var host = await Hosts.StartAsync();
        var ids = new List<string>();
        foreach (var name in new[] { "Alta", "Bergen" })
        {
            ids.Add(await Entries.CreateAndPublishAsync(host, Entries.Author(name)));
        }
        var first = (await host.Authoring.GetJson("entries?type=author&sort=title&limit=1")).Expect(HttpStatusCode.OK).Json;
        var oldCursor = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"title|Alta|{ids[0]}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        (await host.Authoring.GetJson($"entries?type=author&sort=title&limit=1&cursor={Uri.EscapeDataString(oldCursor)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var badKey = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"title{SortKeys.Version}|{new string('x', SortKeys.MaxLength + 1)}|{ids[0]}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        (await host.Authoring.GetJson($"entries?type=author&sort=title&limit=1&cursor={Uri.EscapeDataString(badKey)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        // An old Query API cursor (bound without the key's version) is badCursor.
        var key = await host.Services.GetRequiredService<IStorage>().Query.GetSystemKeyAsync("query.cursor", Ct);
        var oldFingerprint = Aronia.Query.QueryCursor.Fingerprint("docs", "en", "author", null, "title");
        var old = Aronia.Query.QueryCursor.Encode(new KeysetPosition([SortKeys.Of("Alta", "en")], Guid.Parse(ids[0])), oldFingerprint, key);
        (await host.Query.GetJson($"entries?site=docs&type=author&sort=title&limit=1&cursor={Uri.EscapeDataString(old)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
    }

    [Fact]
    public async Task Startup_rebuilds_missing_keys_and_an_interrupted_rebuild_leaves_the_marker_undone()
    {
        await using var host = await Hosts.StartAsync();
        var schema = host.Services.GetRequiredService<SchemaRegistry>().Schema;
        var marker = DocumentSortKeys.MarkerFor(schema);
        var (author, root) = await Entries.DocsRootAsync(host);
        var published = await Entries.CreateAndPublishAsync(host, Entries.Article("page", "Zebra", author, parent: root));
        var draft = await Entries.CreateAsync(host, Entries.Article("draft", "Ålesund", author, parent: root, locale: "nb"));
        var changeset = await Cs.CreateAsync(host, "Winter");
        (await Cs.PatchAsync(host, published, changeset, new JsonObject { ["heading"] = "Aardvark" }, "en")).Expect(HttpStatusCode.OK);
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            await db.ExecuteAsync("UPDATE published_documents SET sort_keys = NULL");
            await db.ExecuteAsync("UPDATE draft_documents SET sort_keys = NULL WHERE NOT tombstone");
            await db.ExecuteAsync("UPDATE overlay_documents SET sort_keys = NULL");
            await db.ExecuteAsync("DELETE FROM entry_find_keys");
            await db.ExecuteAsync("DELETE FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey);
        }

        // A rebuild cut off before its commit leaves the marker and the keys as they were.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Content.RebuildSortKeysAsync(marker, schema, Ct);
            // no commit: disposing rolls back
        }
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            Assert.Equal(0L, await db.NumberAsync("SELECT count(*) FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey));
            Assert.True(await db.NumberAsync("SELECT count(*) FROM published_documents WHERE sort_keys IS NOT NULL") < 4);
        }

        await using (var restarted = await host.RestartAsync())
        {
            await using var db = await TestDb.OpenAsync(restarted);
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            Assert.Equal(1L, await db.NumberAsync("SELECT count(*) FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey));
            Assert.Equal(0L, await db.NumberAsync("SELECT count(*) FROM published_documents WHERE sort_keys IS NULL"));
            Assert.Equal(0L, await db.NumberAsync("SELECT count(*) FROM draft_documents WHERE NOT tombstone AND sort_keys IS NULL"));
            Assert.Equal(0L, await db.NumberAsync("SELECT count(*) FROM entry_find_keys WHERE title_key IS NULL AND type IN (SELECT type FROM entries)"));
            var topic = (await restarted.Authoring.GetJson($"entries?type=article&sort=title")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            // Aardvark (draft in the changeset view) / Home / Zebra / Ålesund, plus the unpublished draft as untitled last.
            Assert.Equal("Home", (string?)topic[0]!["title"]);
        }
    }

    [Fact]
    public async Task An_emptied_or_invisible_draft_title_sorts_last_shared_and_in_a_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var alta = await Entries.CreateAndPublishAsync(host, Entries.Author("Alta"));
        var bergen = await Entries.CreateAndPublishAsync(host, Entries.Author("Bergen"));
        var cork = await Entries.CreateAndPublishAsync(host, Entries.Author("Cork"));
        async Task<string[]> OrderAsync(string suffix = "", bool descending = false)
        {
            var items = (await host.Authoring.GetJson($"entries?type=author&sort={(descending ? "-" : "")}title{suffix}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return [.. items.Select(i => (string)i!["id"]!)];
        }

        Assert.Equal([alta, bergen, cork], await OrderAsync());
        // The shared draft empties or makes the title invisible: the title shown is untitled, not the old published key.
        foreach (var title in new[] { "", "\u200B" })
        {
            (await Cs.PatchAsync(host, alta, null, new JsonObject { ["name"] = title })).Expect(HttpStatusCode.OK);
            Assert.Equal([bergen, cork, alta], await OrderAsync());
            Assert.Equal([bergen, cork, alta], await OrderAsync("&locale=en"));
            Assert.Equal([cork, bergen, alta], await OrderAsync(descending: true));
            Assert.Equal([cork, bergen, alta], await OrderAsync("&locale=en", descending: true));
        }

        // The same in a changeset's view, with and without a locale.
        (await Cs.PatchAsync(host, alta, null, new JsonObject { ["name"] = "Alta" })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Blank titles");
        foreach (var title in new[] { "", "\u200B" })
        {
            (await Cs.PatchAsync(host, alta, changeset, new JsonObject { ["name"] = title })).Expect(HttpStatusCode.OK);
            Assert.Equal([bergen, cork, alta], await OrderAsync($"&changeset={changeset}"));
            Assert.Equal([bergen, cork, alta], await OrderAsync($"&changeset={changeset}&locale=en"));
            Assert.Equal([cork, bergen, alta], await OrderAsync($"&changeset={changeset}", descending: true));
            Assert.Equal([cork, bergen, alta], await OrderAsync($"&changeset={changeset}&locale=en", descending: true));
        }
    }

    [Fact]
    public async Task The_startup_rebuild_and_a_site_locale_refresh_write_find_keys_in_batches()
    {
        await using var host = await Hosts.StartAsync();
        const int Count = 1001;
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            for (var i = 0; i < Count; i++)
            {
                var id = Guid.NewGuid();
                await db.ExecuteAsync(
                    "INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1, 'author', 'main', 'active', '2027-01-01T00:00:00.000000Z', $2::jsonb, 1)",
                    id, ActorJson);
                await db.ExecuteAsync(
                    "INSERT INTO parts (entry_id, locale, created_at, updated_at) VALUES ($1, '', '2027-01-01T00:00:00.000000Z', '2027-01-01T00:00:00.000000Z')", id);
            }
            await db.ExecuteAsync("DELETE FROM entry_find_keys");
            await db.ExecuteAsync("DELETE FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey);
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }

        var batchSchema = host.Services.GetRequiredService<SchemaRegistry>().Schema;
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var content = session.Content;
            await content.RebuildSortKeysAsync(DocumentSortKeys.MarkerFor(batchSchema), batchSchema, Ct);
            var batches = content switch
            {
                PostgresContentStore pg => pg.RefreshBatches,
                Aronia.Sqlite.SqliteContentStore sqlite => sqlite.FindKeyRefreshBatches,
                _ => throw new InvalidOperationException($"Unexpected content store {content.GetType().Name}."),
            };
            Assert.Equal(2, batches);
            await session.CommitAsync(Ct);
        }
        Assert.Equal((long)Count * 2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entry_find_keys"));
        Assert.Equal(1L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_keys WHERE name = $1", DocumentSortKeys.MarkerKey));

        if (!SqliteTestStorage.Selected)
        {
            return;
        }
        // A site's default locale change takes the same batched path on SQLite.
        var sites = new List<SiteRow>();
        await using (var db = await TestDb.OpenAsync(host))
        {
            await using var command = db.Command("SELECT id, config_hash, default_locale, ordinal FROM aronia.sites WHERE ordinal IS NOT NULL ORDER BY ordinal");
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                var id = reader.GetString(0);
                sites.Add(new SiteRow(id, reader.GetString(1), DateTimeOffset.UtcNow)
                {
                    DefaultLocale = id == "main" ? "nb" : reader.GetString(2),
                    Ordinal = reader.GetInt32(3),
                });
            }
        }
        await using (var session = await storage.BeginAsync(Ct))
        {
            var content = (Aronia.Sqlite.SqliteContentStore)session.Content;
            await session.Schema.UpsertSitesAsync(sites, Ct);
            await session.CommitAsync(Ct);
            Assert.Equal(2, content.FindKeyRefreshBatches);
        }
    }

    [Fact]
    public async Task Every_document_writer_keys_titles_in_the_documents_own_locale()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["from"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Hjem" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var publishedTitles = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new List<string>();
        var words = new[] { "å", "aa", "ä", "z" };
        for (var i = 0; i < words.Length; i++)
        {
            var id = await Entries.CreateAndPublishAsync(host, Entries.Article($"alphabet-{i}", words[i], author, parent: root));
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
            {
                ["locale"] = "nb",
                ["from"] = "en",
                ["fields"] = new JsonObject { ["heading"] = words[i] },
            })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            ids.Add(id);
            publishedTitles[id] = words[i];
        }
        string[] Expected(IReadOnlyDictionary<string, string> titles, string locale) =>
            [.. ids.Select(id => (Id: id, Key: DocumentSortKeys.TitleKey(titles[id], locale)))
                .Where(x => x.Key is not null)
                .OrderBy(x => x.Key!, StringComparer.Ordinal)
                .ThenBy(x => x.Id, StringComparer.Ordinal)
                .Select(x => x.Id)];

        async Task<string[]> ListingAsync(string locale, string? token = null)
        {
            var reply = await host.Query.GetJson($"entries?site=docs&type=article&locale={locale}&sort=title&limit=20",
                token is null ? null : PreviewTests.With(token));
            var items = reply.Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return [.. items.Select(i => (string)i!["id"]!).Where(ids.Contains)];
        }
        async Task<string[]> FindAsync(string? locale, string? changeset = null)
        {
            var query = "entries?type=article&sort=title&limit=20" +
                (locale is null ? "" : $"&locale={locale}") + (changeset is null ? "" : $"&changeset={changeset}");
            var items = (await host.Authoring.GetJson(query)).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            return [.. items.Select(i => (string)i!["id"]!).Where(ids.Contains)];
        }

        // Published documents: en and nb have different orders for the same titles (z is last in en, before å, aa and ä in nb).
        var expectedEn = Expected(publishedTitles, "en");
        var expectedNb = Expected(publishedTitles, "nb");
        Assert.NotEqual(expectedEn, expectedNb);
        Assert.Equal(expectedEn, await ListingAsync("en"));
        Assert.Equal(expectedNb, await ListingAsync("nb"));
        Assert.Equal(expectedEn, await FindAsync(null));
        Assert.Equal(expectedNb, await FindAsync("nb"));

        // Shared drafts: change the nb titles and check both the stored draft keys and the preview stack's overlay keys.
        var shared = new Dictionary<string, string>(StringComparer.Ordinal);
        var sharedWords = new[] { "aa", "ä", "z", "å" };
        for (var i = 0; i < ids.Count; i++)
        {
            shared[ids[i]] = sharedWords[i];
            (await Cs.PatchAsync(host, ids[i], null, new JsonObject { ["heading"] = sharedWords[i] }, "nb")).Expect(HttpStatusCode.OK);
        }
        Assert.Equal(Expected(shared, "nb"), await FindAsync("nb"));
        var sharedToken = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);
        Assert.Equal(Expected(shared, "nb"), await ListingAsync("nb", sharedToken));

        // A changeset's own draft documents and its stack over the shared drafts.
        var changeset = await Cs.CreateAsync(host, "Alphabet");
        var changed = new Dictionary<string, string>(StringComparer.Ordinal);
        var changedWords = new[] { "ä", "z", "å", "aa" };
        for (var i = 0; i < ids.Count; i++)
        {
            changed[ids[i]] = changedWords[i];
            (await Cs.PatchAsync(host, ids[i], changeset, new JsonObject { ["heading"] = changedWords[i] }, "nb")).Expect(HttpStatusCode.OK);
        }
        Assert.Equal(Expected(changed, "nb"), await FindAsync("nb", changeset));
        var stackToken = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true, changeset);
        Assert.Equal(Expected(changed, "nb"), await ListingAsync("nb", stackToken));
        // Publishing is unchanged by the drafts.
        Assert.Equal(expectedNb, await ListingAsync("nb"));
    }

}
