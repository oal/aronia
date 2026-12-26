using System.Globalization;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.EntityFrameworkCore;
using Aronia.Query;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Model = Aronia.TestModel;

namespace Aronia.Sqlite.Tests;

/// <summary><c>Published&lt;T&gt;</c> through a fallback chain: the same rows for any chain, and plans that seek each entry.</summary>
public sealed partial class EntityFrameworkTests
{
    /// <summary>The test model with five locales in the docs site and chains of two to five in different orders.</summary>
    private sealed class ChainModel : IContentModel
    {
        private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Fallbacks = new Dictionary<string, IReadOnlyList<string>>
        {
            ["en"] = ["nn", "nb"],
            ["nb"] = ["en"],
            ["nn"] = ["nb", "en"],
            ["sv"] = ["nn", "nb", "en"],
            ["da"] = ["sv", "nn", "nb", "en"],
        };

        public static readonly string[] Locales = ["en", "nb", "nn", "sv", "da"];

        public static ContentModel Model { get; } = Build();

        private static ContentModel Build()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var docs = manifest["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
            docs["locales"] = new JsonArray([.. Locales.Select(l => (JsonNode)l)]);
            docs["fallbacks"] = new JsonObject(Fallbacks.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)new JsonArray([.. f.Value.Select(l => (JsonNode)l)]))));
            var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
            manifest["hash"] = hash;
            var sites = Aronia.TestModel.TestModel.Model.Sites
                .Select(s => s.Id == "docs" ? new SiteDefinition(s.Id, Locales, s.UrlStrategy, Fallbacks) { FallbackRouting = s.FallbackRouting } : s).ToList();
            return new ContentModel(manifest.ToJsonString(), hash, Aronia.TestModel.TestModel.Model.Types, sites);
        }
    }

    private sealed class ChainedDocsSite : ISite
    {
        public static SiteDefinition Definition => ChainModel.Model.Sites.Single(s => s.Id == "docs");
    }

    private sealed record Seeded(Guid Id, string? Site, string Type, IReadOnlyDictionary<string, string> Visibility);

    private static Task<SqliteHost> StartChainedAsync() =>
        SqliteHost.StartAsync(model: cms => cms.AddContentModel<ChainModel>().AddSite<Model.MainSite>().AddSite<ChainedDocsSite>());

    private static async Task SeedAsync(SqliteHost host, IReadOnlyList<Seeded> entries)
    {
        await using var connection = new SqliteConnection($"Data Source={host.Path};Pooling=False");
        await connection.OpenAsync(Ct);
        SqliteDb.Register(connection);
        await using var transaction = connection.BeginTransaction();
        foreach (var entry in entries)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                    VALUES ($id, $type, $site, 'active', '2027-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}', 1);
                INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag)
                    SELECT $site, $id, key, $type, value, '{"fields":{}}', 'seed', '2027-01-01T00:00:00.000000Z', 'seed' FROM json_each($visibility);
                """;
            insert.Parameters.AddWithValue("$id", entry.Id.ToString("D", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$type", entry.Type);
            insert.Parameters.AddWithValue("$site", (object?)entry.Site ?? DBNull.Value);
            insert.Parameters.AddWithValue("$visibility", new JsonObject(entry.Visibility.Select(v => KeyValuePair.Create(v.Key, (JsonNode?)v.Value))).ToJsonString());
            await insert.ExecuteNonQueryAsync(Ct);
        }
        await transaction.CommitAsync(Ct);
    }

    private static List<Seeded> Random(int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, 300).Select(_ =>
        {
            var type = random.Next(2) == 0 ? "tag" : "landingPage";
            // A page is a site's; a tag may be shared.
            var site = random.Next(type == "tag" ? 3 : 2) switch { 0 => "docs", 1 => "main", _ => null };
            var locales = ChainModel.Locales.Where(_ => random.Next(2) == 0).DefaultIfEmpty("en");
            var visibility = locales.ToDictionary(l => l, _ => random.Next(6) switch { 0 => "members", 1 => "signedIn", _ => "public" });
            return new Seeded(Guid.CreateVersion7(), site, type, visibility);
        })];
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_fallback_chain_reads_the_first_locale_an_entry_has_whatever_the_chain(int seed)
    {
        await using var host = await StartChainedAsync();
        var entries = Random(seed);
        await SeedAsync(host, entries);
        await using var db = await ShopAsync(host);
        foreach (var locale in ChainedDocsSite.Definition.Locales)
        {
            foreach (var (reader, admits) in new (Reader, string[])[] { (Reader.Anonymous, ["public"]), (Reader.WithGroups(["members"]), ["public", "signedIn", "members"]) })
            {
                await CompareAsync<Model.Tag>("tag", locale, reader, admits);
                await CompareAsync<Model.LandingPage>("landingPage", locale, reader, admits);
            }
        }

        async Task CompareAsync<T>(string type, string locale, Reader reader, string[] admits) where T : class, IEntry
        {
            var chain = ChainedDocsSite.Definition.FallbackChain(locale);
            var expected = entries.Where(e => e.Type == type && (e.Site == "docs" || (e.Site is null && type == "tag")))
                .Select(e => (e.Id, e.Site, Locale: chain.FirstOrDefault(e.Visibility.ContainsKey), e.Visibility))
                .Where(e => e.Locale is not null && admits.Contains(e.Visibility[e.Locale]))
                .Select(e => (e.Id, e.Site, Locale: e.Locale!)).OrderBy(e => e.Id).ToList();
            var documents = db.Published<T>(ChainedDocsSite.Definition, locale, reader);
            var listed = (await documents.ToListAsync(Ct)).Select(d => (d.Id.Id, Site: d.SiteId, d.Locale)).OrderBy(e => e.Id).ToList();
            Assert.Equal(expected, listed);
            Assert.Equal(expected.Count, await documents.CountAsync(Ct));
            // By id, as a join seeks them: what is asked for is there once or not at all.
            var asked = entries.Where((_, i) => i % 3 == 0).Select(e => new Ref<T>(e.Id)).ToArray();
            var found = (await documents.Where(d => asked.Contains(d.Id)).Select(d => d.Id).ToListAsync(Ct)).Select(r => r.Id).Order().ToList();
            Assert.Equal(expected.Select(e => e.Id).Where(id => asked.Any(a => a.Id == id)).Order(), found);
        }
    }

    [Theory]
    [InlineData("nb")] // A chain of two.
    [InlineData("nn")] // Of three.
    [InlineData("sv")] // Of four.
    [InlineData("da")] // Of five.
    public async Task Joins_through_a_fallback_chain_seek_each_entry(string locale)
    {
        await using var host = await StartChainedAsync();
        var commands = new Recording();
        await using var db = new TagDb(Options<TagDb>(host.Services,
            o => o.UseSqlite($"Data Source={AppPath(host, "tags.db")}", x => x.UseAronia(host.Services)).AddInterceptors(commands)));
        await db.Database.EnsureCreatedAsync(Ct);
        await using var shop = await ShopAsync(host);
        var tags = db.Published<Model.Tag>(ChainedDocsSite.Definition, locale);
        var pages = shop.Published<Model.LandingPage>(ChainedDocsSite.Definition, locale);
        var twice = from m in db.Marks join x in tags on m.Tag equals x.Id join y in tags on m.Tag equals y.Id select m.Id;
        var pagesTwice = from r in shop.Reviews join x in pages on r.Page equals x.Id join y in pages on r.Page equals y.Id select r.Id;

        foreach (var (query, entryIndex) in new (IQueryable<int>, string)[]
        {
            (twice, "published_documents_entry (entry_id=?)"),
            (from m in db.Marks from x in tags.Where(d => d.Id == m.Tag).DefaultIfEmpty() from y in tags.Where(d => d.Id == m.Tag).DefaultIfEmpty() select m.Id,
                "published_documents_entry (entry_id=?)"),
            (pagesTwice, "published_documents_key (<expr>=? AND entry_id=?)"),
        })
        {
            var context = query == pagesTwice ? (DbContext)shop : db;
            var plan = await PlanAsync(context, query);
            var lines = plan.Split('\n');
            var searches = lines.Where(line => line.StartsWith("SEARCH pd ", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, searches.Count);
            Assert.All(searches, search => Assert.Contains(entryIndex, search, StringComparison.Ordinal));
            Assert.DoesNotContain("MATERIALIZE", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("CO-ROUTINE", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("AUTOMATIC", plan, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("nb", 2)]
    [InlineData("nn", 3)]
    [InlineData("sv", 4)]
    [InlineData("da", 5)]
    public async Task A_listing_through_a_fallback_chain_seeks_each_locale_and_reads_nothing_else(string locale, int chain)
    {
        await using var host = await StartChainedAsync();
        var commands = new Recording();
        await using var db = new TagDb(Options<TagDb>(host.Services,
            o => o.UseSqlite($"Data Source={AppPath(host, "tags.db")}", x => x.UseAronia(host.Services)).AddInterceptors(commands)));
        await db.Database.EnsureCreatedAsync(Ct);
        await using var shop = new ShopDb(Options<ShopDb>(host.Services,
            o => o.UseSqlite($"Data Source={AppPath(host, "shop.db")}", x => x.UseAronia(host.Services)).AddInterceptors(commands)));
        await shop.Database.EnsureCreatedAsync(Ct);
        // A branch for each locale of the chain: of the site's and of the shared for a tag, of the site's for a page.
        await ListAsync(db, db.Published<Model.Tag>(ChainedDocsSite.Definition, locale), 2 * chain, "(site_id=? AND type=? AND locale=?)",
            t => t.Field(x => x.Label) == "Ridge");
        await ListAsync(shop, shop.Published<Model.LandingPage>(ChainedDocsSite.Definition, locale), chain, "locale=?",
            p => p.Field(x => x.Heading) == "Ridge");

        async Task ListAsync<T>(DbContext context, IQueryable<PublishedDocument<T>> documents, int branches, string seek,
            Expression<Func<PublishedDocument<T>, bool>> filter) where T : class, IEntry
        {
            foreach (var run in new Func<Task>[]
            {
                () => documents.Select(d => d.Id).Take(20).ToListAsync(Ct),
                () => documents.OrderBy(d => d.Id).Select(d => d.Id).Take(20).ToListAsync(Ct),
                () => documents.OrderByDescending(d => d.Id).Select(d => d.Id).Skip(20).Take(20).ToListAsync(Ct),
                () => documents.OrderByDescending(d => d.PublishedAt).Select(d => d.Id).Take(20).ToListAsync(Ct),
                () => documents.CountAsync(Ct),
                () => documents.AnyAsync(Ct),
                () => documents.Where(filter).Select(d => d.Id).ToListAsync(Ct),
            })
            {
                await run();
                var plan = await ExplainAsync(context, commands.Last);
                Assert.DoesNotContain("SCAN pd", plan, StringComparison.Ordinal);
                Assert.DoesNotContain("ANY(site_id)", plan, StringComparison.Ordinal);
                var searches = plan.Split('\n').Where(line => line.StartsWith("SEARCH pd ", StringComparison.Ordinal)).ToList();
                Assert.Equal(branches, searches.Count);
                Assert.All(searches, search => Assert.Contains(seek, search, StringComparison.Ordinal));
            }
        }
    }
}
