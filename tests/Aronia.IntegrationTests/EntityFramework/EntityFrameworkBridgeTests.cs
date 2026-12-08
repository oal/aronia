using System.Data.Common;
using Aronia.EntityFrameworkCore;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Query;
using Aronia.Testing;
using Example.Model;
using Microsoft.EntityFrameworkCore;

namespace Aronia.IntegrationTests.EntityFramework;

/// <summary>A host app's own table beside Aronia's, with references to entries.</summary>
public sealed class Review
{
    public int Id { get; set; }
    public Ref<Article> Article { get; set; } = null!;
    public Ref<Author>? Reviewer { get; set; }
    public int Rating { get; set; }
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Review> Reviews => Set<Review>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("shop");
        modelBuilder.Entity<Review>().ToTable("reviews");
    }
}

public sealed class EntityFrameworkBridgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ShopDb> ShopAsync(AroniaTestHost host)
    {
        var db = new ShopDb(new DbContextOptionsBuilder<ShopDb>().UseNpgsql(host.ConnectionString).UseAronia(host.Services).Options);
        var script = db.Database.GenerateCreateScript();
        // The app's migrations hold its own tables only: published documents map to no table.
        Assert.DoesNotContain("published", script, StringComparison.OrdinalIgnoreCase);
        await db.Database.ExecuteSqlRawAsync(script, Ct);
        return db;
    }

    private static readonly Guid Hello = SampleContent.Id("hello-world");
    private static readonly Guid Plans = SampleContent.Id("plans-guide");
    private static readonly Guid Older = SampleContent.Id("older");
    private static readonly Guid Kari = SampleContent.Id("kari");

    private static async Task SeedReviewsAsync(ShopDb db)
    {
        db.Reviews.AddRange(
            new Review { Article = Hello, Reviewer = Kari, Rating = 5 },
            new Review { Article = Plans, Rating = 4 },
            new Review { Article = Older, Rating = 5 },
            new Review { Article = Guid.NewGuid(), Rating = 5 }, // an entry that isn't published
            new Review { Article = Hello, Rating = 2 });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Rows_join_published_documents_and_filter_and_sort_on_their_fields_in_one_statement()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);
        await SeedReviewsAsync(db);

        var query =
            from r in db.Reviews
            where r.Rating >= 4
            join d in db.Published<Article>("main", "en") on r.Article equals d.Id
            where d.Field(a => a.PublishedOn) >= new DateOnly(2027, 1, 1)
            orderby d.Field(a => a.PublishedOn) descending
            select new { r.Rating, Heading = d.Field(a => a.Heading), On = d.Field(a => a.PublishedOn), Author = d.Field(a => a.Author), d.Locale };
        var sql = query.ToQueryString();
        Assert.Contains("-> 'fields' -> 'publishedOn', 'null'::jsonb)", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("#>", sql, StringComparison.Ordinal);

        var rows = await query.ToListAsync(Ct);
        Assert.Equal(["Hello world", "A guide to plans"], rows.Select(r => r.Heading));
        Assert.Equal([new DateOnly(2027, 3, 2), new DateOnly(2027, 2, 20)], rows.Select(r => r.On));
        Assert.All(rows, r => Assert.Equal(new Ref<Author>(Kari), r.Author));
        Assert.All(rows, r => Assert.Equal("en", r.Locale));

        // Equality on a text field compares JSON with JSON, as the Query API's where does.
        Assert.Equal(Plans, (await db.Published<Article>("main", "en").Where(d => d.Field(a => a.Heading) == "A guide to plans").SingleAsync(Ct)).Id.Id);
        // References on the app's rows filter as uuids.
        Assert.Single(await db.Reviews.Where(r => r.Reviewer == new Ref<Author>(Kari)).ToListAsync(Ct));
    }

    [Fact]
    public async Task Documents_materialize_as_the_model_types()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);

        var hello = new Ref<Article>(Hello);
        var article = (await db.Published<Article>("main", "en").SingleAsync(d => d.Id == hello, Ct)).Entry;
        Assert.Equal("Hello world", article.Heading);
        Assert.Equal(new DateOnly(2027, 3, 2), article.PublishedOn);
        Assert.Equal(Kari, article.Author!.Id);
        Assert.Equal(2, article.Sections.Count);

        // In a projection too (the document is read and materialized in memory).
        var projected = await db.Published<Article>("main", "en")
            .OrderBy(d => d.Field(a => a.PublishedOn))
            .Select(d => new { d.Id, d.Entry })
            .ToListAsync(Ct);
        Assert.Equal(["An older one", "A guide to plans", "Hello world"], projected.Select(p => p.Entry.Heading));

        // A shared type (authors have no site).
        var author = await db.Published<Author>("main", "en").SingleAsync(Ct);
        Assert.Equal("Kari Nordmann", author.Entry.Name);
        Assert.Null(author.SiteId);
    }

    [Fact]
    public async Task Reads_follow_the_fallback_chain_and_the_readers_visibility()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);

        // Nothing is published in nb: each article reads in en, the next locale of nb's chain.
        var nb = await db.Published<Article>("main", "nb").ToListAsync(Ct);
        Assert.Equal(3, nb.Count);
        Assert.All(nb, d => Assert.Equal("en", d.Locale));

        await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET visibility = 'signedIn' WHERE entry_id = '{Older}'");
        Assert.Equal(2, await db.Published<Article>("main", "en").CountAsync(Ct));
        Assert.Equal(3, await db.Published<Article>("main", "en", Reader.WithGroups([])).CountAsync(Ct));
        Assert.Equal(3, await db.Published<Article>("main", "en", Reader.Preview).CountAsync(Ct));

        Assert.Throws<ArgumentException>(() => db.Published<Article>("main", "de"));
        Assert.Throws<ArgumentException>(() => db.Published<Article>("elsewhere", "en"));
        await Assert.ThrowsAsync<NotSupportedException>(() => db.Published<Article>("main", "en").Select(d => d.Field(a => a.Tags)).ToListAsync(Ct));
    }

    [Fact]
    public async Task Filters_sorts_and_joins_use_the_read_models_indexes()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);
        await SeedReviewsAsync(db);
        // Enough documents for the planner to prefer an index over scanning the table (QueryApiTests seeds the same way).
        await Database.ExecuteAsync(host, """
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), 'article', 'main', 'active', now(), '{"kind":"system","id":"seed"}' FROM generate_series(1, 5000) RETURNING id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'main', id, 'en', 'article',
                   jsonb_build_object('fields', jsonb_build_object('heading', 'Seeded', 'publishedOn', '2026-' || lpad((1 + random() * 11)::int::text, 2, '0') || '-01')),
                   'seed', now() - random() * interval '300 days', 'seed'
            FROM e
            """);
        await Database.ExecuteAsync(host, "SELECT aronia.refresh_entry_find_keys(ARRAY(SELECT id FROM aronia.entries WHERE created_by ->> 'id' = 'seed'), '{}')");
        await Database.ExecuteAsync(host, "ANALYZE aronia.published_documents");
        await Database.ExecuteAsync(host, "ANALYZE shop.reviews");

        var sorted = await ExplainAsync(db, db.Published<Article>("main", "en")
            .Where(d => d.Field(a => a.PublishedOn) >= new DateOnly(2027, 2, 1))
            .OrderByDescending(d => d.Field(a => a.PublishedOn))
            .Take(20)
            .Select(d => new { d.Id, Heading = d.Field(a => a.Heading) }));
        Assert.Contains("aronia_f_article_publishedOn", sorted, StringComparison.Ordinal);

        var joined = await ExplainAsync(db,
            from r in db.Reviews
            join d in db.Published<Article>("main", "en") on r.Article equals d.Id
            select new { r.Rating, Heading = d.Field(a => a.Heading) });
        Assert.Contains("published_documents_key", joined, StringComparison.Ordinal);
    }

    private static async Task<string> ExplainAsync<T>(DbContext db, IQueryable<T> query)
    {
        await using var command = query.CreateDbCommand();
        command.CommandText = "EXPLAIN " + command.CommandText;
        await db.Database.OpenConnectionAsync(Ct);
        try
        {
            var lines = new List<string>();
            await using DbDataReader reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(0));
            }
            return string.Join("\n", lines);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
