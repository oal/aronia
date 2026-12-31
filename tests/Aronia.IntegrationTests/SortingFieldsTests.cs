using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.IntegrationTests.Reading;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>[Sortable]</c> text fields sort by the language's alphabet through the stored sort keys (#497, docs/spec/05-storage.md#sort-keys-497):
/// the word fixtures through a published listing, a preview stack and paging; every writer keying in the document's own
/// locale; schema plans adding, removing and renaming sortable fields; indexes and the startup rebuild; and a value too
/// long for a value index (issue #594) publishing because its key index holds the bounded key.
/// </summary>
public sealed class SortingFieldsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ContentSchema Schema => ContentSchema.From(ReadingModel.Model);

    private static ContentTypeSchema Type(string key) => Schema.FindType(key)!;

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

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>());

    private static string DocumentJson(Guid id, string type, string locale, JsonObject fields, string? title) =>
        new JsonObject
        {
            ["id"] = id.ToString(),
            ["type"] = type,
            ["locale"] = locale,
            ["sys"] = new JsonObject { ["title"] = title },
            ["fields"] = fields,
        }.ToJsonString();

    private static async Task InsertDocumentAsync(TestDb db, Guid id, string type, string locale, JsonObject fields, string? title, bool insertEntry = true)
    {
        if (insertEntry)
        {
            await db.ExecuteAsync(
                "INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1, $2, 'main', 'active', '2027-01-01T00:00:00.000000Z', $3::jsonb, 1)",
                id, type, ActorJson);
        }
        var document = DocumentJson(id, type, locale, fields, title);
        var sortKeys = DocumentSortKeys.ToJson(Type(type), fields, title, locale);
        await db.ExecuteAsync(db.Of(
            "INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES ('main', $1, $2, $3, $4::jsonb, 'seed', '2027-01-01T00:00:00.000000Z', $5, $6::jsonb)",
            "INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES ('main', $1, $2, $3, $4, 'seed', '2027-01-01T00:00:00.000000Z', $5, $6)"),
            id, locale, type, document, id.ToString(), sortKeys);
    }

    private static JsonObject Fields(string? lede = null, string? subtitle = null, string? deck = null, string? tag = null, string? code = null)
    {
        var fields = new JsonObject();
        if (lede is not null)
        {
            fields["lede"] = lede;
        }
        if (subtitle is not null)
        {
            fields["subtitle"] = subtitle;
        }
        if (deck is not null)
        {
            fields["deck"] = deck;
        }
        if (tag is not null)
        {
            fields["tag"] = tag;
        }
        if (code is not null)
        {
            fields["code"] = code;
        }
        return fields;
    }

    private static async Task<string[]> ListingAsync(IStorage storage, ReadSource source, string locale, string sort, IReadOnlyList<Guid> ids, int limit = 1000)
    {
        var type = Type("sorted");
        var query = new DocumentQuery(source, "main", [locale], ["sorted"], null, QueryParser.ParseSort(sort, [type]), null, limit) { EntryIds = ids };
        var page = await storage.Query.QueryDocumentsAsync(query, Ct);
        return [.. page.Items.Select(h => h.EntryId.ToString())];
    }

    [Fact]
    public async Task The_word_fixtures_sort_through_a_sortable_field_in_a_published_listing_a_preview_stack_and_pages()
    {
        await using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var lists = Lists();
        var seeded = new List<(string Locale, Guid[] Ids, string[] Words)>();
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            for (var i = 0; i < lists.Count; i++)
            {
                var (name, localeName, words) = lists[i];
                var locale = LocaleKey(i, name, localeName);
                var ids = new Guid[words.Length];
                for (var w = 0; w < words.Length; w++)
                {
                    ids[w] = Guid.NewGuid();
                    await InsertDocumentAsync(db, ids[w], "sorted", locale, Fields(lede: words[w]), words[w]);
                }
                seeded.Add((locale, ids, words));
            }
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }

        foreach (var (locale, ids, words) in seeded)
        {
            var expected = ids.Select(id => id.ToString()).ToArray();
            Assert.Equal(expected, await ListingAsync(storage, PublishedSource.Published, locale, "lede", ids));
            Assert.Equal(expected.Reverse(), await ListingAsync(storage, PublishedSource.Published, locale, "-lede", ids));
            var stack = new StackSource([Guid.Empty]);
            Assert.Equal(expected, await ListingAsync(storage, stack, locale, "lede", ids));
            Assert.Equal(expected.Reverse(), await ListingAsync(storage, stack, locale, "-lede", ids));

            // Paged three at a time, every row once, in both directions.
            foreach (var descending in new[] { false, true })
            {
                var seen = new List<string>();
                KeysetPosition? after = null;
                while (true)
                {
                    var type = Type("sorted");
                    var query = new DocumentQuery(PublishedSource.Published, "main", [locale], ["sorted"], null, QueryParser.ParseSort(descending ? "-lede" : "lede", [type]), null, 3)
                    {
                        EntryIds = ids,
                        After = after,
                    };
                    var page = await storage.Query.QueryDocumentsAsync(query, Ct);
                    seen.AddRange(page.Items.Take(3).Select(h => h.EntryId.ToString()));
                    if (page.Items.Count <= 3)
                    {
                        break;
                    }
                    after = new KeysetPosition(page.Items[2].SortValues, page.Items[2].EntryId);
                }
                Assert.Equal(descending ? expected.Reverse() : expected, seen);
            }
        }
    }

    [Fact]
    public async Task Missing_null_empty_very_long_and_equal_texts_page_once_in_both_directions_one_and_three_at_a_time()
    {
        await using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var rows = new (string Locale, string? Value, bool Missing, Guid Id)[]
        {
            ("nb", "Ørsta", false, Guid.NewGuid()), ("en", "Orchard", false, Guid.NewGuid()), ("nb", "Åsen", false, Guid.NewGuid()),
            ("en", "Aardvark", false, Guid.NewGuid()), ("nb", "Aasen", false, Guid.NewGuid()), ("de", "Äpfel", false, Guid.NewGuid()),
            ("en", "Tie", false, Guid.NewGuid()), ("en", "Tie", false, Guid.NewGuid()), ("sv", "Örebro", false, Guid.NewGuid()),
            ("en", new string('a', 130) + "x", false, Guid.NewGuid()), ("en", new string('a', 130) + "y", false, Guid.NewGuid()),
            ("nb", null, false, Guid.NewGuid()), ("en", "", false, Guid.NewGuid()), ("fi", "Yrjö", false, Guid.NewGuid()),
            ("nb", "Blåbær", false, Guid.NewGuid()), ("en", "Chapter 2", false, Guid.NewGuid()), ("en", "Chapter 10", false, Guid.NewGuid()),
            ("nb", null, true, Guid.NewGuid()), ("en", "Ørsta", false, Guid.NewGuid()),
            ("nb", new string('x', 20_000), false, Guid.NewGuid()),
        };
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            foreach (var (locale, value, missing, id) in rows)
            {
                var fields = missing ? new JsonObject() : Fields(lede: value);
                if (!missing && value is null)
                {
                    fields["lede"] = null;
                }
                await InsertDocumentAsync(db, id, "sorted", locale, fields, "Title " + id.ToString("N")[..6]);
            }
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }

        static string? KeyOf(string? value, string locale)
        {
            var key = SortKeys.Of(value, locale);
            return key == "!!" ? null : key;
        }
        List<string> Expected(bool descending)
        {
            var present = rows.Where(r => KeyOf(r.Value, r.Locale) is not null).ToList();
            present.Sort((a, b) =>
            {
                var byKey = string.CompareOrdinal(KeyOf(a.Value, a.Locale), KeyOf(b.Value, b.Locale));
                if (descending)
                {
                    byKey = -byKey;
                }
                return byKey != 0 ? byKey : string.CompareOrdinal(a.Id.ToString("D"), b.Id.ToString("D"));
            });
            var missing = rows.Where(r => KeyOf(r.Value, r.Locale) is null).Select(r => r.Id.ToString("D")).Order(StringComparer.Ordinal).ToList();
            return descending ? [.. missing, .. present.Select(r => r.Id.ToString("D"))] : [.. present.Select(r => r.Id.ToString("D")), .. missing];
        }

        var ids = rows.Select(r => r.Id).ToArray();
        foreach (var descending in new[] { false, true })
        {
            var expected = Expected(descending);
            foreach (var size in new[] { 1, 3 })
            {
                var seen = new List<string>();
                KeysetPosition? after = null;
                while (true)
                {
                    var type = Type("sorted");
                    var query = new DocumentQuery(PublishedSource.Published, "main", ["en", "nb", "de", "sv", "fi"], ["sorted"], null,
                        QueryParser.ParseSort(descending ? "-lede" : "lede", [type]), null, size)
                    {
                        EntryIds = ids,
                        After = after,
                    };
                    var page = await storage.Query.QueryDocumentsAsync(query, Ct);
                    seen.AddRange(page.Items.Take(size).Select(h => h.EntryId.ToString("D")));
                    if (page.Items.Count <= size)
                    {
                        break;
                    }
                    after = new KeysetPosition(page.Items[size - 1].SortValues, page.Items[size - 1].EntryId);
                }
                Assert.Equal(expected, seen);
            }
        }
    }

    private static async Task<string> CreateSortedAsync(AroniaTestHost host, string heading, string? lede, string? subtitle = null, string? tag = null, string? deck = null, string locale = "en")
    {
        var fields = Fields(lede: lede, subtitle: subtitle, deck: deck, tag: tag);
        fields["heading"] = heading;
        var body = new JsonObject { ["type"] = "sorted", ["site"] = "main", ["locale"] = locale, ["fields"] = fields };
        var reply = (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created);
        return (string)reply.Json["entry"]!["id"]!;
    }

    private static async Task AddVariantAsync(AroniaTestHost host, string id, string locale, string heading, string? lede, string? subtitle = null, string? tag = null)
    {
        var fields = Fields(lede: lede, subtitle: subtitle);
        fields["heading"] = heading;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = locale, ["from"] = "en", ["fields"] = fields })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray(locale) })).Expect(HttpStatusCode.OK);
    }

    private static async Task<string[]> ApiListingAsync(AroniaTestHost host, string locale, string sort, IReadOnlyList<string> ids, string? token = null)
    {
        var reply = await host.Query.GetJson($"entries?site=main&type=sorted&locale={locale}&sort={sort}&limit=50",
            token is null ? null : PreviewTests.With(token));
        return [.. reply.Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!).Where(ids.Contains)];
    }

    private static string[] Ordered(IReadOnlyDictionary<string, (string Value, string Locale)> values, bool descending)
    {
        var present = values.Where(p => SortKeys.Of(p.Value.Value, p.Value.Locale) != "!!").ToList();
        present.Sort((a, b) =>
        {
            var byKey = string.CompareOrdinal(SortKeys.Of(a.Value.Value, a.Value.Locale), SortKeys.Of(b.Value.Value, b.Value.Locale));
            if (descending)
            {
                byKey = -byKey;
            }
            return byKey != 0 ? byKey : string.CompareOrdinal(a.Key, b.Key);
        });
        var missing = values.Where(p => SortKeys.Of(p.Value.Value, p.Value.Locale) == "!!").Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
        return [.. descending ? missing.Concat(present.Select(p => p.Key)) : present.Select(p => p.Key).Concat(missing)];
    }

    private static async Task AssertDocumentKeysAsync(AroniaTestHost host, string table, Guid entry, string locale, Guid? layer = null)
    {
        await using var db = await TestDb.OpenAsync(host);
        if (!db.IsSqlite)
        {
            await db.ExecuteAsync("SET search_path = aronia");
        }
        var where = layer is null ? "entry_id = $1 AND locale = $2" : "entry_id = $1 AND locale = $2 AND layer_id = $3";
        var sql = $"""
            SELECT doc, sort_keys FROM {table}
            WHERE {where}
            ORDER BY coalesce(site_id, '')
            """;
        var rows = new List<(string Doc, string Keys)>();
        await using (var command = db.Command(sql))
        {
            command.Bind(entry);
            command.Bind(locale);
            if (layer is { } layerId)
            {
                command.Bind(layerId);
            }
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }
        Assert.NotEmpty(rows);
        var models = new[] { Schema, ContentSchema.From(TestModel.TestModel.Model) };
        foreach (var (docJson, stored) in rows)
        {
            var document = JsonNode.Parse(docJson)!.AsObject();
            var type = document["type"]!.GetValue<string>();
            var typeSchema = models.Select(m => m.FindType(type)).OfType<ContentTypeSchema>().LastOrDefault() ?? throw new InvalidOperationException($"No model has the type '{type}'.")!;
            var fields = document["fields"]!.AsObject();
            var title = (string?)document["sys"]!["title"];
            var expected = DocumentSortKeys.Of(typeSchema, fields, title, locale);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(stored), expected), $"{table} keys {stored} differ from expected {expected.ToJsonString()}.");
            foreach (var field in typeSchema.Fields.Where(f => f.SortsByKey))
            {
                var value = field.TryRead(fields, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                Assert.Equal(SortKeys.Of(value, locale), (string?)JsonNode.Parse(stored)![field.Key]);
            }
        }
    }

    [Fact]
    public async Task Every_writer_keys_sortable_fields_in_the_documents_own_locale_through_published_drafts_changesets_and_stacks()
    {
        await using var host = await StartAsync();
        var words = new[] { "å", "aa", "ä", "z" };
        var ids = new List<string>();
        var values = new Dictionary<string, (string? Value, string Locale)>(StringComparer.Ordinal);
        for (var i = 0; i < words.Length; i++)
        {
            var id = await CreateSortedAsync(host, $"Heading {i}", words[i], subtitle: "Sub " + words[i]);
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            await AddVariantAsync(host, id, "nb", $"Heading nb {i}", words[i], subtitle: "Sub nb " + words[i]);
            ids.Add(id);
            values[id] = (words[i], "en");
        }
        string[] Expected(string locale, bool descending)
        {
            var map = ids.ToDictionary(id => id, id => (words[ids.IndexOf(id)], locale), StringComparer.Ordinal);
            return Ordered(map, descending);
        }
        var expectedEn = Expected("en", false);
        var expectedNb = Expected("nb", false);
        Assert.NotEqual(expectedEn, expectedNb);
        Assert.Equal(expectedEn, await ApiListingAsync(host, "en", "lede", ids));
        Assert.Equal(expectedEn.Reverse().ToArray(), await ApiListingAsync(host, "en", "-lede", ids));
        Assert.Equal(expectedNb, await ApiListingAsync(host, "nb", "lede", ids));
        Assert.Equal(expectedNb.Reverse().ToArray(), await ApiListingAsync(host, "nb", "-lede", ids));
        foreach (var id in ids)
        {
            await AssertDocumentKeysAsync(host, "published_documents", Guid.Parse(id), "en");
            await AssertDocumentKeysAsync(host, "published_documents", Guid.Parse(id), "nb");
        }

        // Shared drafts: the draft documents' keys and the preview stack's overlay keys change with them.
        var sharedWords = new[] { "aa", "ä", "z", "å" };
        for (var i = 0; i < ids.Count; i++)
        {
            (await Cs.PatchAsync(host, ids[i], null, new JsonObject { ["lede"] = sharedWords[i] }, "nb")).Expect(HttpStatusCode.OK);
            await AssertDocumentKeysAsync(host, "draft_documents", Guid.Parse(ids[i]), "nb", Guid.Empty);
        }
        var sharedExpected = Ordered(ids.ToDictionary(id => id, id => (sharedWords[ids.IndexOf(id)], "nb"), StringComparer.Ordinal), false);
        var sharedToken = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        Assert.Equal(sharedExpected, await ApiListingAsync(host, "nb", "lede", ids, sharedToken));

        // A changeset's own draft documents and the stack over the shared drafts.
        var changeset = await Cs.CreateAsync(host, "Alphabet");
        var changeWords = new[] { "ä", "z", "å", "aa" };
        for (var i = 0; i < ids.Count; i++)
        {
            (await Cs.PatchAsync(host, ids[i], changeset, new JsonObject { ["lede"] = changeWords[i] }, "nb")).Expect(HttpStatusCode.OK);
            await AssertDocumentKeysAsync(host, "draft_documents", Guid.Parse(ids[i]), "nb", Guid.Parse(changeset));
        }
        var changeExpected = Ordered(ids.ToDictionary(id => id, id => (changeWords[ids.IndexOf(id)], "nb"), StringComparer.Ordinal), false);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
        Assert.Equal(changeExpected, await ApiListingAsync(host, "nb", "lede", ids, token));
        Assert.Equal(changeExpected.Reverse().ToArray(), await ApiListingAsync(host, "nb", "-lede", ids, token));

        // Publishing is unchanged by the drafts, and a range-free equality filter stays exact.
        Assert.Equal(expectedNb, await ApiListingAsync(host, "nb", "lede", ids));
        var exact = (await host.Query.GetJson("entries?site=main&type=sorted&locale=nb&where[subtitle][eq]=Sub%20nb%20%C3%A5")).Expect(HttpStatusCode.OK);
        Assert.Equal(new[] { ids[0] }, exact.Json["items"]!.AsArray().Select(i => (string)i!["id"]!).ToArray());
    }

    [Fact]
    public async Task A_sortable_only_text_field_publishes_a_very_long_value_and_its_index_is_on_the_key_alone()
    {
        await using var host = await StartAsync();
        // A very long, poorly compressible value: issue #594 failed publishing on Postgres when the field had a value index.
        var random = new Random(497);
        var value = new string([.. Enumerable.Range(0, 20_000).Select(_ => (char)random.Next('!', '~' + 1))]);
        var id = await CreateSortedAsync(host, "Long", value, subtitle: "Short subtitle");
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        // Only the key index for a sortable-only field; a filterable+sortable field keeps both.
        Assert.Equal(0, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_sorted_lede'",
            "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'aronia_f_sorted_lede'")));
        Assert.Equal(1, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_s_sorted_lede'",
            "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'aronia_s_sorted_lede'")));
        foreach (var (prefix, expected) in new[] { ("aronia_f_sorted_subtitle", 1L), ("aronia_s_sorted_subtitle", 1L) })
        {
            Assert.Equal(expected, await Database.ScalarAsync(host, TestDb.Either(
                $"SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = '{prefix}'",
                $"SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = '{prefix}'")));
        }
        Assert.Equal(new[] { id }, await ApiListingAsync(host, "en", "lede", [id]));
        (await host.Query.GetJson("entries?site=main&type=sorted&where[lede][eq]=x")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
    }

    private static async Task PretendAppliedAsync(AroniaTestHost host, Action<JsonObject> edit)
    {
        var manifest = JsonNode.Parse(ReadingModel.Model.ManifestJson)!.AsObject();
        edit(manifest);
        manifest["hash"] = "sha256:older";
        ContentSchema.Parse(manifest.ToJsonString());
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
    }

    private static JsonObject ManifestType(JsonObject manifest, string key) =>
        (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == key)!;

    private static JsonObject ManifestField(JsonObject manifest, string type, string key) =>
        (JsonObject)ManifestType(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static async Task<JsonNode> PlanAsync(AroniaTestHost host) =>
        (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;

    private static async Task<JsonNode> ApplyAsync(AroniaTestHost host, bool allowDestructive = false) =>
        (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = allowDestructive })).Expect(HttpStatusCode.OK).Json;

    private static Task<long> IndexCountAsync(AroniaTestHost host, string name) =>
        Database.ScalarAsync(host, TestDb.Either(
            $"SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = '{name}'",
            $"SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = '{name}'"));

    private static async Task CreateIndexAsync(AroniaTestHost host, string name, string type, string field, bool key)
    {
        var expression = key
            ? TestDb.Either(
                $"(nullif(sort_keys ->> '{field}', '!!') COLLATE \"C\")",
                $"(nullif(sort_keys ->> '$.\"{field}\"', '!!') COLLATE BINARY)")
            : TestDb.Either($"(NULLIF(doc -> 'fields' -> '{field}', 'null'::jsonb))", $"(doc -> 'fields' ->> '{field}')");
        var columns = key
            ? TestDb.Either($"site_id, locale, {expression}, entry_id", $"site_id, locale, {expression}, entry_id, visibility")
            : TestDb.Either($"site_id, locale, {expression}", $"site_id, locale, {expression}, entry_id, visibility");
        await Database.ExecuteAsync(host, $"CREATE INDEX {TestDb.Either("\"" + name + "\"", name)} ON {TestDb.Either("aronia.published_documents", "published_documents")} ({columns}) WHERE type = '{type}'");
    }

    private static async Task DropIndexAsync(AroniaTestHost host, string name) =>
        await Database.ExecuteAsync(host, TestDb.Either($"DROP INDEX IF EXISTS aronia.\"{name}\"", $"DROP INDEX IF EXISTS {name}"));

    private static Task RemoveSortKeyAsync(AroniaTestHost host, string table, string key) =>
        Database.ExecuteAsync(host, TestDb.Either(
            $"UPDATE aronia.{table} SET sort_keys = sort_keys - '{key}' WHERE sort_keys IS NOT NULL",
            $"UPDATE {table} SET sort_keys = json_remove(sort_keys, '$.\"{key}\"') WHERE sort_keys IS NOT NULL"));

    private static async Task<JsonObject> StoredKeysAsync(AroniaTestHost host, string table, Guid entry, string locale, Guid? layer = null)
    {
        await using var db = await TestDb.OpenAsync(host);
        if (!db.IsSqlite)
        {
            await db.ExecuteAsync("SET search_path = aronia");
        }
        var where = layer is null ? "entry_id = $1 AND locale = $2" : "entry_id = $1 AND locale = $2 AND layer_id = $3";
        await using var command = db.Command($"SELECT sort_keys FROM {table} WHERE {where} ORDER BY coalesce(site_id, '')");
        command.Bind(entry);
        command.Bind(locale);
        if (layer is { } layerId)
        {
            command.Bind(layerId);
        }
        var rows = new List<JsonObject>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                rows.Add(JsonNode.Parse(reader.GetString(0))!.AsObject());
            }
        }
        return Assert.Single(rows);
    }

    private static async Task MoveStoredFieldAsync(AroniaTestHost host, string type, string from, string to)
    {
        await Database.ExecuteAsync(host,
            "UPDATE aronia.versions v SET data = (v.data - $2) || jsonb_build_object($3::text, v.data -> $2) FROM aronia.entries e WHERE e.id = v.entry_id AND e.type = $1 AND v.data ? $2",
            type, from, to);
        await Database.ExecuteAsync(host,
            "UPDATE aronia.drafts d SET data = (d.data - $2) || jsonb_build_object($3::text, d.data -> $2) FROM aronia.entries e WHERE e.id = d.entry_id AND e.type = $1 AND d.data ? $2",
            type, from, to);
        foreach (var table in new[] { "published_documents", "draft_documents" })
        {
            await Database.ExecuteAsync(host, TestDb.Either(
                $"UPDATE aronia.{table} SET doc = jsonb_set(doc, '{{fields}}', ((doc -> 'fields') - $2) || jsonb_build_object($3::text, doc -> 'fields' -> $2)), sort_keys = CASE WHEN sort_keys IS NULL THEN NULL ELSE (sort_keys - $2) || jsonb_build_object($3::text, sort_keys -> $2) END WHERE type = $1",
                $"UPDATE {table} SET doc = json_set(doc, '$.fields', json_patch(json_remove(doc -> '$.fields', '$.\"' || $2 || '\"'), json_object($3, doc -> '$.fields' -> $2))), sort_keys = CASE WHEN sort_keys IS NULL THEN NULL ELSE json_set(json_remove(sort_keys, '$.\"' || $2 || '\"'), '$.\"' || $3 || '\"', json_extract(sort_keys, '$.\"' || $2 || '\"')) END WHERE type = $1"),
                type, from, to);
        }
    }

    [Fact]
    public async Task A_plan_adding_sortable_fills_the_keys_and_creates_the_key_index_beside_the_value_index()
    {
        await using var host = await StartAsync();
        var id = Guid.Parse(await CreateSortedAsync(host, "One", "Ålesund", subtitle: "Zebra"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, id.ToString(), null, new JsonObject { ["subtitle"] = "Draft Zebra" }, "en")).Expect(HttpStatusCode.OK);
        // Stored as the previous model did: subtitle sortable at first had no key, and its value index alone.
        await PretendAppliedAsync(host, m => ManifestField(m, "sorted", "subtitle").Remove("sortable"));
        await DropIndexAsync(host, "aronia_s_sorted_subtitle");
        await RemoveSortKeyAsync(host, "published_documents", "subtitle");
        await RemoveSortKeyAsync(host, "draft_documents", "subtitle");

        var plan = await PlanAsync(host);
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "index" && (string?)s["field"] == "subtitle")!;
        Assert.Equal("Index 'sorted.subtitle' for sorting (aronia_s_sorted_subtitle)", (string?)step["description"]);
        Assert.True((bool)step["consumerSafe"]!);
        Assert.True((bool)step["expandCompatible"]!);
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "createIndex" && (string?)a["index"] == "aronia_s_sorted_subtitle");
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "refreshSortKeys" && (string?)a["type"] == "sorted");
        await ApplyAsync(host);

        Assert.Equal(1, await IndexCountAsync(host, "aronia_s_sorted_subtitle"));
        Assert.Equal(1, await IndexCountAsync(host, "aronia_f_sorted_subtitle"));
        var keys = await StoredKeysAsync(host, "published_documents", id, "en");
        Assert.Equal(SortKeys.Of("Zebra", "en"), (string?)keys["subtitle"]);
        await AssertDocumentKeysAsync(host, "published_documents", id, "en");
        await AssertDocumentKeysAsync(host, "draft_documents", id, "en", Guid.Empty);
        Assert.Equal(new[] { id.ToString() }, await ApiListingAsync(host, "en", "subtitle", [id.ToString()]));
    }

    [Fact]
    public async Task A_plan_removing_sortable_drops_the_keys_and_key_index_and_leaves_the_value_index()
    {
        await using var host = await StartAsync();
        var id = Guid.Parse(await CreateSortedAsync(host, "One", "Ålesund", subtitle: "Zebra"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, id.ToString(), null, new JsonObject { ["note"] = "Draft note" }, "en")).Expect(HttpStatusCode.OK);
        // The previous model sorted 'note' by its own key (a sortable-only field).
        await PretendAppliedAsync(host, m => ManifestField(m, "sorted", "note")["sortable"] = true);
        await CreateIndexAsync(host, "aronia_s_sorted_note", "sorted", "note", key: true);
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,note}', '\"Old note\"'), sort_keys = sort_keys || '{\"note\":\"old-key\"}'::jsonb WHERE type = 'sorted'",
            "UPDATE published_documents SET doc = json_set(doc, '$.fields.note', 'Old note'), sort_keys = json_set(sort_keys, '$.\"note\"', 'old-key') WHERE type = 'sorted'"));
        // draft docs too, where note may still be present
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.draft_documents SET sort_keys = sort_keys || '{\"note\":\"old-key\"}'::jsonb WHERE type = 'sorted' AND NOT tombstone AND sort_keys IS NOT NULL",
            "UPDATE draft_documents SET sort_keys = json_set(sort_keys, '$.\"note\"', 'old-key') WHERE type = 'sorted' AND NOT tombstone AND sort_keys IS NOT NULL"));

        var plan = await PlanAsync(host);
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "index" && (string?)s["field"] == "note")!;
        Assert.Equal("Drop the index of 'sorted.note' (queries that sort on it stop being supported)", (string?)step["description"]);
        Assert.False((bool)step["consumerSafe"]!);
        Assert.False((bool)step["expandCompatible"]!);
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "dropIndex" && (string?)a["index"] == "aronia_s_sorted_note");
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "refreshSortKeys" && (string?)a["type"] == "sorted");
        await ApplyAsync(host);

        Assert.Equal(0, await IndexCountAsync(host, "aronia_s_sorted_note"));
        var keys = await StoredKeysAsync(host, "published_documents", id, "en");
        Assert.False(keys.ContainsKey("note"));
        Assert.DoesNotContain("note", (await StoredKeysAsync(host, "draft_documents", id, "en", Guid.Empty)).Select(p => p.Key));
        await AssertDocumentKeysAsync(host, "published_documents", id, "en");
        (await host.Query.GetJson("entries?site=main&type=sorted&sort=note")).Problem(HttpStatusCode.BadRequest, "usage", "notSortable");
    }

    [Fact]
    public async Task A_plan_swapping_filterable_and_sortable_names_the_dropped_value_index_and_its_flags()
    {
        await using var host = await StartAsync();
        var id = Guid.Parse(await CreateSortedAsync(host, "One", "Ålesund"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        // The applied model had 'lede' filterable only: its value index exists, and the code now sorts by its key alone.
        await DropIndexAsync(host, "aronia_s_sorted_lede");
        await CreateIndexAsync(host, "aronia_f_sorted_lede", "sorted", "lede", key: false);
        await PretendAppliedAsync(host, m =>
        {
            var lede = ManifestField(m, "sorted", "lede");
            lede["filterable"] = true;
            lede.Remove("sortable");
        });

        var plan = await PlanAsync(host);
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "index" && (string?)s["field"] == "lede" && s["actions"]!.AsArray().Any(a => (string?)a!["kind"] == "dropIndex"))!;
        Assert.Equal("Drop the index of 'sorted.lede' (queries that filter on it stop being supported)", (string?)step["description"]);
        Assert.False((bool)step["consumerSafe"]!);
        Assert.False((bool)step["expandCompatible"]!);
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "dropIndex" && (string?)a["index"] == "aronia_f_sorted_lede");
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "createIndex" && (string?)a["index"] == "aronia_s_sorted_lede");
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "refreshSortKeys" && (string?)a["type"] == "sorted");
        await ApplyAsync(host);
        Assert.Equal(0, await IndexCountAsync(host, "aronia_f_sorted_lede"));
        Assert.Equal(1, await IndexCountAsync(host, "aronia_s_sorted_lede"));
    }

    [Fact]
    public async Task A_plan_renaming_a_sortable_field_moves_the_keys_and_indexes_and_keeps_the_read_through_the_earlier_key()
    {
        await using var host = await StartAsync();
        var id = Guid.Parse(await CreateSortedAsync(host, "One", "Ålesund", subtitle: "Zebra", deck: "Ålesund"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, id.ToString(), null, new JsonObject { ["deck"] = "Øst" }, "en")).Expect(HttpStatusCode.OK);
        // Stored under the earlier key 'blurb', as the previous manifest wrote it.
        await PretendAppliedAsync(host, m =>
        {
            var field = ManifestField(m, "sorted", "deck");
            field["key"] = "blurb";
            field.Remove("renamedFrom");
        });
        await MoveStoredFieldAsync(host, "sorted", "deck", "blurb");
        await DropIndexAsync(host, "aronia_s_sorted_deck");
        await CreateIndexAsync(host, "aronia_s_sorted_blurb", "sorted", "blurb", key: true);

        var plan = await PlanAsync(host);
        var rename = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "rename" && (string?)s!["field"] == "deck")!;
        Assert.Equal("blurb", (string?)rename["from"]);
        Assert.Contains(rename["actions"]!.AsArray(), a => (string?)a!["kind"] == "dropIndex" && (string?)a!["index"] == "aronia_s_sorted_blurb");
        Assert.Contains(rename["actions"]!.AsArray(), a => (string?)a!["kind"] == "refreshSortKeys");
        Assert.Contains(plan["steps"]!.AsArray(), s => (string?)s!["kind"] == "index" && (string?)s["field"] == "deck"
            && s["actions"]!.AsArray().Any(a => (string?)a!["kind"] == "createIndex" && (string?)a["index"] == "aronia_s_sorted_deck"));
        await ApplyAsync(host);

        Assert.Equal(0, await IndexCountAsync(host, "aronia_s_sorted_blurb"));
        Assert.Equal(1, await IndexCountAsync(host, "aronia_s_sorted_deck"));
        var keys = await StoredKeysAsync(host, "published_documents", id, "en");
        Assert.Equal(SortKeys.Of("Ålesund", "en"), (string?)keys["deck"]);
        Assert.False(keys.ContainsKey("blurb"));
        await AssertDocumentKeysAsync(host, "published_documents", id, "en");
        await AssertDocumentKeysAsync(host, "draft_documents", id, "en", Guid.Empty);
        Assert.Equal(new[] { id.ToString() }, await ApiListingAsync(host, "en", "deck", [id.ToString()]));
    }

    [Fact]
    public async Task A_plan_pruning_a_retired_sortable_field_drops_its_key_and_index_and_a_kind_change_is_refused_without_actions()
    {
        await using var host = await StartAsync();
        var id = Guid.Parse(await CreateSortedAsync(host, "One", "Ålesund"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        // The previous model had a retired sortable field 'old' that the code removes.
        await PretendAppliedAsync(host, m =>
        {
            var old = (JsonObject)ManifestField(m, "sorted", "note").DeepClone();
            old["key"] = "old";
            old["sortable"] = true;
            old["retired"] = true;
            ManifestType(m, "sorted")["fields"]!.AsArray().Add(old);
        });
        await CreateIndexAsync(host, "aronia_s_sorted_old", "sorted", "old", key: true);
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,old}', '\"Old value\"'), sort_keys = sort_keys || '{\"old\":\"old-key\"}'::jsonb WHERE type = 'sorted'",
            "UPDATE published_documents SET doc = json_set(doc, '$.fields.old', 'Old value'), sort_keys = json_set(sort_keys, '$.\"old\"', 'old-key') WHERE type = 'sorted'"));
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.draft_documents SET sort_keys = sort_keys || '{\"old\":\"old-key\"}'::jsonb WHERE type = 'sorted' AND NOT tombstone AND sort_keys IS NOT NULL",
            "UPDATE draft_documents SET sort_keys = json_set(sort_keys, '$.\"old\"', 'old-key') WHERE type = 'sorted' AND NOT tombstone AND sort_keys IS NOT NULL"));

        var plan = await PlanAsync(host);
        var prune = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "prune" && (string?)s["field"] == "old")!;
        Assert.Contains(prune["actions"]!.AsArray(), a => (string?)a!["kind"] == "dropIndex" && (string?)a["index"] == "aronia_s_sorted_old");
        Assert.Contains(prune["actions"]!.AsArray(), a => (string?)a!["kind"] == "refreshSortKeys");
        await ApplyAsync(host, allowDestructive: true);
        Assert.Equal(0, await IndexCountAsync(host, "aronia_s_sorted_old"));
        Assert.DoesNotContain("old", (await StoredKeysAsync(host, "published_documents", id, "en")).Select(p => p.Key));
        await AssertDocumentKeysAsync(host, "published_documents", id, "en");

        // Changing a field from text to a number is refused, and the plan names the key and value index changes it would make.
        await PretendAppliedAsync(host, m =>
        {
            var lede = ManifestField(m, "sorted", "lede");
            lede["kind"] = "number";
            lede["format"] = "int32";
        });
        var changed = await PlanAsync(host);
        var unsupported = changed["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "unsupported" && (string?)s["field"] == "lede")!;
        Assert.Empty(unsupported["actions"]?.AsArray() ?? []);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        Assert.Equal(0, await IndexCountAsync(host, "aronia_f_sorted_lede"));
        Assert.Equal(1, await IndexCountAsync(host, "aronia_s_sorted_lede"));
    }

    [Fact]
    public async Task Missing_legacy_value_indexes_are_repaired_into_key_indexes_and_the_key_index_is_used()
    {
        await using var host = await StartAsync();
        // A database from before part 3: a sortable-only text field had a value index and no key index.
        await DropIndexAsync(host, "aronia_s_sorted_lede");
        await CreateIndexAsync(host, "aronia_f_sorted_lede", "sorted", "lede", key: false);
        var plan = await PlanAsync(host);
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "index" && (string?)s["field"] == "lede")!;
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "createIndex" && (string?)a["index"] == "aronia_s_sorted_lede");
        Assert.Contains(plan["steps"]!.AsArray(), s => (string?)s!["kind"] == "index"
            && s["actions"]!.AsArray().Any(a => (string?)a!["kind"] == "dropIndex" && (string?)a["index"] == "aronia_f_sorted_lede"));
        await ApplyAsync(host);
        Assert.Equal(0, await IndexCountAsync(host, "aronia_f_sorted_lede"));
        Assert.Equal(1, await IndexCountAsync(host, "aronia_s_sorted_lede"));

        // Seed enough rows for the planner to choose the key index, then explain the listing.
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("""
                    CREATE TEMP TABLE seed_sort_fields AS SELECT n, uuidv7() AS id FROM generate_series(1, 5000) n;
                    INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                        SELECT id, 'sortedPage', 'main', 'active', now(), '{"kind":"system","id":"seed","client":null}'::jsonb, 1 FROM seed_sort_fields;
                    INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys)
                        SELECT 'main', id, 'en', 'sortedPage',
                               jsonb_build_object('id', id::text, 'type', 'sortedPage', 'locale', 'en',
                                   'sys', jsonb_build_object('title', 'Title ' || n), 'fields', jsonb_build_object('lede', 'Value ' || n)),
                               'seed', now(), id::text,
                               jsonb_build_object('sys.title', 'A' || lpad(n::text, 8, '0') || '!a!' || lpad(n::text, 8, '0'),
                                                  'lede', 'B' || lpad(n::text, 8, '0') || '!a!' || lpad(n::text, 8, '0'))
                        FROM seed_sort_fields;
                    ANALYZE aronia.published_documents;
                    """);
            }
            else
            {
                await db.ExecuteAsync("""
                    CREATE TEMP TABLE seed_sort_fields AS WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 5000)
                        SELECT n, printf('01990000-0000-7000-8000-%012x', n) AS id FROM s;
                    INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                        SELECT id, 'sortedPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}', 1 FROM seed_sort_fields;
                    INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys)
                        SELECT 'main', id, 'en', 'sortedPage',
                               json_object('id', id, 'type', 'sortedPage', 'locale', 'en',
                                   'sys', json_object('title', 'Title ' || n), 'fields', json_object('lede', 'Value ' || n)),
                               'seed', '2026-01-01T00:00:00.000000Z', id,
                               json_object('sys.title', 'A' || printf('%08d', n) || '!a!' || printf('%08d', n),
                                           'lede', 'B' || printf('%08d', n) || '!a!' || printf('%08d', n))
                        FROM seed_sort_fields;
                    ANALYZE published_documents;
                    """);
            }
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }
        var page = Type("sortedPage");
        var query = new DocumentQuery(PublishedSource.Published, "main", ["en"], ["sortedPage"], null, QueryParser.ParseSort("lede", [page]), null, 50)
        {
            SiteScopedOnly = true,
        };
        if (!SqliteTestStorage.Selected)
        {
            var (sql, _, parameters) = Aronia.Postgres.QuerySql.Compile(query);
            await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using (var setup = new Npgsql.NpgsqlCommand("SET search_path = aronia", connection))
            {
                await setup.ExecuteNonQueryAsync(Ct);
            }
            await using var command = new Npgsql.NpgsqlCommand("EXPLAIN " + sql, connection);
            command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(0));
            }
            Assert.Contains("aronia_s_sortedPage_lede", string.Join("\n", lines), StringComparison.Ordinal);
        }
        else
        {
            await using var session = (Aronia.Sqlite.SqliteSession)await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
            var (compiled, _, sqlParameters) = Aronia.Sqlite.QuerySql.Compile(session.Db, query);
            var steps = session.Db.List("EXPLAIN QUERY PLAN " + compiled, r => r.GetString(3), sqlParameters);
            Assert.Contains(steps, step => step.Contains("aronia_s_sortedPage_lede", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Startup_rebuilds_sortable_field_keys_and_an_ordinary_restart_rebuilds_nothing()
    {
        await using var host = await StartAsync();
        var id = Guid.Parse(await CreateSortedAsync(host, "One", "Ålesund", subtitle: "Ørsta", tag: "Aasen"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        await AddVariantAsync(host, id.ToString(), "nb", "Hjem", "Blåbær", subtitle: "Ærfugl", tag: "Aasen");
        (await Cs.PatchAsync(host, id.ToString(), null, new JsonObject { ["lede"] = "Ørsta" }, "en")).Expect(HttpStatusCode.OK);
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            await db.ExecuteAsync("UPDATE published_documents SET sort_keys = NULL");
            await db.ExecuteAsync("UPDATE draft_documents SET sort_keys = NULL WHERE NOT tombstone");
            await db.ExecuteAsync("UPDATE overlay_documents SET sort_keys = NULL");
            await db.ExecuteAsync("DELETE FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey);
        }

        await using (var restarted = await host.RestartAsync())
        {
            await using (var session = await restarted.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
            {
                var schema = ContentSchema.From(ReadingModel.Model);
                Assert.Equal(DocumentSortKeys.MarkerFor(schema), await session.Content.GetSortKeysMarkerAsync(Ct));
            }
            await AssertDocumentKeysAsync(restarted, "published_documents", id, "en");
            await AssertDocumentKeysAsync(restarted, "published_documents", id, "nb");
            await AssertDocumentKeysAsync(restarted, "draft_documents", id, "en", Guid.Empty);
            Assert.Equal(new[] { id.ToString() }, await ApiListingAsync(restarted, "nb", "lede", [id.ToString()]));
            Assert.Equal(new[] { id.ToString() }, await ApiListingAsync(restarted, "en", "lede", [id.ToString()]));

            // The marker is current: an ordinary restart computes nothing (a sentinel stays where it was put).
            await Database.ExecuteAsync(restarted, "UPDATE aronia.published_documents SET sort_keys = '{}'::jsonb WHERE entry_id = $1 AND locale = 'en'", id);
            await using var again = await restarted.RestartAsync();
            Assert.Equal("{}", await Database.ScalarTextAsync(again, TestDb.Either(
                "SELECT sort_keys::text FROM aronia.published_documents WHERE entry_id = $1 AND locale = 'en'",
                "SELECT sort_keys FROM published_documents WHERE entry_id = $1 AND locale = 'en'"), id));

            // Without the marker the same database is rebuilt again.
            await Database.ExecuteAsync(again, "DELETE FROM aronia.system_keys WHERE name = $1", DocumentSortKeys.MarkerKey);
            await using var rebuilt = await again.RestartAsync();
            await AssertDocumentKeysAsync(rebuilt, "published_documents", id, "en");
        }
    }

    private static ContentSchema ManyFieldsSchema(int sortedFields, int sortedPageFields = 0)
    {
        var manifest = JsonNode.Parse(ReadingModel.Model.ManifestJson)!.AsObject();
        manifest["hash"] = $"sha256:many-{sortedFields}-{sortedPageFields}";
        static JsonArray Fields(JsonObject manifest, string type, int count, string prefix)
        {
            var baseField = (JsonObject)ManifestField(manifest, type, "lede").DeepClone();
            baseField.Remove("renamedFrom");
            baseField.Remove("filterable");
            baseField["sortable"] = true;
            baseField["required"] = false;
            baseField["nullable"] = true;
            var fields = new JsonArray((JsonNode)ManifestField(manifest, type, "heading").DeepClone());
            for (var i = 0; i < count; i++)
            {
                var field = (JsonObject)baseField.DeepClone();
                field["key"] = $"{prefix}{i:D4}";
                fields.Add(field);
            }
            return fields;
        }
        ManifestType(manifest, "sorted")["fields"] = Fields(manifest, "sorted", sortedFields, "field");
        if (sortedPageFields > 0)
        {
            ManifestType(manifest, "sortedPage")["fields"] = Fields(manifest, "sortedPage", sortedPageFields, "other");
        }
        return ContentSchema.Parse(manifest.ToJsonString());
    }

    [Fact]
    public async Task A_plan_refresh_extracts_only_the_refreshed_types_keys()
    {
        await using var host = await StartAsync();
        var schema = ManyFieldsSchema(sortedFields: 1, sortedPageFields: 510);
        var id = Guid.NewGuid();
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            await InsertDocumentAsync(db, id, "sorted", "en", new JsonObject { ["field0000"] = "Ålesund" }, "Title");
            await db.ExecuteAsync("UPDATE published_documents SET sort_keys = NULL WHERE entry_id = $1", id);
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Content.RefreshSortKeysAsync(schema, "sorted", Ct);
            await session.CommitAsync(Ct);
        }
        var keys = await StoredKeysAsync(host, "published_documents", id, "en");
        Assert.Equal(SortKeys.Of("Ålesund", "en"), (string?)keys["field0000"]);
        Assert.Equal(SortKeys.Of("Title", "en"), (string?)keys["sys.title"]);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(510)]
    public async Task A_refresh_and_the_startup_rebuild_handle_many_sortable_fields(int count)
    {
        await using var host = await StartAsync();
        var schema = ManyFieldsSchema(count);
        var id = Guid.NewGuid();
        var fields = new JsonObject();
        for (var i = 0; i < count; i++)
        {
            fields[$"field{i:D4}"] = $"Value {i:D4}";
        }
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            await InsertDocumentAsync(db, id, "sorted", "en", fields, "Title");
            await db.ExecuteAsync("UPDATE published_documents SET sort_keys = NULL WHERE entry_id = $1", id);
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }
        async Task AssertKeysAsync()
        {
            var keys = await StoredKeysAsync(host, "published_documents", id, "en");
            Assert.Equal(SortKeys.Of("Value 0000", "en"), (string?)keys["field0000"]);
            Assert.Equal(SortKeys.Of($"Value {count - 1:D4}", "en"), (string?)keys[$"field{count - 1:D4}"]);
            Assert.Equal(SortKeys.Of("Title", "en"), (string?)keys["sys.title"]);
        }
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Content.RefreshSortKeysAsync(schema, "sorted", Ct);
            await session.CommitAsync(Ct);
        }
        await AssertKeysAsync();
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Content.SetSortKeysMarkerAsync("v0", Ct);
            await session.Content.RebuildSortKeysAsync(DocumentSortKeys.MarkerFor(schema), schema, Ct);
            await session.CommitAsync(Ct);
        }
        await AssertKeysAsync();
    }

    [Fact]
    public async Task A_sortable_text_field_cursor_carries_the_key_version_and_refuses_a_bad_key()
    {
        await using var host = await StartAsync();
        var ids = new List<string>();
        foreach (var value in new[] { "Ålesund", "Bergen" })
        {
            var id = await CreateSortedAsync(host, value, value);
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            ids.Add(id);
        }
        var first = (await host.Query.GetJson("entries?site=main&type=sorted&sort=lede&limit=1")).Expect(HttpStatusCode.OK).Json;
        var next = (string)first["next"]!;
        (await host.Query.GetJson($"entries?site=main&type=sorted&sort=lede&limit=1&cursor={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK);

        var key = await host.Services.GetRequiredService<IStorage>().Query.GetSystemKeyAsync("query.cursor", Ct);
        var old = Aronia.Query.QueryCursor.Fingerprint("main", "en", "sorted", null, "lede");
        var oldCursor = Aronia.Query.QueryCursor.Encode(new KeysetPosition([SortKeys.Of("Ålesund", "en")], Guid.Parse(ids[1])), old, key);
        (await host.Query.GetJson($"entries?site=main&type=sorted&sort=lede&limit=1&cursor={Uri.EscapeDataString(oldCursor)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        var current = Aronia.Query.QueryCursor.Fingerprint("main", "en", "sorted", null, "lede", "keys:" + SortKeys.Version);
        var badKey = Aronia.Query.QueryCursor.Encode(new KeysetPosition([new string('x', SortKeys.MaxLength + 1)], Guid.Parse(ids[1])), current, key);
        (await host.Query.GetJson($"entries?site=main&type=sorted&sort=lede&limit=1&cursor={Uri.EscapeDataString(badKey)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        var notKey = Aronia.Query.QueryCursor.Encode(new KeysetPosition(["not a key"], Guid.Parse(ids[1])), current, key);
        (await host.Query.GetJson($"entries?site=main&type=sorted&sort=lede&limit=1&cursor={Uri.EscapeDataString(notKey)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
    }

    [Fact]
    public async Task A_hidden_sortable_field_is_refused_to_an_anonymous_reader_and_sorted_by_key_for_a_member_in_each_locale()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["from"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var words = new[] { "å", "aa", "ä", "z" };
        var ids = new List<string>();
        for (var i = 0; i < words.Length; i++)
        {
            var body = Entries.Article($"hidden-{i}", $"Heading {i}", author, parent: root, extra: new JsonObject { ["memberNote"] = words[i] });
            var id = await Entries.CreateAndPublishAsync(host, body);
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
            {
                ["locale"] = "nb",
                ["from"] = "en",
                ["fields"] = new JsonObject { ["heading"] = $"Heading nb {i}", ["slug"] = $"hidden-nb-{i}", ["memberNote"] = words[i] },
            })).Expect(HttpStatusCode.Created);
            (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
            ids.Add(id);
        }
        (await host.Query.GetJson("entries?site=docs&type=article&sort=memberNote")).Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Members", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        string[] Expected(string locale, bool descending)
        {
            var map = ids.ToDictionary(id => id, id => (words[ids.IndexOf(id)], locale), StringComparer.Ordinal);
            return Ordered(map, descending);
        }
        async Task<string[]> OrderAsync(string locale, bool descending)
        {
            var reply = await host.Query.GetJson(
                $"entries?site=docs&type=article&locale={locale}&sort={(descending ? "-" : "")}memberNote&limit=50&select=heading", PreviewTests.With(token));
            return [.. reply.Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!).Where(ids.Contains)];
        }
        Assert.Equal(Expected("en", false), await OrderAsync("en", false));
        var expectedEnDesc = Expected("en", false).Reverse().ToArray();
        Assert.Equal(expectedEnDesc, await OrderAsync("en", true));
        Assert.Equal(Expected("nb", false), await OrderAsync("nb", false));
        var expectedNbDesc = Expected("nb", false).Reverse().ToArray();
        Assert.Equal(expectedNbDesc, await OrderAsync("nb", true));
        Assert.NotEqual(Expected("en", false), Expected("nb", false));
        foreach (var id in ids)
        {
            await AssertDocumentKeysAsync(host, "published_documents", Guid.Parse(id), "en");
            await AssertDocumentKeysAsync(host, "published_documents", Guid.Parse(id), "nb");
        }
    }

    [Fact]
    public async Task A_listing_sorted_by_a_sortable_field_makes_the_same_round_trips_one_or_many_entries_and_the_key_index_has_statistics()
    {
        await using var host = await StartAsync();
        var ids = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var id = await CreateSortedAsync(host, $"Entry {i}", $"Lede {'Å'}{i}", subtitle: $"Sub {i}");
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            ids.Add(id);
        }
        async Task PageAsync() =>
            (await host.Query.GetJson("entries?site=main&type=sorted&sort=lede&limit=5&select=heading")).Expect(HttpStatusCode.OK);
        Assert.Equal(ids.Count, (await host.Query.GetJson("entries?site=main&type=sorted&sort=lede&limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Count);
        if (!SqliteTestStorage.Selected)
        {
            // The first use fetches the cursor key once; that isn't what this test measures.
            await PageAsync();
            var one = await DerivedDraftRouteTests.RoundTripsAsync(host, PageAsync);
            for (var i = 0; i < 5; i++)
            {
                var id = await CreateSortedAsync(host, $"More {i}", $"More {'Ø'}{i}");
                (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            }
            Assert.Equal(one, await DerivedDraftRouteTests.RoundTripsAsync(host, PageAsync));
        }
        else
        {
            // SQLite's planner statistics cover the key index as they do a value index.
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM sqlite_stat1 WHERE idx = 'aronia_s_sorted_lede'"));
            Assert.Equal("2000 2000 1000 5 1 1", await Database.ScalarTextAsync(host, "SELECT stat FROM sqlite_stat1 WHERE idx = 'aronia_s_sorted_lede'"));
        }
    }

    [Fact]
    public async Task The_rebuild_refreshes_document_keys_in_batches_of_a_thousand_on_both_storages()
    {
        await using var host = await StartAsync();
        var schema = ContentSchema.From(ReadingModel.Model);
        var ids = Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid()).ToArray();
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            foreach (var id in ids)
            {
                await db.ExecuteAsync(
                    "INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1, 'sorted', 'main', 'active', '2027-01-01T00:00:00.000000Z', $2::jsonb, 1)",
                    id, ActorJson);
                var doc = DocumentJson(id, "sorted", "en", Fields(lede: "Å" + id.ToString("N")[..4]), "Title " + id.ToString("N")[..4]);
                await db.ExecuteAsync(db.Of(
                    "INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES ('main', $1, 'en', 'sorted', $2::jsonb, 'seed', '2027-01-01T00:00:00.000000Z', $3, NULL)",
                    "INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES ('main', $1, 'en', 'sorted', $2, 'seed', '2027-01-01T00:00:00.000000Z', $3, NULL)"),
                    id, doc, id.ToString());
            }
            await db.ExecuteAsync("DELETE FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey);
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var content = session.Content;
            await content.RebuildSortKeysAsync(DocumentSortKeys.MarkerFor(schema), schema, Ct);
            var batches = content switch
            {
                Aronia.Postgres.PostgresContentStore pg => pg.SortKeyBatches,
                Aronia.Sqlite.SqliteContentStore sqlite => sqlite.SortKeyBatches,
                _ => throw new InvalidOperationException($"Unexpected content store {content.GetType().Name}."),
            };
            Assert.Equal(2, batches);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(0L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE sort_keys IS NULL"));
        Assert.Equal(1L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_keys WHERE name = $1", DocumentSortKeys.MarkerKey));
        await AssertDocumentKeysAsync(host, "published_documents", ids[0], "en");
        await AssertDocumentKeysAsync(host, "published_documents", ids[^1], "en");
    }

    [Fact]
    public async Task A_preview_stack_sorted_listing_answers_correctly_with_twenty_thousand_documents()
    {
        await using var host = await StartAsync();
        const int count = 20_000;
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync($$"""
                    CREATE TEMP TABLE seed_sorted AS
                        SELECT n, ('01990000-0000-7000-8000-' || lpad(to_hex(n), 12, '0'))::uuid AS id FROM generate_series(0, {{count - 1}}) n;
                    INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                        SELECT id, 'sortedPage', 'main', 'active', '2027-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}'::jsonb, 1 FROM seed_sorted;
                    INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys)
                        SELECT 'main', id, 'en', 'sortedPage',
                               jsonb_build_object('id', id::text, 'type', 'sortedPage', 'locale', 'en',
                                   'sys', jsonb_build_object('title', 'Title ' || n), 'fields', jsonb_build_object('lede', 'A' || lpad(n::text, 8, '0'))),
                               'seed', '2027-01-01T00:00:00.000000Z', id::text,
                               jsonb_build_object('sys.title', 'B' || lpad(n::text, 8, '0') || '!a!' || lpad(n::text, 8, '0'),
                                                  'lede', 'A' || lpad(n::text, 8, '0') || '!a!' || lpad(n::text, 8, '0'))
                        FROM seed_sorted;
                    """);
            }
            else
            {
                await db.ExecuteAsync($$"""
                    WITH RECURSIVE s(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM s WHERE n < {{count - 1}}),
                        seed_sorted AS (SELECT n, printf('01990000-0000-7000-8000-%012x', n) AS id FROM s)
                    INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                        SELECT id, 'sortedPage', 'main', 'active', '2027-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}', 1 FROM seed_sorted;
                    WITH RECURSIVE s(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM s WHERE n < {{count - 1}}),
                        seed_sorted AS (SELECT n, printf('01990000-0000-7000-8000-%012x', n) AS id FROM s)
                    INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys)
                        SELECT 'main', id, 'en', 'sortedPage',
                               json_object('id', id, 'type', 'sortedPage', 'locale', 'en',
                                   'sys', json_object('title', 'Title ' || n), 'fields', json_object('lede', 'A' || printf('%08d', n))),
                               'seed', '2027-01-01T00:00:00.000000Z', id,
                               json_object('sys.title', 'B' || printf('%08d', n) || '!a!' || printf('%08d', n),
                                           'lede', 'A' || printf('%08d', n) || '!a!' || printf('%08d', n))
                        FROM seed_sorted;
                    """);
            }
            // A shared draft sorts the first document last in the preview stack.
            var first = $"01990000-0000-7000-8000-{0:x12}";
            var draftDoc = $"{{\"id\":\"{first}\",\"type\":\"sortedPage\",\"locale\":\"en\",\"sys\":{{\"title\":\"Title 0\"}},\"fields\":{{\"lede\":\"Zzz\"}}}}";
            var draftKeys = """{"sys.title":"B00000000!a!00000000","lede":"Zzz!a!Zzz"}""";
            await db.ExecuteAsync(db.Of(
                """
                INSERT INTO aronia.draft_documents (layer_id, site_id, entry_id, locale, tombstone, type, visibility, schema_hash, published_at, etag, sort_keys, doc)
                VALUES ('00000000-0000-0000-0000-000000000000', 'main', $1::uuid, 'en', false, 'sortedPage', 'public', 'seed', '2027-01-01T00:00:00.000000Z', $2, $3::jsonb, $4::jsonb)
                """,
                """
                INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, tombstone, type, visibility, schema_hash, published_at, etag, sort_keys, doc)
                VALUES ('00000000-0000-0000-0000-000000000000', 'main', $1, 'en', 0, 'sortedPage', 'public', 'seed', '2027-01-01T00:00:00.000000Z', $2, $3, $4)
                """), first, first, draftKeys, draftDoc);
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }
        static string Id(int n) => $"01990000-0000-7000-8000-{n:x12}";
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var asc = (await host.Query.GetJson("entries?site=main&type=sortedPage&sort=lede&limit=50", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([.. Enumerable.Range(1, 50).Select(Id)], asc["items"]!.AsArray().Select(i => (string)i!["id"]!));
        var second = (await host.Query.GetJson(
            $"entries?site=main&type=sortedPage&sort=lede&limit=50&cursor={Uri.EscapeDataString((string)asc["next"]!)}", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([.. Enumerable.Range(51, 50).Select(Id)], second["items"]!.AsArray().Select(i => (string)i!["id"]!));
        var desc = (await host.Query.GetJson("entries?site=main&type=sortedPage&sort=-lede&limit=50", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([Id(0), .. Enumerable.Range(count - 49, 49).Reverse().Select(Id)], desc["items"]!.AsArray().Select(i => (string)i!["id"]!));
        var descSecond = (await host.Query.GetJson(
            $"entries?site=main&type=sortedPage&sort=-lede&limit=50&cursor={Uri.EscapeDataString((string)desc["next"]!)}", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([.. Enumerable.Range(count - 99, 50).Reverse().Select(Id)], descSecond["items"]!.AsArray().Select(i => (string)i!["id"]!));
        var titles = (await host.Query.GetJson("entries?site=main&type=sortedPage&sort=title&limit=50", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([.. Enumerable.Range(0, 50).Select(Id)], titles["items"]!.AsArray().Select(i => (string)i!["id"]!));
    }

    [Fact]
    public async Task A_fallback_chain_sorts_by_the_document_it_chooses_in_that_documents_locale()
    {
        await using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var both = Guid.NewGuid();
        var onlyEn = Guid.NewGuid();
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            await InsertDocumentAsync(db, both, "sorted", "nb", Fields(lede: "Ålesund"), "A");
            await InsertDocumentAsync(db, both, "sorted", "en", Fields(lede: "Alta"), "A", insertEntry: false);
            await InsertDocumentAsync(db, onlyEn, "sorted", "en", Fields(lede: "Bergen"), "B");
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }
        async Task<string[]> OrderAsync(IReadOnlyList<string> chain)
        {
            var type = Type("sorted");
            var query = new DocumentQuery(PublishedSource.Published, "main", chain, ["sorted"], null, QueryParser.ParseSort("lede", [type]), null, 10)
            {
                EntryIds = [both, onlyEn],
            };
            var page = await storage.Query.QueryDocumentsAsync(query, Ct);
            return [.. page.Items.Select(h => h.EntryId.ToString())];
        }
        // In nb, [b] comes before the nb key of "Ålesund"; in en, "Alta" comes before "Bergen".
        Assert.Equal(new[] { onlyEn.ToString(), both.ToString() }, await OrderAsync(["nb", "en"]));
        Assert.Equal(new[] { both.ToString(), onlyEn.ToString() }, await OrderAsync(["en"]));
    }

    [Fact]
    public async Task A_schema_plan_applied_at_startup_and_the_rebuild_agree_that_no_sortable_field_is_left_without_keys()
    {
        await using var host = await StartAsync();
        var id = Guid.Parse(await CreateSortedAsync(host, "One", "Ålesund", subtitle: "Zebra"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, id.ToString(), null, new JsonObject { ["lede"] = "Ørsta" }, "en")).Expect(HttpStatusCode.OK);
        await PretendAppliedAsync(host, m => ManifestField(m, "sorted", "lede").Remove("sortable"));
        await DropIndexAsync(host, "aronia_s_sorted_lede");
        await RemoveSortKeyAsync(host, "published_documents", "lede");
        await RemoveSortKeyAsync(host, "draft_documents", "lede");
        var schema = ContentSchema.From(ReadingModel.Model);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Content.SetSortKeysMarkerAsync("v1:sys.title", Ct);
            await session.CommitAsync(Ct);
        }

        await using var restarted = await host.RestartAsync();
        await using (var session = await restarted.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct))
        {
            Assert.Equal(DocumentSortKeys.MarkerFor(schema), await session.Content.GetSortKeysMarkerAsync(Ct));
        }
        Assert.Equal(1, await IndexCountAsync(restarted, "aronia_s_sorted_lede"));
        await AssertDocumentKeysAsync(restarted, "published_documents", id, "en");
        await AssertDocumentKeysAsync(restarted, "draft_documents", id, "en", Guid.Empty);
        Assert.Equal(new[] { id.ToString() }, await ApiListingAsync(restarted, "en", "lede", [id.ToString()]));
    }

    [Fact]
    public async Task The_rebuild_reads_a_sortable_fields_value_under_its_earlier_key_and_writes_the_current_fields_key()
    {
        await using var host = await StartAsync();
        var schema = ContentSchema.From(ReadingModel.Model);
        var id = Guid.NewGuid();
        await using (var db = await TestDb.OpenAsync(host))
        {
            if (!db.IsSqlite)
            {
                await db.ExecuteAsync("SET search_path = aronia");
            }
            var transaction = await db.BeginAsync();
            // Stored as the manifest before the rename wrote it: under 'blurb', with the old key's entry in sort_keys.
            await InsertDocumentAsync(db, id, "sorted", "en", Fields(), "A round");
            await db.ExecuteAsync(db.Of(
                "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields}', (doc -> 'fields') || '{\"blurb\":\"Ålesund\"}'::jsonb), sort_keys = '{\"sys.title\":\"x\",\"blurb\":\"old\"}'::jsonb WHERE entry_id = $1",
                "UPDATE published_documents SET doc = json_set(doc, '$.fields.blurb', 'Ålesund'), sort_keys = '{\"sys.title\":\"x\",\"blurb\":\"old\"}' WHERE entry_id = $1"), id);
            await db.ExecuteAsync("DELETE FROM system_keys WHERE name = $1", DocumentSortKeys.MarkerKey);
            await transaction.CommitAsync(Ct);
            await transaction.DisposeAsync();
        }
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Content.RebuildSortKeysAsync(DocumentSortKeys.MarkerFor(schema), schema, Ct);
            await session.CommitAsync(Ct);
        }
        var keys = await StoredKeysAsync(host, "published_documents", id, "en");
        Assert.Equal(SortKeys.Of("Ålesund", "en"), (string?)keys["deck"]);
        Assert.False(keys.ContainsKey("blurb"));
        await AssertDocumentKeysAsync(host, "published_documents", id, "en");
    }
}
