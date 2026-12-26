using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.EntityFrameworkCore;
using Aronia.Operations.Entries;
using Aronia.Query;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.EntityFrameworkCore;
using Model = Aronia.TestModel;

namespace Aronia.IntegrationTests.EntityFramework;

/// <summary>The test model with authors allowed in the docs site only, so none of them can be shared.</summary>
internal sealed class DocsAuthorsModel : IContentModel
{
    private static readonly Lazy<ContentModel> Built = new(() =>
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.Model.ManifestJson)!.AsObject();
        manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "author")!["allowedSites"] = new JsonArray("docs");
        var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        manifest["hash"] = hash;
        return new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types, TestModel.TestModel.Model.Sites);
    });

    public static ContentModel Model => Built.Value;
}

public sealed partial class EntityFrameworkBridgeTests
{
    private static async Task<Guid> PublishTagAsync(AroniaTestHost host, string? site, string label, string? nb = null)
    {
        var created = await host.ExecuteAsync(new CreateEntry { Type = "tag", Site = site, Fields = new JsonObject { ["label"] = label } });
        var id = created.Entry.Id;
        await host.ExecuteAsync(new PublishEntry { Entry = id });
        if (nb is not null)
        {
            await host.ExecuteAsync(new UpdateEntry { Entry = id, Locale = "nb", Target = "shared", Set = new JsonObject { ["label"] = nb } });
            await host.ExecuteAsync(new PublishEntry { Entry = id, Locales = ["nb"] });
        }
        return id;
    }

    private static async Task<Guid[]> ListedByApiAsync(AroniaTestHost host, string site, string type, string locale) =>
        Sorted([.. JsonNode.Parse(await host.Query.GetStringAsync(new Uri($"entries?site={site}&type={type}&locale={locale}&select=sys&limit=200", UriKind.Relative), Ct))!
            ["items"]!.AsArray().Select(i => Guid.Parse((string)i!["id"]!))]);

    private static async Task<Guid[]> IdsAsync<T>(IQueryable<PublishedDocument<T>> query) where T : class, IEntry =>
        Sorted([.. (await query.Select(d => d.Id).ToListAsync(Ct)).Select(d => d.Id)]);

    [Fact]
    public async Task A_type_that_may_be_shared_reads_the_sites_own_entries_and_the_shared_ones()
    {
        await using var host = await AroniaTestHost.StartAsync<DocsAuthorsModel>(cms => cms.AddSite<Model.DocsSite>().AddSite<Model.CanonicalSite>());
        var shared = await PublishTagAsync(host, null, "Shared", nb: "Delt");
        var docs = await PublishTagAsync(host, "docs", "Docs");
        var canonical = await PublishTagAsync(host, "canonical", "Canonical", nb: "Kanonisk");
        var members = await PublishTagAsync(host, "docs", "Members");
        await host.ExecuteAsync(new SetEntryVisibility { Entry = members, Visibility = ["members"] });
        await host.ExecuteAsync(new PublishEntry { Entry = members });
        var author = (await host.ExecuteAsync(new CreateEntry { Type = "author", Site = "docs", Fields = new JsonObject { ["name"] = "Ingrid" } })).Entry.Id;
        await host.ExecuteAsync(new PublishEntry { Entry = author });
        await using var db = new ReadOnlyDb(EntityFrameworkTestOptions.For<ReadOnlyDb>(host));

        foreach (var (site, expected) in new[] { ("docs", Sorted(shared, docs)), ("canonical", Sorted(shared, canonical)) })
        {
            foreach (var locale in new[] { "en", "nb" })
            {
                var tags = db.Published<Model.Tag>(site, locale);
                Assert.Equal(expected, await IdsAsync(tags));
                Assert.Equal(await ListedByApiAsync(host, site, "tag", locale), await IdsAsync(tags));
            }
        }
        // The chain picks a variant of the same entry: nb where it is published, en otherwise.
        var nbDocs = (await db.Published<Model.Tag>("docs", "nb").ToListAsync(Ct)).ToDictionary(d => d.Id.Id, d => (d.Locale, d.SiteId, d.Entry.Label));
        Assert.Equal(("nb", (string?)null, "Delt"), nbDocs[shared]);
        Assert.Equal(("en", "docs", "Docs"), nbDocs[docs]);
        Assert.Equal(("nb", "canonical", "Kanonisk"), (await db.Published<Model.Tag>("canonical", "nb").ToListAsync(Ct))
            .Where(d => d.Id.Id == canonical).Select(d => (d.Locale, d.SiteId, d.Entry.Label)).Single());
        // Who may see it applies after the chain.
        Assert.Equal(Sorted(shared, docs, members), await IdsAsync(db.Published<Model.Tag>("docs", "nb", Reader.WithGroups(["members"]))));
        // A type allowed in one site has only that site's entries.
        Assert.Equal([author], await IdsAsync(db.Published<Model.Author>("docs", "en")));
        Assert.Equal(await ListedByApiAsync(host, "docs", "author", "en"), await IdsAsync(db.Published<Model.Author>("docs", "en")));
        Assert.Equal("docs", (await db.Published<Model.Author>("docs", "en").SingleAsync(Ct)).SiteId);
        Assert.Throws<ArgumentException>(() => db.Published<Model.Author>("canonical", "en"));
        // Joins by the entry's id and field filters see both kinds.
        var asked = new Ref<Model.Tag>[] { docs, shared, canonical };
        Assert.Equal(Sorted(shared, docs), await IdsAsync(db.Published<Model.Tag>("docs", "nb").Where(d => asked.Contains(d.Id))));
        Assert.Equal([docs], await IdsAsync(db.Published<Model.Tag>("docs", "en").Where(d => d.Field(t => t.Label) == "Docs")));
    }

    [Fact]
    public async Task Listings_and_joins_of_a_type_that_may_be_shared_use_indexes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, SqliteIndexes);
        await using var host = await AroniaTestHost.StartAsync<DocsAuthorsModel>(cms => cms.AddSite<Model.DocsSite>().AddSite<Model.CanonicalSite>());
        await using var db = new TagDb(EntityFrameworkTestOptions.For<TagDb>(host));
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript(), Ct);
        // Many tags of another site, few of this one and few shared: a read of the whole type would be the wrong plan.
        await Database.ExecuteAsync(host, """
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), 'tag', CASE WHEN n <= 20000 THEN 'canonical' WHEN n <= 20100 THEN 'docs' END, 'active', now(), '{"kind":"system","id":"seed"}'
                FROM generate_series(1, 20200) n RETURNING id, site_id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT site_id, id, 'en', 'tag', jsonb_build_object('fields', jsonb_build_object('label', 'Seeded')), 'seed', now(), 'seed' FROM e
            """);
        await Database.ExecuteAsync(host, "SELECT aronia.refresh_entry_find_keys(ARRAY(SELECT id FROM aronia.entries WHERE created_by ->> 'id' = 'seed'), '{}')");
        var ids = await db.Published<Model.Tag>("docs", "en").Select(d => d.Id).Take(20).ToListAsync(Ct);
        db.Marks.AddRange(ids.Select(id => new Mark { Tag = id }));
        await db.SaveChangesAsync(Ct);
        await Database.ExecuteAsync(host, "ANALYZE aronia.published_documents");
        await Database.ExecuteAsync(host, "ANALYZE shop.marks");

        var listing = await ExplainAsync(db, db.Published<Model.Tag>("docs", "en").OrderByDescending(d => d.PublishedAt).Take(20).Select(d => d.Id));
        Assert.DoesNotContain("Seq Scan", listing, StringComparison.Ordinal);
        Assert.Contains("(site_id IS NULL)", listing, StringComparison.Ordinal);
        Assert.Contains("(site_id = 'docs'::text)", listing, StringComparison.Ordinal);
        var joined = await ExplainAsync(db, db.Marks.Join(db.Published<Model.Tag>("docs", "en"), m => m.Tag, d => d.Id, (m, d) => d.Id));
        Assert.Contains("published_documents_key", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on published_documents", joined, StringComparison.Ordinal);
    }
}

public sealed class Mark
{
    public int Id { get; set; }
    public Ref<Model.Tag> Tag { get; set; } = null!;
    public int Rank { get; set; }
}

public sealed class TagDb(DbContextOptions<TagDb> options) : DbContext(options)
{
    public DbSet<Mark> Marks => Set<Mark>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // SQLite has no schemas.
        if (Database.IsNpgsql())
        {
            modelBuilder.HasDefaultSchema("shop");
        }
        modelBuilder.Entity<Mark>().ToTable("marks");
    }
}
