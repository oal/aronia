using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.PropertyTests;

/// <summary>
/// A published listing merged from index ranges (docs/spec/05-storage.md#read-model-query-api) answers as a plain reading of
/// the rule does: each entry's variant is the first locale of the chain that has a document, the reader and the filter judge
/// that one only, and the rows are in the order of its values, then the entry id. Random documents are written straight into the
/// read model, and every page of random listings is compared with that reading, and with the one statement over all matches
/// (which a query that names its entries takes).
/// </summary>
public sealed class ListingProperties
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 8;

    private static string? Seed => Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED");

    private const string Site = "fallbackchain";

    private static readonly string[] Locales = ["en", "nb", "nn"];

    private static readonly string[] Visibilities = ["public", "members", "staff"];

    private static readonly string[] Types = ["landingPage", "note", "author"];

    private sealed record Variant(string Locale, string Visibility, string? Title, string? Summary, int? Minutes, int PublishedAt, int UpdatedAt);

    private sealed record Item(Guid Id, string Type, string? Site, IReadOnlyList<Variant> Variants);

    private sealed record Listing(string Locale, string[]? Types, string Sort, string? Where, string[]? Visibility, int Limit);

    /// <summary>A filter of many terms, which only a listing of few ranges is merged with.</summary>
    private static readonly string Many = """{"or":[{"summary":{"eq":"alpha"}},""" + string.Join(",", Enumerable.Range(0, 16).Select(i => $$$"""{"summary":{"eq":"none{{{i}}}"}}""")) + "]}";

    private static readonly string[] Words = ["alpha", "beta", "gamma", "delta 2", "delta 10", "Alpha", "Æble", "æble", "Café", "Cafe\u0301", "100%", "a_b"];

    private static readonly Gen<string?> Word = Gen.Frequency((1, Gen.Const((string?)null)), (5, Gen.OneOfConst<string?>(Words)));

    private static readonly Gen<int?> Minutes = Gen.Frequency((1, Gen.Const((int?)null)), (4, Gen.Int[0, 3].Select(i => (int?)i)));

    /// <summary>A variant in each locale the entry has, most entries in several, with many ties and values that are missing.</summary>
    private static readonly Gen<Variant[]> Variants = Gen.Int[1, 7].SelectMany(present =>
        Gen.Select(Gen.OneOfConst(Visibilities[0], Visibilities[0], Visibilities[1], Visibilities[2]).Array[3], Word.Array[3], Word.Array[3], Minutes.Array[3],
            Gen.Int[0, 4].Array[3], Gen.Int[0, 4].Array[3], (visibility, title, summary, minutes, published, updated) =>
                Enumerable.Range(0, 3).Where(i => (present & (1 << i)) != 0)
                    .Select(i => new Variant(Locales[i], visibility[i], title[i], summary[i], minutes[i], published[i], updated[i])).ToArray()));

    private static readonly Gen<Item> Entry = Gen.Select(Gen.Guid, Gen.OneOfConst(Types), Gen.Bool, Variants,
        (id, type, sited, variants) => new Item(id, type, type == "landingPage" || (type == "note" && sited) ? Site : null, variants));

    private static readonly Gen<Listing> ListingOf = Gen.Select(
        Gen.OneOfConst(Locales),
        // Repeats among them, and more ranges than are merged.
        Gen.OneOfConst<string[]?>(null, ["landingPage"], ["note"], ["landingPage", "note"], ["note", "author"], ["landingPage", "landingPage"],
            ["note", "note", "author"], ["landingPage", "note", "author"]),
        Gen.OneOfConst("-publishedAt", "publishedAt", "title", "-title", "summary", "-summary", "readingMinutes", "-readingMinutes",
            "summary,-publishedAt", "-summary,title", "-publishedAt,title", "-updatedAt"),
        Gen.OneOfConst<string?>(null, null, """{"summary":{"eq":"alpha"}}""", """{"summary":{"ne":"beta"}}""", """{"summary":{"exists":false}}""",
            """{"locale":{"eq":"en"}}""", Many, """{"publishedAt":{"gte":"2027-01-01T00:00:02Z"}}""", """{"readingMinutes":{"gte":2}}""",
            """{"summary":{"containsText":"ÆBLE"}}""", """{"summary":{"containsText":"a_b"}}""", """{"summary":{"containsText":"%"}}""",
            """{"summary":{"containsText":"E\u0301"}}""", """{"summary":{"startsWith":"CAFÉ"}}""", """{"summary":{"startsWith":"alpha"}}"""),
        Gen.OneOfConst<string[]?>(null, ["public"], ["public", "members"]),
        // The Query API's largest limit among them.
        Gen.OneOfConst(1, 2, 3, 5, 500),
        (locale, types, sort, where, visibility, limit) => new Listing(locale, types, sort, where, visibility, limit))
        // A field sorts or filters only the types that have it.
        .Where(l => (!l.Sort.Contains("readingMinutes", StringComparison.Ordinal) && l.Where?.Contains("readingMinutes", StringComparison.Ordinal) != true)
                || l.Types is ["landingPage"] or ["landingPage", "landingPage"])
        .Where(l => !l.Sort.Contains("summary", StringComparison.Ordinal) || (l.Types is not null && !l.Types.Contains("author")))
        .Where(l => l.Where?.Contains("summary", StringComparison.Ordinal) != true || l.Types is ["landingPage"] or ["landingPage", "landingPage"]);

    [Fact]
    public async Task A_listing_is_the_chosen_variants_in_order()
    {
        await using var host = await AroniaTestHost.StartAsync<FallbackPropertyModel>(cms => cms.AddSite<MainSite>().AddSite<FallbackChainSite>().AddSite<FallbackRedirectSite>());
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var store = host.Services.GetRequiredService<IStorage>().Query;
        await using var db = await TestDb.OpenAsync(host);

        await Gen.Select(Entry.Array[0, 40], ListingOf.Array[12]).SampleAsync(async sample =>
        {
            var (entries, listings) = sample;
            await SeedAsync(db, entries);
            foreach (var listing in listings)
            {
                await CompareAsync(store, schema, entries, listing);
            }
        }, seed: Seed, iter: Iterations, threads: 1, print: s => string.Join("\n", s.Item1.Select(e => e.ToString() + " [" + string.Join("; ", e.Variants.Select(v => v.ToString())) + "]"))
            + "\n" + string.Join("\n", s.Item2.Select(l => $"{l} [{string.Join(",", l.Types ?? [])}] [{string.Join(",", l.Visibility ?? [])}]")));
    }

    /// <summary>
    /// A later locale is read up to the key of the row that filled the page from the earlier ones, so one tied with that row, and before it by id,
    /// is still on the page. Random entries take some forty samples to meet this.
    /// </summary>
    [Theory]
    [InlineData("-publishedAt", 3)]
    [InlineData("publishedAt", 1)]
    public async Task A_later_locale_ties_with_the_row_that_fills_the_page(string sort, int first)
    {
        await using var host = await AroniaTestHost.StartAsync<FallbackPropertyModel>(cms => cms.AddSite<MainSite>().AddSite<FallbackChainSite>().AddSite<FallbackRedirectSite>());
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        await using var db = await TestDb.OpenAsync(host);
        static Item Of(int id, string locale, int at) =>
            new(Guid.Parse($"01990000-0000-7000-8000-00000000000{id}"), "note", Site, [new Variant(locale, "public", null, null, null, at, at)]);
        // Three nb entries, so that the third fills a page of two, and an en one tied with it that comes first by id.
        Item[] entries = [Of(4, "nb", first), Of(2, "nb", 2), Of(3, "nb", 2), Of(1, "en", 2)];
        await SeedAsync(db, entries);

        await CompareAsync(host.Services.GetRequiredService<IStorage>().Query, schema, entries, new Listing("nb", ["note"], sort, null, null, 2));
    }

    /// <summary>
    /// A later locale's entry that lies between the row that fills the page and the row the offset skips to is still read: the bound is the
    /// page's own edge (offset + limit), not the limit alone.
    /// </summary>
    [Fact]
    public async Task A_later_locale_ties_with_the_row_that_fills_an_offset_page()
    {
        await using var host = await AroniaTestHost.StartAsync<FallbackPropertyModel>(cms => cms.AddSite<MainSite>().AddSite<FallbackChainSite>().AddSite<FallbackRedirectSite>());
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        await using var db = await TestDb.OpenAsync(host);
        static Item Of(int id, string locale, int at) =>
            new(Guid.Parse($"01990000-0000-7000-8000-00000000000{id}"), "note", Site, [new Variant(locale, "public", null, null, null, at, at)]);
        var store = host.Services.GetRequiredService<IStorage>().Query;
        var listing = new Listing("nb", ["note"], "-publishedAt", null, null, 2);

        // Five nb entries at 5, 4, 3, 2 and 1, and an en entry tied with the fourth, ahead of it by id.
        Item[] tie = [Of(5, "nb", 5), Of(4, "nb", 4), Of(3, "nb", 3), Of(2, "nb", 2), Of(6, "nb", 1), Of(1, "en", 2)];
        await SeedAsync(db, tie);
        await CompareAsync(store, schema, tie, listing);

        // Three nb entries and an en one just after the offset page's last row: only the later locale supplies the row that says there is a next.
        Item[] kept = [Of(5, "nb", 5), Of(4, "nb", 4), Of(3, "nb", 3), Of(1, "en", 2)];
        await SeedAsync(db, kept);
        await CompareAsync(store, schema, kept, listing);
    }

    private static async Task CompareAsync(IQueryStore store, ContentSchema schema, Item[] entries, Listing listing)
    {
        var types = (listing.Types ?? []).Select(t => schema.FindType(t)!).ToList();
        var chain = FallbackChainSite.Definition.FallbackChain(listing.Locale);
        var where = listing.Where is null ? null : QueryParser.ParseWhere(JsonNode.Parse(listing.Where)!.AsObject(), types);
        var sort = QueryParser.ParseSort(listing.Sort, types);
        var query = new DocumentQuery(ReadSource.Published, Site, chain, listing.Types, where, sort, listing.Visibility, listing.Limit)
        {
            SiteScopedOnly = types.Count > 0 && types.All(t => t.SiteScoped),
        };
        // The statement over all matches, for the same listing: naming every entry takes that shape.
        var whole = query with { EntryIds = [.. entries.Select(e => e.Id), Guid.Empty] };
        var ranges = (listing.Types?.Distinct().Count() ?? 0) * chain.Count * (query.SiteScopedOnly ? 1 : 2);
        // The long filter has an or and seventeen comparisons; the others are one comparison.
        var terms = listing.Where == Many ? 18 : listing.Where is null ? 0 : 1;
        Assert.Equal(listing.Types is null || listing.Sort == "-updatedAt" || (chain.Count == 1 && listing.Where is not null && !query.SiteScopedOnly)
            || ranges > DocumentQuery.MaxRanges || ranges * terms > DocumentQuery.MaxRangeTerms, query.RangeTypes is null);
        Assert.Null(whole.RangeTypes);

        var expected = Expected(entries, listing, chain);
        foreach (var (name, page) in new[] { ("merged", query), ("whole", whole) })
        {
            var read = new List<(Guid, string)>();
            KeysetPosition? after = null;
            while (true)
            {
                var hits = (await store.QueryDocumentsAsync(page with { After = after }, TestContext.Current.CancellationToken)).Items;
                Assert.True(hits.Count <= listing.Limit + 1, $"{name}: {hits.Count} rows for a page of {listing.Limit}");
                read.AddRange(hits.Take(listing.Limit).Select(h => (h.EntryId, h.Locale)));
                if (hits.Count <= listing.Limit)
                {
                    break;
                }
                after = new(hits[listing.Limit - 1].SortValues, hits[listing.Limit - 1].EntryId);
                Assert.True(read.Count <= entries.Length, $"{name}: the pages don't end");
            }
            Assert.True(expected.SequenceEqual(read), $"{name} {listing}:\nexpected {string.Join(" ", expected)}\nread     {string.Join(" ", read)}");
        }

        // Offsets: a page equals the reference skipped to there with its total, and the cursor from its last row reads on.
        foreach (var offset in new[] { 0, 1, 2, 5, expected.Count, expected.Count + 1 }.Distinct())
        {
            foreach (var (name, page) in new[] { ("merged", query), ("whole", whole) })
            {
                var first = await store.QueryDocumentsAsync(page with { Offset = offset, After = null, Count = true }, TestContext.Current.CancellationToken);
                Assert.True(first.Items.Count <= listing.Limit + 1, $"{name} offset {offset}: {first.Items.Count} rows for a page of {listing.Limit}");
                Assert.Equal((long?)expected.Count, first.Total);
                var want = expected.Skip(offset).Take(listing.Limit).ToList();
                var got = first.Items.Take(listing.Limit).Select(h => (h.EntryId, h.Locale)).ToList();
                Assert.True(want.SequenceEqual(got), $"{name} offset {offset} {listing}:\nexpected {string.Join(" ", want)}\nread     {string.Join(" ", got)}");
                Assert.True(first.Items.Count > listing.Limit == offset + listing.Limit < expected.Count,
                    $"{name} offset {offset}: {first.Items.Count} rows, {expected.Count} matches");
                if (first.Items.Count > listing.Limit)
                {
                    var last = first.Items[listing.Limit - 1];
                    var next = await store.QueryDocumentsAsync(page with { Offset = 0, After = new(last.SortValues, last.EntryId), Count = true }, TestContext.Current.CancellationToken);
                    Assert.Equal((long?)expected.Count, next.Total);
                    var wantNext = expected.Skip(offset + listing.Limit).Take(listing.Limit).ToList();
                    var gotNext = next.Items.Take(listing.Limit).Select(h => (h.EntryId, h.Locale)).ToList();
                    Assert.True(wantNext.SequenceEqual(gotNext), $"{name} offset {offset}, then cursor {listing}:\nexpected {string.Join(" ", wantNext)}\nread     {string.Join(" ", gotNext)}");
                }
            }
        }
    }

    private static List<(Guid, string)> Expected(Item[] entries, Listing listing, IReadOnlyList<string> chain)
    {
        var chosen = new List<(Item Entry, Variant Variant)>();
        foreach (var entry in entries)
        {
            if (entry.Site is not (null or Site) || (listing.Types is { } types && !types.Contains(entry.Type))
                || (listing.Types is ["landingPage"] && entry.Site is null))
            {
                continue;
            }
            var variant = chain.Select(l => entry.Variants.FirstOrDefault(v => v.Locale == l)).FirstOrDefault(v => v is not null);
            if (variant is null || (listing.Visibility is { } seen && !seen.Contains(variant.Visibility)) || !Matches(variant, listing.Where))
            {
                continue;
            }
            chosen.Add((entry, variant));
        }
        chosen.Sort((a, b) =>
        {
            foreach (var part in listing.Sort.Split(','))
            {
                var descending = part[0] == '-';
                var (x, y) = (Value(a.Variant, part.TrimStart('-')), Value(b.Variant, part.TrimStart('-')));
                // Missing values come last ascending and first descending.
                var compared = x is null || y is null ? (x is null).CompareTo(y is null)
                    : x is string text ? string.CompareOrdinal(text, (string)y) : ((int)x).CompareTo((int)y);
                if (compared != 0)
                {
                    return descending ? -compared : compared;
                }
            }
            return string.CompareOrdinal(a.Entry.Id.ToString(), b.Entry.Id.ToString());
        });
        return [.. chosen.Select(c => (c.Entry.Id, c.Variant.Locale))];
    }

    private static object? Value(Variant variant, string key) => key switch
    {
        "publishedAt" => variant.PublishedAt,
        "updatedAt" => variant.UpdatedAt,
        "readingMinutes" => variant.Minutes,
        "title" => variant.Title is null ? null : SortKeys.Of(variant.Title, variant.Locale),
        _ => variant.Summary is null ? null : SortKeys.Of(variant.Summary, variant.Locale),
    };

    private static bool Matches(Variant variant, string? where)
    {
        if (where is null)
        {
            return true;
        }
        if (where.Contains("\"containsText\"", StringComparison.Ordinal) || where.Contains("\"startsWith\"", StringComparison.Ordinal))
        {
            if (variant.Summary is not { } text)
            {
                return false;
            }
            var operation = JsonNode.Parse(where)!["summary"]!.AsObject().Single();
            var asked = ((string)operation.Value!).Normalize(NormalizationForm.FormC);
            var normalized = text.Normalize(NormalizationForm.FormC);
            return operation.Key == "containsText"
                ? normalized.Contains(asked, StringComparison.OrdinalIgnoreCase)
                : normalized.StartsWith(asked, StringComparison.OrdinalIgnoreCase);
        }
        return where switch
        {
            """{"summary":{"eq":"alpha"}}""" => variant.Summary == "alpha",
            """{"summary":{"ne":"beta"}}""" => variant.Summary != "beta",
            """{"summary":{"exists":false}}""" => variant.Summary is null,
            _ when where == Many => variant.Summary == "alpha",
            """{"locale":{"eq":"en"}}""" => variant.Locale == "en",
            """{"publishedAt":{"gte":"2027-01-01T00:00:02Z"}}""" => variant.PublishedAt >= 2,
            _ => variant.Minutes >= 2,
        };
    }

    private static DateTimeOffset At(int second) => new(2027, 1, 1, 0, 0, second, TimeSpan.Zero);

    /// <summary>The entries' read model, replacing the last sample's.</summary>
    private static async Task SeedAsync(TestDb db, Item[] entries)
    {
        await db.ExecuteAsync(TestDb.Either("DELETE FROM aronia.published_documents", "DELETE FROM published_documents"));
        await db.ExecuteAsync(TestDb.Either("DELETE FROM aronia.entries", "DELETE FROM entries"));
        const string actor = """{"kind":"system","id":"seed","client":null}""";
        var sql = new StringBuilder();
        var rows = new JsonArray();
        var documents = new JsonArray();
        foreach (var entry in entries)
        {
            rows.Add((JsonNode)new JsonObject { ["id"] = entry.Id.ToString(), ["type"] = entry.Type, ["site"] = entry.Site });
            foreach (var v in entry.Variants)
            {
                var updated = At(v.UpdatedAt).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                var keys = new JsonObject();
                if (v.Title is not null)
                {
                    keys["sys.title"] = SortKeys.Of(v.Title, v.Locale);
                }
                if (v.Summary is not null)
                {
                    keys["summary"] = SortKeys.Of(v.Summary, v.Locale);
                }
                documents.Add((JsonNode)new JsonObject
                {
                    ["site"] = entry.Site, ["id"] = entry.Id.ToString(), ["locale"] = v.Locale, ["type"] = entry.Type, ["visibility"] = v.Visibility,
                    ["doc"] = new JsonObject
                    {
                        ["id"] = entry.Id.ToString(), ["type"] = entry.Type, ["locale"] = v.Locale,
                        ["sys"] = new JsonObject { ["updatedAt"] = updated, ["createdAt"] = updated },
                        ["fields"] = new JsonObject { ["summary"] = v.Summary, ["readingMinutes"] = v.Minutes },
                    },
                    ["at"] = v.PublishedAt, ["keys"] = keys,
                });
            }
        }
        await db.ExecuteAsync(db.Of(
            """
            INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT (r ->> 'id')::uuid, r ->> 'type', r ->> 'site', 'active', now(), $2::jsonb FROM jsonb_array_elements($1::jsonb) r
            """,
            """
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT value ->> 'id', value ->> 'type', value ->> 'site', 'active', '2027-01-01T00:00:00.0000000+00:00', $2 FROM json_each($1)
            """), rows.ToJsonString(), actor);
        await db.ExecuteAsync(db.Of(
            """
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, sort_keys)
            SELECT r ->> 'site', (r ->> 'id')::uuid, r ->> 'locale', r ->> 'type', r ->> 'visibility', r -> 'doc', 'seed',
                   timestamptz '2027-01-01T00:00:00Z' + make_interval(secs => (r ->> 'at')::int), 'x', r -> 'keys'
            FROM jsonb_array_elements($1::jsonb) r
            """,
            """
            INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, sort_keys)
            SELECT value ->> 'site', value ->> 'id', value ->> 'locale', value ->> 'type', value ->> 'visibility', value -> 'doc', 'seed',
                   '2027-01-01T00:00:0' || (value ->> 'at') || '.000000Z', 'x', value -> 'keys'
            FROM json_each($1)
            """), documents.ToJsonString());
    }
}
