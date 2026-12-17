using System.Data.Common;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.EntityFrameworkCore;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Query;
using Aronia.Testing;
using Aronia.TestStorage;
using Example.Model;
using Microsoft.EntityFrameworkCore;
using Model = Aronia.TestModel;

namespace Aronia.IntegrationTests.EntityFramework;

/// <summary>A context with no tables of its own, for reading published documents only.</summary>
public sealed class ReadOnlyDb(DbContextOptions<ReadOnlyDb> options) : DbContext(options);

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
    public EntityFrameworkBridgeTests() => Assert.SkipWhen(SqliteTestStorage.Selected, "The EF Core bridge reads Postgres (HostRuleTests.The_EF_Core_bridge_needs_Postgres).");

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

    private static readonly Guid Layering = SampleContent.Id("autumn-layering");
    private static readonly Guid Ridge = SampleContent.Id("ridge-run");
    private static readonly Guid Older = SampleContent.Id("older");
    private static readonly Guid Ingrid = SampleContent.Id("ingrid");

    private static async Task SeedReviewsAsync(ShopDb db)
    {
        db.Reviews.AddRange(
            new Review { Article = Layering, Reviewer = Ingrid, Rating = 5 },
            new Review { Article = Ridge, Rating = 4 },
            new Review { Article = Older, Rating = 5 },
            new Review { Article = Guid.NewGuid(), Rating = 5 }, // an entry that isn't published
            new Review { Article = Layering, Rating = 2 });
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
            join d in db.Published<Article>(MainSite.Definition, "en") on r.Article equals d.Id
            where d.Field(a => a.PublishedOn) >= new DateOnly(2027, 1, 1)
            orderby d.Field(a => a.PublishedOn) descending
            select new { r.Rating, Heading = d.Field(a => a.Heading), On = d.Field(a => a.PublishedOn), Author = d.Field(a => a.Author), d.Locale };
        var sql = query.ToQueryString();
        Assert.Contains("-> 'fields' -> 'publishedOn', 'null'::jsonb)", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("#>", sql, StringComparison.Ordinal);

        var rows = await query.ToListAsync(Ct);
        Assert.Equal(["Layering for autumn hikes", "A long day on the ridge"], rows.Select(r => r.Heading));
        Assert.Equal([new DateOnly(2027, 3, 2), new DateOnly(2027, 2, 20)], rows.Select(r => r.On));
        Assert.All(rows, r => Assert.Equal(new Ref<Author>(Ingrid), r.Author));
        Assert.All(rows, r => Assert.Equal("en", r.Locale));

        // Equality on a text field compares JSON with JSON, as the Query API's where does.
        Assert.Equal(Ridge, (await db.Published<Article>(MainSite.Definition, "en").Where(d => d.Field(a => a.Heading) == "A long day on the ridge").SingleAsync(Ct)).Id.Id);
        // References on the app's rows filter as uuids.
        Assert.Single(await db.Reviews.Where(r => r.Reviewer == new Ref<Author>(Ingrid)).ToListAsync(Ct));
    }

    [Fact]
    public async Task Documents_materialize_as_the_model_types()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);

        var layering = new Ref<Article>(Layering);
        var article = (await db.Published<Article>(MainSite.Definition, "en").SingleAsync(d => d.Id == layering, Ct)).Entry;
        Assert.Equal("Layering for autumn hikes", article.Heading);
        Assert.Equal(new DateOnly(2027, 3, 2), article.PublishedOn);
        Assert.Equal(Ingrid, article.Author!.Id);
        Assert.Equal(2, article.Sections.Count);

        // In a projection too (the document is read and materialized in memory).
        var projected = await db.Published<Article>(MainSite.Definition, "en")
            .OrderBy(d => d.Field(a => a.PublishedOn))
            .Select(d => new { d.Id, d.Entry })
            .ToListAsync(Ct);
        Assert.Equal(["Notes from the archive", "A long day on the ridge", "Layering for autumn hikes"], projected.Select(p => p.Entry.Heading));

        // A shared type (authors have no site).
        var author = await db.Published<Author>(MainSite.Definition, "en").SingleAsync(Ct);
        Assert.Equal("Ingrid Haugland", author.Entry.Name);
        Assert.Null(author.SiteId);
    }

    [Fact]
    public async Task Reads_follow_the_fallback_chain_and_the_readers_visibility()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);

        // Nothing is published in nb: each article reads in en, the next locale of nb's chain.
        var nb = await db.Published<Article>(MainSite.Definition, "nb").ToListAsync(Ct);
        Assert.Equal(3, nb.Count);
        Assert.All(nb, d => Assert.Equal("en", d.Locale));

        await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET visibility = 'signedIn' WHERE entry_id = '{Older}'");
        Assert.Equal(2, await db.Published<Article>(MainSite.Definition, "en").CountAsync(Ct));
        Assert.Equal(3, await db.Published<Article>(MainSite.Definition, "en", Reader.WithGroups([])).CountAsync(Ct));
        Assert.Equal(3, await db.Published<Article>(MainSite.Definition, "en", Reader.Preview).CountAsync(Ct));

        Assert.Throws<ArgumentException>(() => db.Published<Article>(MainSite.Definition, "de"));
        Assert.Throws<ArgumentException>(() => db.Published<Article>("elsewhere", "en"));
        // A site named by its definition must be one this host serves too; a runtime id reads the same as the definition.
        Assert.Throws<ArgumentException>(() => db.Published<Article>(Model.DocsSite.Definition, "en"));
        Assert.Equal(2, await db.Published<Article>("main", "en").CountAsync(Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => db.Published<Article>(MainSite.Definition, "en").Select(d => d.Field(a => a.Tags)).ToListAsync(Ct));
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

        var sorted = await ExplainAsync(db, db.Published<Article>(MainSite.Definition, "en")
            .Where(d => d.Field(a => a.PublishedOn) >= new DateOnly(2027, 2, 1))
            .OrderByDescending(d => d.Field(a => a.PublishedOn))
            .Take(20)
            .Select(d => new { d.Id, Heading = d.Field(a => a.Heading) }));
        Assert.Contains("aronia_f_article_publishedOn", sorted, StringComparison.Ordinal);

        var joined = await ExplainAsync(db,
            from r in db.Reviews
            join d in db.Published<Article>(MainSite.Definition, "en") on r.Article equals d.Id
            select new { r.Rating, Heading = d.Field(a => a.Heading) });
        Assert.Contains("published_documents_key", joined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Null_tests_on_optional_fields_see_stored_json_nulls()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);
        // Optional fields are stored as JSON null ("summary": null), which isn't SQL NULL; one document lacks the key
        // altogether, as one written by an older manifest would.
        Assert.Equal(1, await Database.ScalarAsync(host,
            $"SELECT count(*) FROM aronia.published_documents WHERE entry_id = '{Ridge}' AND doc -> 'fields' -> 'summary' = 'null'::jsonb"));
        await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET doc = doc #- '{{fields,summary}}' WHERE entry_id = '{Older}'");

        var articles = db.Published<Article>(MainSite.Definition, "en");
        Assert.Equal(Sorted(Older, Ridge), Sorted([.. await articles.Where(d => d.Field(a => a.Summary) == null).Select(d => d.Id).ToListAsync(Ct)]));
        Assert.Equal(Sorted(Layering), Sorted([.. await articles.Where(d => d.Field(a => a.Summary) != null).Select(d => d.Id).ToListAsync(Ct)]));
        Assert.Equal(Sorted(Older, Ridge), Sorted([.. await articles.Where(d => d.Field(a => a.Summary) != "Three layers for a mountain day.").Select(d => d.Id).ToListAsync(Ct)]));
        Assert.Equal(2, await articles.CountAsync(d => d.Field(a => a.Author) != null, Ct));
    }

    private static Guid[] Sorted(params Guid[] ids) => [.. ids.Order()];

    private static Guid[] Sorted(List<Ref<Article>> refs) => [.. refs.Select(r => r.Id).Order()];

    [Fact]
    public async Task Collections_and_joins_between_published_documents_translate()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);
        var articles = db.Published<Article>(MainSite.Definition, "en");

        var headings = new[] { "Layering for autumn hikes", "Notes from the archive" };
        Assert.Equal(2, await articles.CountAsync(d => headings.Contains(d.Field(a => a.Heading)), Ct));
        var ids = new[] { new Ref<Article>(Layering), new Ref<Article>(Ridge) };
        Assert.Equal(2, await articles.CountAsync(d => ids.Contains(d.Id), Ct));
        var authors = new[] { new Ref<Author>(Ingrid) };
        Assert.Equal(2, await articles.CountAsync(d => authors.Contains(d.Field(a => a.Author)!), Ct));
        // Lifting a field to nullable is the one conversion Field() takes.
        Assert.Equal(3, await articles.CountAsync(d => d.Field(a => (DateOnly?)a.PublishedOn) != null, Ct));

        var bylines = await (
            from a in db.Published<Article>(MainSite.Definition, "en")
            join au in db.Published<Author>(MainSite.Definition, "en") on a.Field(x => x.Author) equals au.Id
            orderby a.Field(x => x.PublishedOn)
            select new { Heading = a.Field(x => x.Heading), Name = au.Field(x => x.Name) }).ToListAsync(Ct);
        Assert.Equal(["A long day on the ridge", "Layering for autumn hikes"], bylines.Select(b => b.Heading));
        Assert.All(bylines, b => Assert.Equal("Ingrid Haugland", b.Name));
    }

    [Fact]
    public async Task Field_refuses_what_the_read_model_cant_answer()
    {
        await using var host = await SampleContent.StartAsync();
        await using var db = await ShopAsync(host);
        var articles = db.Published<Article>(MainSite.Definition, "en");

        // The stored value is JSON, not text: string functions would fail in Postgres (jsonb ~~ unknown).
        Assert.Throws<NotSupportedException>(() => articles.Where(d => d.Field(a => a.Heading).StartsWith("Layering")).ToQueryString());
        Assert.Throws<NotSupportedException>(() => articles.Where(d => d.Field(a => a.Heading).Contains("world")).ToQueryString());
        Assert.Throws<NotSupportedException>(() => articles.Where(d => EF.Functions.ILike(d.Field(a => a.Heading), "%world%")).ToQueryString());
        // The lambda reads a property as its own type: no cast to something else.
        Assert.Throws<NotSupportedException>(() => articles.Select(d => d.Field(a => (object?)a.Author)).ToQueryString());
        Assert.Throws<NotSupportedException>(() => articles.Select(d => d.Field(a => (object)a.PublishedOn)).ToQueryString());
        Assert.Throws<NotSupportedException>(() => articles.Select(d => d.Field(a => a.Hero)).ToQueryString());
    }

    [Fact]
    public async Task Documents_outlive_their_context()
    {
        await using var host = await SampleContent.StartAsync();
        PublishedDocument<Article> document;
        await using (var db = await ShopAsync(host))
        {
            var layering = new Ref<Article>(Layering);
            document = await db.Published<Article>(MainSite.Definition, "en").SingleAsync(d => d.Id == layering, Ct);
        }
        Assert.Equal("Layering for autumn hikes", document.Entry.Heading);
    }

    private static ReadOnlyDb TestModelDb(AroniaTestHost host) =>
        new(new DbContextOptionsBuilder<ReadOnlyDb>().UseNpgsql(host.ConnectionString).UseAronia(host.Services).Options);

    private static JsonObject LandingPage(string slug, string heading, string price) => new()
    {
        ["type"] = "landingPage", ["site"] = "main",
        ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = heading, ["publishedOn"] = "2027-03-01", ["price"] = price },
    };

    [Fact]
    public async Task Decimals_compare_for_equality_only_and_types_stay_in_their_sites()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, LandingPage("home", "Home", "19.900"));
        await using var db = TestModelDb(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");

        // Decimals are stored as JSON strings ("19.9"): equality holds, order doesn't (as in the Query API).
        Assert.Equal(1, await pages.CountAsync(d => d.Field(p => p.Price) == 19.9m, Ct));
        Assert.Equal(0, await pages.CountAsync(d => d.Field(p => p.Price) != 19.9m, Ct));
        Assert.Throws<NotSupportedException>(() => pages.Where(d => d.Field(p => p.Price) >= 10m).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.Where(d => 10m < d.Field(p => p.Price)).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.OrderBy(d => d.Field(p => p.Price)).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.OrderBy(d => d.Id).ThenByDescending(d => d.Field(p => p.Price)).ToQueryString());
        // The check is on the translated SQL, so every LINQ shape that reaches a comparison, a sort or MIN/MAX is refused.
        Assert.Throws<NotSupportedException>(() => pages.Select(d => d.Field(p => p.Price)).Order().ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.Select(d => d.Field(p => p.Price)).OrderDescending().ToQueryString());
        await Assert.ThrowsAsync<NotSupportedException>(() => pages.Select(d => d.Field(p => p.Price)).MaxAsync(Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => pages.MinAsync(d => d.Field(p => p.Price), Ct));
        Assert.Throws<NotSupportedException>(() => (from d in pages let price = d.Field(p => p.Price) where price >= 10m select d).ToQueryString());
        Assert.Throws<NotSupportedException>(() => (from d in pages let price = d.Field(p => p.Price) orderby price select d).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.Where(d => d.Field(p => p.Price).CompareTo(10m) >= 0).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.Where(d => (d.Field(p => (decimal?)p.Price) ?? 0m) >= 10m).ToQueryString());
        // Equality through the same shapes still holds.
        Assert.Equal(1, await (from d in pages let price = d.Field(p => p.Price) where price == 19.9m select d).CountAsync(Ct));
        Assert.Equal(1, await pages.CountAsync(d => (d.Field(p => (decimal?)p.Price) ?? 0m) == 19.9m, Ct));
        Assert.Equal(19.9m, await pages.Select(d => d.Field(p => p.Price)).SingleAsync(Ct));
        // Other scalars still sort.
        Assert.Single(await pages.OrderBy(d => d.Field(p => p.ReadingMinutes)).ToListAsync(Ct));

        // Legal pages are allowed in the main site only, as the Query API's types are.
        Assert.Equal(0, await db.Published<Model.LegalPage>(Model.MainSite.Definition, "en").CountAsync(Ct));
        Assert.Throws<ArgumentException>(() => db.Published<Model.LegalPage>(Model.DocsSite.Definition, "en"));
    }

    [Fact]
    public async Task Documents_materialize_in_the_codes_shape_while_a_plan_is_pending()
    {
        var host = await Hosts.StartAsync();
        try
        {
            var page = await Entries.CreateAndPublishAsync(host, LandingPage("home", "Welcome", "1"));
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
            // The database applied a manifest where the heading was stored as "title" (the code reads it through
            // [RenamedFrom]) and authors had a field (with a stored value) the code prunes, so the restarted host waits with the plan pending.
            var manifest = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            var landing = (JsonObject)types.Single(t => (string?)t!["key"] == "landingPage")!;
            var heading = (JsonObject)landing["fields"]!.AsArray().Single(f => (string?)f!["key"] == "heading")!;
            heading["key"] = "title";
            heading.Remove("renamedFrom");
            landing["titleField"] = "title";
            ((JsonObject)types.Single(t => (string?)t!["key"] == "author")!)["fields"]!.AsArray().Add(JsonNode.Parse(
                """{ "key": "nickname2", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));
            manifest["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"nickname2\": \"KK\"}'::jsonb WHERE entry_id = $1::uuid", author);
            await Database.ExecuteAsync(host,
                "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields}', ((doc -> 'fields') - 'heading') || jsonb_build_object('title', doc -> 'fields' -> 'heading')) WHERE entry_id = $1::uuid",
                page);
            host = await host.RestartAsync();
            Assert.True((bool)(await host.Authoring.GetJson("meta")).Expect(HttpStatusCode.OK).Json["schemaPending"]!);

            await using var db = TestModelDb(host);
            var document = await db.Published<Model.LandingPage>(Model.MainSite.Definition, "en").SingleAsync(Ct);
            Assert.Equal("Welcome", document.Entry.Heading);
        }
        finally
        {
            await host.DisposeAsync();
        }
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
