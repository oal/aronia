using System.Data.Common;
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.EntityFrameworkCore;
using Aronia.IntegrationTests.GraphQL;
using Aronia.IntegrationTests.Reading;
using Aronia.Json;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestStorage;
using Example.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Model = Aronia.TestModel;

namespace Aronia.IntegrationTests.EntityFramework;

/// <summary>A context with no tables of its own, for reading published documents only.</summary>
public sealed class ReadOnlyDb(DbContextOptions<ReadOnlyDb> options) : DbContext(options);

/// <summary>A context over the reading model's published documents only.</summary>
public sealed class SortingDb(DbContextOptions<SortingDb> options) : DbContext(options);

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
        // SQLite has no schemas.
        if (Database.IsNpgsql())
        {
            modelBuilder.HasDefaultSchema("shop");
        }
        modelBuilder.Entity<Review>().ToTable("reviews");
    }
}

public sealed partial class EntityFrameworkBridgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string SqliteIndexes = "Postgres' EXPLAIN and indexes; SQLite's counterpart is Aronia.Sqlite.Tests' EntityFrameworkTests (EXPLAIN QUERY PLAN).";

    /// <summary>How a field is read in SQL: the expression the storage's value indexes have.</summary>
    private static string FieldSql(string key) => SqliteTestStorage.Selected ? $"-> 'fields' ->> '{key}'" : $"-> 'fields' -> '{key}'";

    // EF Core's SQLite provider quotes every column, Npgsql's none of these.
    private static string SortKeySql(string key) => SqliteTestStorage.Selected ? $"sort_keys\" ->> '$.\"{key}\"'" : $"sort_keys ->> '{key}'";

    private static string AnySortKeySql => SqliteTestStorage.Selected ? "sort_keys\" ->>" : "sort_keys ->>";

    private static string SortCollation => SqliteTestStorage.Selected ? "COLLATE BINARY" : "COLLATE \"C\"";

    private static string FallbackSql => SqliteTestStorage.Selected ? "NOT EXISTS" : "DISTINCT ON";

    private static async Task<ShopDb> ShopAsync(AroniaTestHost host)
    {
        var db = new ShopDb(EntityFrameworkTestOptions.For<ShopDb>(host));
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
        Assert.Contains(SqliteTestStorage.Selected ? FieldSql("publishedOn") : "-> 'fields' -> 'publishedOn', 'null'::jsonb)", sql, StringComparison.Ordinal);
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
    public async Task A_component_raw_json_field_deeper_than_the_default_reader_is_stored_and_materialized()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("raw-component", "Raw component", author, parent: root,
            extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["key"] = "a", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Deep" } }) }));
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["sections[k:a].raw"] = DeepJson(62) },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);

        await using var db = TestModelDb(host);
        var document = await db.Published<Model.Article>(Model.DocsSite.Definition, "en")
            .SingleAsync(d => d.Id == new Ref<Model.Article>(Guid.Parse(article)), Ct);
        var hero = Assert.IsType<Model.Hero>(document.Entry.Sections.Single().Value);
        Assert.NotNull(hero.Raw);
        Assert.Equal(62, JsonDepth(StoredJson.Parse(hero.Raw.Value.GetRawText())));
    }

    private static JsonObject DeepJson(int depth)
    {
        JsonNode node = JsonValue.Create("leaf");
        for (var i = 0; i < depth; i++)
        {
            node = new JsonObject { ["a"] = node };
        }
        return (JsonObject)node;
    }

    private static int JsonDepth(JsonNode? root)
    {
        var deepest = 0;
        var stack = new Stack<(JsonNode? Node, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            switch (node)
            {
                case JsonObject obj:
                    depth++;
                    foreach (var (_, child) in obj)
                    {
                        stack.Push((child, depth));
                    }
                    break;
                case JsonArray array:
                    depth++;
                    foreach (var child in array)
                    {
                        stack.Push((child, depth));
                    }
                    break;
            }
            deepest = Math.Max(deepest, depth);
        }
        return deepest;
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
        Assert.SkipWhen(SqliteTestStorage.Selected, SqliteIndexes);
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

    [Fact]
    public async Task Boolean_fields_as_conditions_read_true_false_null_and_missing_in_every_form()
    {
        await using var host = await Hosts.StartAsync();
        var names = new Dictionary<Guid, string>();
        var rows = new (string Name, bool? Value, bool Missing)[]
        {
            ("true", true, false), ("false", false, false), ("null", null, false), ("missing", null, true),
        };
        var pageIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var articleIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var landingSchema = ContentSchema.From(Model.TestModel.Model).FindType("landingPage")!;
        var articleSchema = ContentSchema.From(Model.TestModel.Model).FindType("article")!;
        await using (var db = await TestDb.OpenAsync(host))
        {
            await using var transaction = await db.BeginAsync();
            for (var i = 0; i < rows.Length; i++)
            {
                var (name, value, missing) = rows[i];
                var pageId = Guid.NewGuid();
                pageIds[name] = pageId;
                names[pageId] = name;
                var pageFields = new JsonObject
                {
                    ["slug"] = name, ["heading"] = name, ["publishedOn"] = "2027-03-01", ["readingMinutes"] = i + 1,
                };
                if (!missing)
                {
                    pageFields["featured"] = value is null ? null : JsonValue.Create(value.Value);
                }
                await InsertPublishedAsync(db, pageId, "landingPage", "main", "en", pageFields, name, landingSchema);

                var articleId = Guid.NewGuid();
                articleIds[name] = articleId;
                names[articleId] = "a-" + name;
                var articleFields = new JsonObject
                {
                    ["slug"] = "a-" + name, ["heading"] = "a-" + name, ["publishedOn"] = "2027-03-01",
                    ["author"] = "00000000-0000-0000-0000-000000000001", ["readingMinutes"] = i + 1,
                };
                if (!missing)
                {
                    articleFields["memberPick"] = value is null ? null : JsonValue.Create(value.Value);
                }
                await InsertPublishedAsync(db, articleId, "article", "main", "en", articleFields, "a-" + name, articleSchema);
            }
            await transaction.CommitAsync(Ct);
        }

        await using var context = new ReadOnlyDb(EntityFrameworkTestOptions.For<ReadOnlyDb>(host));
        var pageRefs = pageIds.Values.Select(id => new Ref<Model.LandingPage>(id)).ToArray();
        var articleRefs = articleIds.Values.Select(id => new Ref<Model.Article>(id)).ToArray();
        var pages = context.Published<Model.LandingPage>(Model.MainSite.Definition, "en").Where(d => pageRefs.Contains(d.Id));
        var articles = context.Published<Model.Article>(Model.MainSite.Definition, "en").Where(d => articleRefs.Contains(d.Id));

        static string[] SortedNames(params string[] values) => [.. values.Order(StringComparer.Ordinal)];

        async Task AssertPages(IQueryable<PublishedDocument<Model.LandingPage>> query, params string[] expected) =>
            Assert.Equal(SortedNames(expected), SortedNames([.. (await query.ToListAsync(Ct)).Select(d => names[d.Id.Id])]));

        async Task AssertArticles(IQueryable<PublishedDocument<Model.Article>> query, params string[] expected) =>
            Assert.Equal(SortedNames([.. expected.Select(n => "a-" + n)]), SortedNames([.. (await query.ToListAsync(Ct)).Select(d => names[d.Id.Id])]));

        // bool: every form of the issue's table, over true, false, JSON null and a missing key.
        await AssertPages(pages.Where(d => d.Field(p => p.Featured)), "true");
        await AssertPages(pages.Where(d => !d.Field(p => p.Featured)), "false");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) == true), "true");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) == false), "false");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) != true), "false", "null", "missing");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) != false), "true", "null", "missing");
        var flag = false;
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) == flag), "false");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) != flag), "true", "null", "missing");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured).Equals(flag)), "false");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) && true), "true");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) || false), "true");
        var yes = true;
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) & yes), "true");
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) ? true : false), "true");
        await AssertPages(pages.Where(d => d.Field(p => p.ReadingMinutes) > 0 ? d.Field(p => p.Featured) : false), "true");
        Assert.Equal(1, await pages.CountAsync(d => d.Field(p => p.Featured), Ct));
        Assert.True(await pages.AnyAsync(d => d.Field(p => p.Featured), Ct));
        Assert.False(await pages.AllAsync(d => d.Field(p => p.Featured), Ct));
        await AssertPages(pages.Where(d => pages.Count(x => x.Id == d.Id && x.Field(p => p.Featured)) > 0), "true");
        await AssertPages(pages.Where(d => pages.Any(x => x.Id == d.Id && x.Field(p => p.Featured))), "true");
        await AssertPages(pages.Where(d => !pages.Any(x => x.Id == d.Id && x.Field(p => p.Featured))), "false", "null", "missing");
        var groups = await pages.GroupBy(d => d.Locale).Select(g => new
        {
            True = g.Count(d => d.Field(p => p.Featured)),
            False = g.Count(d => !d.Field(p => p.Featured)),
        }).SingleAsync(Ct);
        Assert.Equal((1, 1), (groups.True, groups.False));

        // The SQL of the plain and the negated condition, and the value of a projection.
        var plainSql = pages.Where(d => d.Field(p => p.Featured)).ToQueryString();
        var negatedSql = pages.Where(d => !d.Field(p => p.Featured)).ToQueryString();
        Assert.Contains(FieldSql("featured"), plainSql, StringComparison.Ordinal);
        Assert.Contains(FieldSql("featured"), negatedSql, StringComparison.Ordinal);
        Assert.DoesNotContain("::boolean", plainSql, StringComparison.Ordinal);
        Assert.DoesNotContain("::boolean", negatedSql, StringComparison.Ordinal);
        Assert.NotEqual(plainSql, negatedSql);
        var valued = pages.Where(d => d.Id == pageRefs[0] || d.Id == pageRefs[1]);
        var projected = await valued.Select(d => new { d.Id, Bare = d.Field(p => p.Featured), Negated = !d.Field(p => p.Featured) }).ToListAsync(Ct);
        Assert.Equal((true, false), (projected.Single(x => x.Id.Id == pageRefs[0].Id).Bare, projected.Single(x => x.Id.Id == pageRefs[0].Id).Negated));
        Assert.Equal((false, true), (projected.Single(x => x.Id.Id == pageRefs[1].Id).Bare, projected.Single(x => x.Id.Id == pageRefs[1].Id).Negated));
        // The stored null/missing throws when materialized as a non-nullable bool, as any scalar does.
        await Assert.ThrowsAsync<InvalidOperationException>(() => pages.Select(d => d.Field(p => p.Featured)).ToListAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pages.Select(d => !d.Field(p => p.Featured)).ToListAsync(Ct));
        var ones = await pages.Select(d => new { d.Id, Value = d.Field(p => p.Featured) ? 1 : 0 }).ToListAsync(Ct);
        Assert.Equal(1, ones.Single(x => x.Id.Id == pageRefs[0].Id).Value);
        Assert.Equal(0, ones.Single(x => x.Id.Id == pageRefs[1].Id).Value);
        var ordered = (await pages.OrderBy(d => !d.Field(p => p.Featured)).Select(d => d.Id).ToListAsync(Ct)).Select(r => names[r.Id]).ToList();
        Assert.Equal(["true", "false"], ordered.Take(2));
        Assert.Equal(SortedNames("null", "missing"), SortedNames([.. ordered.Skip(2)]));

        // bool?: the nullable forms, including ?? and projections of a missing value.
        await AssertArticles(articles.Where(d => d.Field(p => p.MemberPick)!.Value), "true");
        await AssertArticles(articles.Where(d => d.Field(p => p.MemberPick) == true), "true");
        await AssertArticles(articles.Where(d => d.Field(p => p.MemberPick) == false), "false");
        await AssertArticles(articles.Where(d => !d.Field(p => p.MemberPick) == true), "false");
        await AssertArticles(articles.Where(d => d.Field(p => p.MemberPick) ?? false), "true");
        await AssertArticles(articles.Where(d => d.Field(p => p.MemberPick) ?? true), "true", "null", "missing");
        await AssertArticles(articles.Where(d => d.Field(p => p.MemberPick) == null), "null", "missing");
        await AssertArticles(articles.Where(d => d.Field(p => p.MemberPick) != null), "true", "false");
        await AssertArticles(articles.Where(d => d.Field(p => p.MemberPick).HasValue), "true", "false");
        await AssertArticles(articles.Where(d => (d.Field(p => p.MemberPick) ?? false) && true), "true");
        await AssertArticles(articles.Where(d => (d.Field(p => p.MemberPick) ?? false) || false), "true");
        Assert.Throws<InvalidOperationException>(() => articles.Where(d => d.Field(p => p.MemberPick).GetValueOrDefault()).ToQueryString());
        var picked = (await articles.Select(d => new
        {
            d.Id,
            Negated = !d.Field(p => p.MemberPick),
            And = (d.Field(p => p.MemberPick) ?? false) && true,
            Or = (d.Field(p => p.MemberPick) ?? false) || false,
            Pick = d.Field(p => p.MemberPick),
        }).ToListAsync(Ct)).ToDictionary(x => names[x.Id.Id]);
        Assert.Equal((true, false, true, true), (picked["a-true"].Pick!.Value, picked["a-true"].Negated, picked["a-true"].And, picked["a-true"].Or));
        Assert.Equal((false, true, false, false), (picked["a-false"].Pick!.Value, picked["a-false"].Negated, picked["a-false"].And, picked["a-false"].Or));
        Assert.Equal((null, null, false, false), (picked["a-null"].Pick, picked["a-null"].Negated, picked["a-null"].And, picked["a-null"].Or));
        Assert.Equal((null, null, false, false), (picked["a-missing"].Pick, picked["a-missing"].Negated, picked["a-missing"].And, picked["a-missing"].Or));
        // A ternary whose branches mix a stored boolean and a computed one.
        var chosen = await pages.Select(d => new
        {
            d.Id,
            Mixed = d.Field(p => p.Featured) == false ? d.Field(p => p.ReadingMinutes) == 1 : (bool?)d.Field(p => p.Featured),
            Computed = d.Field(p => p.ReadingMinutes) > 0 ? (bool?)d.Field(p => p.Featured) : d.Field(p => p.ReadingMinutes) == 1,
        }).ToListAsync(Ct);
        var chosenByName = chosen.ToDictionary(x => names[x.Id.Id]);
        Assert.Equal((true, true), (chosenByName["true"].Mixed, chosenByName["true"].Computed));
        Assert.Equal((false, false), (chosenByName["false"].Mixed, chosenByName["false"].Computed));
        Assert.Equal((null, null), (chosenByName["null"].Mixed, chosenByName["null"].Computed));
        Assert.Equal((null, null), (chosenByName["missing"].Mixed, chosenByName["missing"].Computed));
        // A stored boolean compared with a computed boolean.
        await AssertPages(pages.Where(d => d.Field(p => p.Featured) == (d.Field(p => p.ReadingMinutes) == 1)), "true", "false");
        var order = (await articles.OrderBy(d => !d.Field(p => p.MemberPick)).Select(d => d.Id).ToListAsync(Ct)).Select(r => names[r.Id]).ToList();
        Assert.Equal(["a-true", "a-false"], order.Take(2));
        Assert.Equal(SortedNames("a-null", "a-missing"), SortedNames([.. order.Skip(2)]));
        var nullableGroups = await articles.GroupBy(d => d.Field(p => p.MemberPick)).Select(g => g.Key).ToListAsync(Ct);
        Assert.Equal(new bool?[] { null, false, true }, nullableGroups.Order());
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
        new(EntityFrameworkTestOptions.For<ReadOnlyDb>(host));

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
        // No arithmetic or function on them either: SQLite would compute with floats, and Postgres fails in the database.
        Assert.Throws<NotSupportedException>(() => pages.Select(d => d.Field(p => p.Price) * 3).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.Where(d => d.Field(p => p.Price) + 1m == 20.9m).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.Where(d => -d.Field(p => p.Price) == -19.9m).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.Where(d => d.Field(p => p.Price) % 2 == 1.9m).ToQueryString());
        Assert.Throws<NotSupportedException>(() => pages.Where(d => (double)d.Field(p => p.Price) == 19.9).ToQueryString());
        Assert.Equal(1, await pages.CountAsync(d => d.Field(p => (decimal?)p.Price) != null, Ct));
        Assert.Single(await pages.Select(d => d.Field(p => p.Price)).Distinct().ToListAsync(Ct));
        Assert.Equal(1, await pages.GroupBy(d => d.Field(p => p.Price)).Select(g => g.Count()).SingleAsync(Ct));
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

    private static async Task<AroniaTestHost> OlderHostAsync() =>
        await AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms => cms.AddSite<Model.MainSite>().AddSite<Model.DocsSite>());

    private static void Remove(JsonObject manifest, string type, string key) =>
        SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().Remove(RunningHostTests.Field(manifest, type, key));

    [Fact]
    public async Task An_older_host_reads_a_renamed_field_by_its_applied_key_and_uses_its_applied_sort_rule()
    {
        await using var host = await OlderHostAsync();
        var root = await Entries.CreateAndPublishAsync(host,
            Entries.LandingPage("home", "Home", "main", extra: new JsonObject { ["summary"] = "Short", ["tagline"] = "Ålesund" }));
        var first = Guid.Parse(root);
        var second = Guid.Parse(await Entries.CreateAndPublishAsync(host,
            Entries.LandingPage("two", "Two", "main", parent: root, extra: new JsonObject { ["summary"] = "Long", ["tagline"] = "Alta" })));
        var beforeSql = TestModelDb(host).Published<Model.LandingPage>(Model.MainSite.Definition, "en")
            .Where(d => d.Field(p => p.Summary) == "Short").ToQueryString();

        await using var newer = await RunningHostTests.Versioned.StartAsync(host, "sha256:newer", m =>
        {
            RunningHostTests.Rename(m, "landingPage", "summary", "lead");
            RunningHostTests.Field(m, "landingPage", "tagline")["sortable"] = true;
        });
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);

        await using var db = TestModelDb(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        var query = pages.Where(d => d.Field(p => p.Summary) == "Short").Select(d => new { d.Id, Summary = d.Field(p => p.Summary), d.Entry });
        var afterSql = query.ToQueryString();
        Assert.Contains(FieldSql("lead"), afterSql, StringComparison.Ordinal);
        Assert.DoesNotContain(FieldSql("summary"), afterSql, StringComparison.Ordinal);
        Assert.NotEqual(beforeSql, afterSql);
        var found = await query.SingleAsync(Ct);
        Assert.Equal((first, "Short", "Short"), (found.Id.Id, found.Summary, found.Entry.Summary));
        Assert.Equal(1, await pages.CountAsync(d => d.Field(p => p.Summary) == "Long", Ct));

        // The applied model made tagline sortable, and its plan filled the stored sort keys: order by them.
        var sorted = pages.OrderBy(d => d.Field(p => p.Tagline)).Select(d => d.Id);
        Assert.Contains(SortKeySql("tagline"), sorted.ToQueryString(), StringComparison.Ordinal);
        var expected = (await newer.Query.GetJson("entries?site=main&type=landingPage&locale=en&sort=tagline")).Expect(HttpStatusCode.OK).Json["items"]!
            .AsArray().Select(i => Guid.Parse((string)i!["id"]!)).ToList();
        Assert.Equal(expected, (await sorted.ToListAsync(Ct)).Select(r => r.Id).ToList());
        Assert.Contains(second, expected);
    }

    [Fact]
    public async Task An_older_host_refuses_a_field_the_applied_model_removed()
    {
        await using var host = await OlderHostAsync();
        var page = await Entries.CreateAndPublishAsync(host,
            Entries.LandingPage("one", "One", "main", extra: new JsonObject { ["tagline"] = "Tag" }));
        await using (var newer = await RunningHostTests.Versioned.StartAsync(host, "sha256:newer", m => Remove(m, "landingPage", "tagline")))
        {
            (await newer.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        }
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);

        await using var db = TestModelDb(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        // Other fields still read, by the newer model.
        Assert.Equal(Guid.Parse(page), (await pages.Select(d => d.Id).SingleAsync(Ct)).Id);
        var refused = Assert.Throws<InvalidOperationException>(() => pages.Where(d => d.Field(p => p.Tagline) == "Tag").ToQueryString());
        Assert.Contains("Tagline", refused.Message, StringComparison.Ordinal);
        Assert.Contains("older model", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_older_host_reads_a_field_removed_and_added_back()
    {
        await using var host = await OlderHostAsync();
        var page = Guid.Parse(await Entries.CreateAndPublishAsync(host,
            Entries.LandingPage("one", "One", "main", extra: new JsonObject { ["tagline"] = "Tag" })));
        await using (var removed = await RunningHostTests.Versioned.StartAsync(host, "sha256:removed", m => Remove(m, "landingPage", "tagline")))
        {
            (await removed.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        }
        await using (var back = await RunningHostTests.Versioned.StartAsync(host, "sha256:back", _ => { }))
        {
        }
        await RunningHostTests.FollowAsync(host);
        var registry = host.Services.GetRequiredService<SchemaRegistry>();
        Assert.True(registry.IsOlder);
        Assert.False(registry.IsOutdated);

        await using var db = TestModelDb(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        var query = pages.Select(d => new { d.Id, Tagline = d.Field(p => p.Tagline) });
        Assert.Contains(FieldSql("tagline"), query.ToQueryString(), StringComparison.Ordinal);
        var found = await query.SingleAsync(Ct);
        Assert.Equal(page, found.Id.Id);
    }

    [Fact]
    public async Task An_older_host_reads_a_fields_own_key_when_an_earlier_key_is_a_new_field()
    {
        await using var host = await OlderHostAsync();
        var page = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.LandingPage("one", "Home", "main")));
        await using var newer = await RunningHostTests.Versioned.StartAsync(host, "sha256:newer", m =>
        {
            var title = (JsonObject)RunningHostTests.Field(m, "landingPage", "tagline").DeepClone();
            title["key"] = "title";
            title.Remove("renamedFrom");
            RunningHostTests.Fields(m, "landingPage").Add(title);
        });
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);

        await using var db = TestModelDb(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        var query = pages.Where(d => d.Field(p => p.Heading) == "Home").Select(d => new { d.Id, Heading = d.Field(p => p.Heading) });
        var sql = query.ToQueryString();
        Assert.Contains(FieldSql("heading"), sql, StringComparison.Ordinal);
        var found = await query.SingleAsync(Ct);
        Assert.Equal((page, "Home"), (found.Id.Id, found.Heading));
    }

    [Fact]
    public async Task An_older_host_refuses_a_field_key_another_field_was_renamed_into()
    {
        await using var host = await OlderHostAsync();
        await Entries.CreateAndPublishAsync(host,
            Entries.LandingPage("one", "One", "main", extra: new JsonObject { ["summary"] = "Short", ["tagline"] = "Tag" }));
        var removed = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        Remove(removed, "landingPage", "tagline");
        await using (var newer = await RunningHostTests.Versioned.StartManifestAsync(host, "sha256:removed", removed))
        {
            (await newer.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        }
        var renamed = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        Remove(renamed, "landingPage", "tagline");
        RunningHostTests.Rename(renamed, "landingPage", "summary", "tagline");
        await using (var newer = await RunningHostTests.Versioned.StartManifestAsync(host, "sha256:renamed", renamed))
        {
            Assert.True(newer.Services.GetRequiredService<SchemaRegistry>().IsApplied);
        }
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);

        await using var db = TestModelDb(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        var refused = Assert.Throws<InvalidOperationException>(() => pages.Where(d => d.Field(p => p.Tagline) == "Short").ToQueryString());
        Assert.Contains("Tagline", refused.Message, StringComparison.Ordinal);
        Assert.Contains("older model", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_older_host_refuses_a_field_key_another_field_was_renamed_into_through_a_chain()
    {
        await using var host = await OlderHostAsync();
        await Entries.CreateAndPublishAsync(host,
            Entries.LandingPage("one", "One", "main", extra: new JsonObject { ["summary"] = "Short", ["tagline"] = "Tag" }));
        var removed = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        Remove(removed, "landingPage", "tagline");
        await using (var newer = await RunningHostTests.Versioned.StartManifestAsync(host, "sha256:removed", removed))
        {
            (await newer.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        }
        var first = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        Remove(first, "landingPage", "tagline");
        RunningHostTests.Rename(first, "landingPage", "summary", "intro");
        await using (var newer = await RunningHostTests.Versioned.StartManifestAsync(host, "sha256:renamed-intro", first))
        {
            Assert.True(newer.Services.GetRequiredService<SchemaRegistry>().IsApplied);
        }
        var second = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        Remove(second, "landingPage", "tagline");
        RunningHostTests.Rename(second, "landingPage", "summary", "intro");
        RunningHostTests.Rename(second, "landingPage", "intro", "tagline");
        await using (var newer = await RunningHostTests.Versioned.StartManifestAsync(host, "sha256:renamed-tagline", second))
        {
            Assert.True(newer.Services.GetRequiredService<SchemaRegistry>().IsApplied);
        }
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);

        await using var db = TestModelDb(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        var refused = Assert.Throws<InvalidOperationException>(() => pages.Where(d => d.Field(p => p.Tagline) == "Short").ToQueryString());
        Assert.Contains("Tagline", refused.Message, StringComparison.Ordinal);
        Assert.Contains("older model", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_older_host_refuses_its_type_key_when_another_type_was_renamed_into_it(bool chain)
    {
        await using var host = await OlderHostAsync();
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var removed = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        RemoveType(removed, "tag");
        await using (var newer = await RunningHostTests.Versioned.StartManifestAsync(host, "sha256:tag-removed", removed))
        {
            (await newer.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        }
        if (chain)
        {
            var renamedTwice = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
            RemoveType(renamedTwice, "tag");
            EditedModel.RenameType(renamedTwice, "author", "writer");
            await using (var newer = await RunningHostTests.Versioned.StartManifestAsync(host, "sha256:author-writer", renamedTwice))
            {
                Assert.True(newer.Services.GetRequiredService<SchemaRegistry>().IsApplied);
            }
        }
        var renamed = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        RemoveType(renamed, "tag");
        if (chain)
        {
            EditedModel.RenameType(renamed, "author", "writer");
            EditedModel.RenameType(renamed, "writer", "tag");
        }
        else
        {
            EditedModel.RenameType(renamed, "author", "tag");
        }
        await using (var newer = await RunningHostTests.Versioned.StartManifestAsync(host, "sha256:author-tag", renamed))
        {
            Assert.True(newer.Services.GetRequiredService<SchemaRegistry>().IsApplied);
        }
        await RunningHostTests.FollowAsync(host);
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);

        await using var db = TestModelDb(host);
        var refused = Assert.Throws<InvalidOperationException>(() => db.Published<Model.Tag>(Model.MainSite.Definition, "en").ToQueryString());
        Assert.Contains("tag", refused.Message, StringComparison.Ordinal);
        Assert.Contains("older model", refused.Message, StringComparison.Ordinal);
        var authors = db.Published<Model.Author>(Model.MainSite.Definition, "en");
        var found = await authors.SingleAsync(Ct);
        Assert.Equal(author, found.Id.Id);
        Assert.Equal("Kari", found.Entry.Name);
    }

    private static void RemoveType(JsonObject manifest, string key)
    {
        var types = manifest["types"]!.AsArray();
        foreach (var type in types.OfType<JsonObject>())
        {
            if (type["fields"] is JsonArray fields)
            {
                foreach (var field in fields.OfType<JsonObject>()
                    .Where(f => f["targets"] is JsonArray targets && targets.Any(t => (string?)t == key)).ToList())
                {
                    fields.Remove(field);
                }
            }
        }
        types.Remove(types.OfType<JsonObject>().Single(t => (string?)t["key"] == key));
    }

    [Fact]
    public void A_type_key_given_to_a_new_type_is_refused()
    {
        var oldJson = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        oldJson["hash"] = "sha256:old";
        var old = ContentSchema.Parse(oldJson.ToJsonString());
        var writerJson = (JsonObject)oldJson.DeepClone();
        writerJson["hash"] = "sha256:writer";
        EditedModel.RenameType(writerJson, "author", "writer");
        var writer = ContentSchema.Parse(writerJson.ToJsonString());
        var reusedJson = (JsonObject)writerJson.DeepClone();
        reusedJson["hash"] = "sha256:new-author";
        var added = (JsonObject)SchemaPlanTests.Type(reusedJson, "writer").DeepClone();
        added["key"] = "author";
        added.Remove("renamedFrom");
        reusedJson["types"]!.AsArray().Add(added);
        var reused = ContentSchema.Parse(reusedJson.ToJsonString());
        var data = SchemaHistory.Fold(new SchemaHistoryData(), null, old, 1);
        data = SchemaHistory.Fold(data, old, writer, 2);
        data = SchemaHistory.Fold(data, writer, reused, 3);
        var history = new SchemaHistory(data, new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [old.Hash] = 1, [writer.Hash] = 2, [reused.Hash] = 3,
        });
        reused.AttachHistory(history);
        var view = new SchemaView(old) { Stored = reused, IsApplied = true, AppliedHash = reused.Hash };
        var types = new ContentTypes(new SchemaRegistry(Model.TestModel.Model, Model.TestModel.Model.Sites));

        var refused = Assert.Throws<InvalidOperationException>(() => types.Stored(old.FindType("author")!, view));
        Assert.Contains("author", refused.Message, StringComparison.Ordinal);
        Assert.Contains("older model", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_type_renamed_long_ago_is_still_read_by_an_older_host()
    {
        // The code dropped the attribute of an old rename, whose pair the history keeps for good.
        var currentJson = JsonNode.Parse(Model.TestModel.ManifestJson)!.AsObject();
        currentJson["hash"] = "sha256:current";
        var current = ContentSchema.Parse(currentJson.ToJsonString());
        var newerJson = (JsonObject)currentJson.DeepClone();
        newerJson["hash"] = "sha256:newer";
        var newer = ContentSchema.Parse(newerJson.ToJsonString());
        var data = SchemaHistory.Fold(new SchemaHistoryData { Types = new() { ["person"] = "author" } }, null, current, 2);
        data = SchemaHistory.Fold(data, current, newer, 3);
        Assert.Equal("author", data.Types?["person"]);
        newer.AttachHistory(new SchemaHistory(data, new Dictionary<string, int>(StringComparer.Ordinal) { [current.Hash] = 2, [newer.Hash] = 3 }));
        var view = new SchemaView(current) { Stored = newer, IsApplied = true, AppliedHash = newer.Hash };
        Assert.True(view.IsOlder);
        var types = new ContentTypes(new SchemaRegistry(Model.TestModel.Model, Model.TestModel.Model.Sites));

        Assert.Equal("author", types.Stored(current.FindType("author")!, view).Key);
    }

    private static string RepoRoot()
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

    private static IReadOnlyList<(string Locale, string[] Words)> WordLists()
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "sorting", "words.json")))!;
        return
        [
            .. json["lists"]!.AsArray()
                .Select(list => (Locale: (string)list!["locale"]!, Words: list["words"]!.AsArray().Select(w => (string)w!).ToArray()))
                .Where(list => list.Locale is "nb" or "sv" or "en"),
        ];
    }

    private static Task<AroniaTestHost> StartSortingAsync() =>
        AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<SortingSite>());

    private static SortingDb SortingDbContext(AroniaTestHost host) =>
        new(EntityFrameworkTestOptions.For<SortingDb>(host));

    private static ContentTypeSchema TypeOf(string key) => ContentSchema.From(ReadingModel.Model).FindType(key)!;

    private static string SeedActorJson => """{"kind":"system","id":"seed","client":null}""";

    [Fact]
    public async Task A_boolean_filter_uses_its_field_index()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, SqliteIndexes);
        await using var host = await Hosts.StartAsync();
        await Database.ExecuteAsync(host, """
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), 'landingPage', 'main', 'active', now(), '{"kind":"system","id":"seed"}'::jsonb FROM generate_series(1, 5000) RETURNING id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'main', id, 'en', 'landingPage',
                   jsonb_build_object('fields', jsonb_build_object('heading', 'Seeded', 'publishedOn', '2027-03-01', 'featured', random() < 0.5)),
                   'seed', now(), 'seed'
            FROM e
            """);
        await Database.ExecuteAsync(host, "ANALYZE aronia.published_documents");
        await using var db = TestModelDb(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        var direct = await ExplainAsync(db, pages.Where(d => d.Field(p => p.Featured)).Select(d => d.Id));
        var compared = await ExplainAsync(db, pages.Where(d => d.Field(p => p.Featured) == true).Select(d => d.Id));
        Assert.Contains("aronia_f_landingPage_featured", direct, StringComparison.Ordinal);
        Assert.Contains("aronia_f_landingPage_featured", compared, StringComparison.Ordinal);
    }

    private static async Task InsertPublishedAsync(TestDb db, Guid id, string type, string? site, string locale, JsonObject fields, string? title, ContentTypeSchema? schema = null)
    {
        if (site is null)
        {
            await db.ExecuteAsync(
                "INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1, $2, NULL, 'active', '2027-01-01T00:00:00.000000Z', $3::jsonb, 1)",
                id, type, SeedActorJson);
        }
        else
        {
            await db.ExecuteAsync(
                "INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by, revision) VALUES ($1, $2, $3, 'active', '2027-01-01T00:00:00.000000Z', $4::jsonb, 1)",
                id, type, site, SeedActorJson);
        }
        var document = new JsonObject
        {
            ["id"] = id.ToString(),
            ["type"] = type,
            ["locale"] = locale,
            ["sys"] = new JsonObject { ["title"] = title },
            ["fields"] = fields,
        }.ToJsonString();
        var keys = DocumentSortKeys.ToJson(schema ?? TypeOf(type), fields, title, locale);
        if (site is null)
        {
            await db.ExecuteAsync(
                "INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES (NULL, $1, $2, $3, $4::jsonb, 'seed', '2027-01-01T00:00:00.000000Z', $5, $6::jsonb)",
                id, locale, type, document, id.ToString(), keys);
        }
        else
        {
            await db.ExecuteAsync(
                "INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys) VALUES ($1, $2, $3, $4, $5::jsonb, 'seed', '2027-01-01T00:00:00.000000Z', $6, $7::jsonb)",
                site, id, locale, type, document, id.ToString(), keys);
        }
    }

    private static async Task<Guid[]> QueryApiOrderAsync(AroniaTestHost host, string type, string locale, IReadOnlyList<Guid> ids, string sort)
    {
        var query = $"entries?site=sorting&type={type}&locale={locale}&sort={sort}&limit=200&select=heading&where[id][in]={string.Join(",", ids)}";
        var json = (await host.Query.GetJson(query)).Expect(HttpStatusCode.OK).Json;
        return [.. json["items"]!.AsArray().Select(item => Guid.Parse((string)item!["id"]!))];
    }

    [Fact]
    public async Task Sortable_text_ordering_by_key_matches_the_query_api_for_the_word_fixtures_in_nb_sv_and_en()
    {
        await using var host = await StartSortingAsync();
        var seeded = new List<(string Locale, Guid[] Ids)>();
        await using (var db = await TestDb.OpenAsync(host))
        {
            await using var transaction = await db.BeginAsync();
            foreach (var (locale, words) in WordLists())
            {
                var ids = new Guid[words.Length];
                for (var i = 0; i < words.Length; i++)
                {
                    ids[i] = Guid.NewGuid();
                    var fields = new JsonObject { ["heading"] = words[i], ["lede"] = words[i] };
                    await InsertPublishedAsync(db, ids[i], "sortedPage", "sorting", locale, fields, words[i]);
                }
                seeded.Add((locale, ids));
            }
            await transaction.CommitAsync(Ct);
        }

        await using var context = SortingDbContext(host);
        var sql = context.Published<SortedPage>(SortingSite.Definition, "sv")
            .OrderBy(d => d.Field(s => s.Lede))
            .ToQueryString();
        Assert.Contains(SortKeySql("lede"), sql, StringComparison.Ordinal);
        Assert.Contains(SortCollation, sql, StringComparison.Ordinal);
        Assert.DoesNotContain(FieldSql("lede"), sql, StringComparison.Ordinal);

        foreach (var (locale, ids) in seeded)
        {
            var refs = ids.Select(id => new Ref<SortedPage>(id)).ToArray();
            var ascending = await context.Published<SortedPage>(SortingSite.Definition, locale)
                .Where(d => refs.Contains(d.Id))
                .OrderBy(d => d.Field(s => s.Lede))
                .Select(d => d.Id)
                .ToListAsync(Ct);
            Assert.Equal(ids, ascending.Select(r => r.Id));
            Assert.Equal(ids, await QueryApiOrderAsync(host, "sortedPage", locale, ids, "lede"));

            var descending = await context.Published<SortedPage>(SortingSite.Definition, locale)
                .Where(d => refs.Contains(d.Id))
                .OrderByDescending(d => d.Field(s => s.Lede))
                .Select(d => d.Id)
                .ToListAsync(Ct);
            Assert.Equal(ids.Reverse().ToArray(), descending.Select(r => r.Id));
            Assert.Equal(ids.Reverse().ToArray(), await QueryApiOrderAsync(host, "sortedPage", locale, ids, "-lede"));
        }
    }

    [Fact]
    public async Task Null_missing_and_empty_sortable_text_sorts_last_ascending_and_first_descending_and_pages_agree()
    {
        await using var host = await StartSortingAsync();
        var rows = new (string Name, string? Value, bool Missing)[]
        {
            ("alta", "Alta", false), ("alesund", "Ålesund", false), ("zoo", "Zoo", false), ("aa", "aa", false),
            ("null", null, false), ("empty", "", false), ("missing", null, true), ("orsta", "Ørsta", false), ("aasen", "Aasen", false),
        };
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using (var db = await TestDb.OpenAsync(host))
        {
            await using var transaction = await db.BeginAsync();
            foreach (var (name, value, missing) in rows)
            {
                var id = Guid.NewGuid();
                ids[name] = id;
                var fields = new JsonObject { ["heading"] = name };
                if (!missing)
                {
                    fields["lede"] = value is null ? null : JsonValue.Create(value);
                }
                await InsertPublishedAsync(db, id, "sortedPage", "sorting", "en", fields, name);
            }
            await transaction.CommitAsync(Ct);
        }

        var all = ids.Values.ToArray();
        var refs = all.Select(id => new Ref<SortedPage>(id)).ToArray();
        var emptyIds = new[] { ids["null"], ids["empty"], ids["missing"] }.Order().ToArray();
        var apiAscending = await QueryApiOrderAsync(host, "sortedPage", "en", all, "lede");
        var apiDescending = await QueryApiOrderAsync(host, "sortedPage", "en", all, "-lede");
        Assert.Equal(emptyIds, apiAscending[^3..]);
        Assert.Equal(emptyIds, apiDescending[..3]);

        await using var context = SortingDbContext(host);
        var articles = context.Published<SortedPage>(SortingSite.Definition, "en").Where(d => refs.Contains(d.Id));
        var ascending = await articles.OrderBy(d => d.Field(s => s.Lede)).ThenBy(d => d.Id).Select(d => d.Id).ToListAsync(Ct);
        Assert.Equal(emptyIds, ascending[^3..].Select(r => r.Id).ToArray());
        Assert.Equal(apiAscending, ascending.Select(r => r.Id).ToArray());
        var descending = await articles.OrderByDescending(d => d.Field(s => s.Lede)).ThenBy(d => d.Id).Select(d => d.Id).ToListAsync(Ct);
        Assert.Equal(emptyIds, descending[..3].Select(r => r.Id).ToArray());
        Assert.Equal(apiDescending, descending.Select(r => r.Id).ToArray());
        // Without a ThenBy, null keys still come first descending.
        var plainDescending = await articles.OrderByDescending(d => d.Field(s => s.Lede)).Select(d => d.Id).ToListAsync(Ct);
        Assert.Equal(emptyIds, plainDescending[..3].Select(r => r.Id).Order().ToArray());

        // Pages of three in both directions return every row once, in the listing's order.
        for (var offset = 0; offset < all.Length; offset += 3)
        {
            var page = await articles.OrderBy(d => d.Field(s => s.Lede)).ThenBy(d => d.Id).Skip(offset).Take(3).Select(d => d.Id).ToListAsync(Ct);
            Assert.Equal(apiAscending[offset..Math.Min(offset + 3, all.Length)], page.Select(r => r.Id).ToArray());
            var reverse = await articles.OrderByDescending(d => d.Field(s => s.Lede)).ThenBy(d => d.Id).Skip(offset).Take(3).Select(d => d.Id).ToListAsync(Ct);
            Assert.Equal(apiDescending[offset..Math.Min(offset + 3, all.Length)], reverse.Select(r => r.Id).ToArray());
        }
    }

    [Fact]
    public async Task Direct_sortable_text_ordering_works_with_thenby_joins_a_subquery_the_fallback_chain_and_a_compiled_query()
    {
        await using var host = await StartSortingAsync();
        var rows = new (string Name, string Lede, string Subtitle)[]
        {
            ("one", "Ålesund", "Zoo"),
            ("two", "Ålesund", "Alta"),
            ("three", "Alta", "Ørsta"),
            ("four", "Alta", "Bergen"),
            ("five", "Ørsta", "Aa"),
        };
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using (var db = await TestDb.OpenAsync(host))
        {
            await using var transaction = await db.BeginAsync();
            foreach (var (name, lede, subtitle) in rows)
            {
                var id = Guid.NewGuid();
                ids[name] = id;
                await InsertPublishedAsync(db, id, "sortedPage", "sorting", "en",
                    new JsonObject { ["heading"] = name, ["lede"] = lede, ["subtitle"] = subtitle }, name);
            }
            await transaction.CommitAsync(Ct);
        }

        var all = ids.Values.ToArray();
        var refs = all.Select(id => new Ref<SortedPage>(id)).ToArray();
        await using var context = SortingDbContext(host);
        var pages = context.Published<SortedPage>(SortingSite.Definition, "en").Where(d => refs.Contains(d.Id));

        var apiAscending = await QueryApiOrderAsync(host, "sortedPage", "en", all, "lede,subtitle");
        var ascending = await pages.OrderBy(d => d.Field(s => s.Lede)).ThenBy(d => d.Field(s => s.Subtitle)).Select(d => d.Id).ToListAsync(Ct);
        Assert.Equal(apiAscending, ascending.Select(r => r.Id).ToArray());
        var apiDescending = await QueryApiOrderAsync(host, "sortedPage", "en", all, "-lede,-subtitle");
        var descending = await pages.OrderByDescending(d => d.Field(s => s.Lede)).ThenByDescending(d => d.Field(s => s.Subtitle)).Select(d => d.Id).ToListAsync(Ct);
        Assert.Equal(apiDescending, descending.Select(r => r.Id).ToArray());

        // Ordering after a join, over two Published<T> in one statement.
        var joined = await (
            from a in pages
            join b in pages on a.Id equals b.Id
            orderby a.Field(s => s.Lede), b.Field(s => s.Subtitle)
            select a.Id).ToListAsync(Ct);
        Assert.Equal(apiAscending, joined.Select(r => r.Id).ToArray());
        var joinedSql = (
            from a in context.Published<SortedPage>(SortingSite.Definition, "en")
            join b in context.Published<SortedPage>(SortingSite.Definition, "en") on a.Id equals b.Id
            orderby a.Field(s => s.Lede), b.Field(s => s.Subtitle)
            select a.Id).ToQueryString();
        Assert.Contains(SortKeySql("lede"), joinedSql, StringComparison.Ordinal);
        Assert.Contains(SortKeySql("subtitle"), joinedSql, StringComparison.Ordinal);

        // Inside a subquery.
        var nested = context.Published<SortedPage>(SortingSite.Definition, "en").Where(d =>
            d.Id == context.Published<SortedPage>(SortingSite.Definition, "en")
                .Where(x => refs.Contains(x.Id))
                .OrderBy(x => x.Field(s => s.Lede))
                .ThenBy(x => x.Field(s => s.Subtitle))
                .Select(x => x.Id)
                .First());
        var nestedSql = nested.ToQueryString();
        Assert.Contains(SortKeySql("lede"), nestedSql, StringComparison.Ordinal);
        Assert.Contains(SortKeySql("subtitle"), nestedSql, StringComparison.Ordinal);
        Assert.Equal(apiAscending[0], (await nested.Select(d => d.Id).SingleAsync(Ct)).Id);

        // Through the site's fallback chain: sv falls back to en, and the en keys order the entries.
        var fallbackSql = context.Published<SortedPage>(SortingSite.Definition, "sv")
            .Where(d => refs.Contains(d.Id))
            .OrderBy(d => d.Field(s => s.Lede))
            .ThenBy(d => d.Field(s => s.Subtitle))
            .ToQueryString();
        Assert.Contains(FallbackSql, fallbackSql, StringComparison.Ordinal);
        var viaFallback = await context.Published<SortedPage>(SortingSite.Definition, "sv")
            .Where(d => refs.Contains(d.Id))
            .OrderBy(d => d.Field(s => s.Lede))
            .ThenBy(d => d.Field(s => s.Subtitle))
            .Select(d => d.Id)
            .ToListAsync(Ct);
        Assert.Equal(await QueryApiOrderAsync(host, "sortedPage", "sv", all, "lede,subtitle"), viaFallback.Select(r => r.Id).ToArray());
        Assert.Equal(apiAscending, viaFallback.Select(r => r.Id).ToArray());

        // A compiled query keeps the key ordering.
        var compiled = EF.CompileAsyncQuery((SortingDb db) =>
            db.Published<SortedPage>(SortingSite.Definition, "en")
                .OrderBy(d => d.Field(s => s.Lede))
                .ThenBy(d => d.Field(s => s.Subtitle))
                .Select(d => d.Id));
        var compiledIds = new List<Guid>();
        await foreach (var id in compiled(context))
        {
            compiledIds.Add(id.Id);
        }
        Assert.Equal(apiAscending, compiledIds.ToArray());
    }

    [Fact]
    public async Task Ordering_inside_a_group_by_uses_the_key_in_both_directions_with_nulls_and_empty_text()
    {
        await using var host = await StartSortingAsync();
        var rows = new (string Name, string? Value, bool Missing)[]
        {
            ("alesund", "Ålesund", false), ("alta", "Alta", false), ("ten", "Chapter 10", false), ("two", "Chapter 2", false),
            ("empty", "", false), ("null", null, false), ("missing", null, true), ("zoo", "Zoo", false),
        };
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using (var db = await TestDb.OpenAsync(host))
        {
            await using var transaction = await db.BeginAsync();
            foreach (var (name, value, missing) in rows)
            {
                var id = Guid.NewGuid();
                ids[name] = id;
                var fields = new JsonObject { ["heading"] = name };
                if (!missing)
                {
                    fields["lede"] = value is null ? null : JsonValue.Create(value);
                }
                await InsertPublishedAsync(db, id, "sortedPage", "sorting", "en", fields, name);
            }
            await transaction.CommitAsync(Ct);
        }

        var all = ids.Values.ToArray();
        var refs = all.Select(id => new Ref<SortedPage>(id)).ToArray();
        var apiAsc = await QueryApiOrderAsync(host, "sortedPage", "en", all, "lede");
        var apiDesc = await QueryApiOrderAsync(host, "sortedPage", "en", all, "-lede");
        await using var context = SortingDbContext(host);
        // Give each row a distinct visibility tag so string.Join over the order writes it; Reader.Preview reads them all.
        var tags = ids.ToDictionary(pair => pair.Value, pair => pair.Key);
        await using (var db = await TestDb.OpenAsync(host))
        {
            foreach (var (id, tag) in tags)
            {
                await db.ExecuteAsync("UPDATE aronia.published_documents SET visibility = $1 WHERE entry_id = $2", tag, id);
            }
        }
        var groups = context.Published<SortedPage>(SortingSite.Definition, "en", Reader.Preview).Where(d => refs.Contains(d.Id)).GroupBy(d => d.Locale);

        var firsts = await groups.Select(g => new
        {
            Asc = g.OrderBy(d => d.Field(s => s.Lede)).ThenBy(d => d.Id).First().Id.Id,
            Desc = g.OrderByDescending(d => d.Field(s => s.Lede)).ThenBy(d => d.Id).First().Id.Id,
        }).SingleAsync(Ct);
        Assert.Equal(apiAsc[0], firsts.Asc);
        Assert.Equal(apiDesc[0], firsts.Desc);

        // EF Core's SQLite provider has no ordered string aggregate (string.Join over an ordered group), so only Npgsql's is here.
        if (!SqliteTestStorage.Selected)
        {
            var joinedAsc = await groups.Select(g => string.Join(",", g.OrderBy(d => d.Field(s => s.Lede)).ThenBy(d => d.Id).Select(d => d.Visibility))).SingleAsync(Ct);
            var joinedDesc = await groups.Select(g => string.Join(",", g.OrderByDescending(d => d.Field(s => s.Lede)).ThenBy(d => d.Id).Select(d => d.Visibility))).SingleAsync(Ct);
            Assert.Equal(string.Join(",", apiAsc.Select(id => tags[id])), joinedAsc);
            Assert.Equal(string.Join(",", apiDesc.Select(id => tags[id])), joinedDesc);
        }
    }

    [Fact]
    public async Task A_renamed_sortable_field_orders_by_its_key_and_no_sort_key_column_is_exposed()
    {
        Assert.DoesNotContain(typeof(PublishedDocument<SortedPage>).GetProperties(BindingFlags.Public | BindingFlags.Instance), p => p.Name == "SortKeys");
        Assert.DoesNotContain(typeof(PublishedDocument<SortedPage>).GetProperties(BindingFlags.Public | BindingFlags.Instance), p => p.Name == "Title");
        await using var host = await StartSortingAsync();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await using (var db = await TestDb.OpenAsync(host))
        {
            await using var transaction = await db.BeginAsync();
            // The first document stores its value under the earlier key; both sort keys are under the current key.
            await InsertPublishedAsync(db, ids[0], "sorted", null, "nb", new JsonObject { ["heading"] = "A", ["blurb"] = "Alta" }, "A");
            await InsertPublishedAsync(db, ids[1], "sorted", null, "nb", new JsonObject { ["heading"] = "B", ["deck"] = "Ålesund" }, "B");
            await transaction.CommitAsync(Ct);
        }
        await using var context = SortingDbContext(host);
        var refs = ids.Select(id => new Ref<SortedText>(id)).ToArray();
        var query = context.Published<SortedText>(SortingSite.Definition, "nb")
            .Where(d => refs.Contains(d.Id))
            .OrderBy(d => d.Field(s => s.Deck));
        Assert.Contains(SortKeySql("deck"), query.ToQueryString(), StringComparison.Ordinal);
        var ordered = await query.Select(d => d.Id).ToListAsync(Ct);
        Assert.Equal(ids, ordered.Select(r => r.Id));
    }

    [Fact]
    public async Task Ordering_by_a_sortable_text_field_uses_its_key_index_and_leaves_other_shapes_alone()
    {
        await using var host = await StartSortingAsync();
        await using var context = SortingDbContext(host);
        // Which shapes read the key, and which the value, is the same on both storages; each checks its own index.
        if (!SqliteTestStorage.Selected)
        {
            await using (var db = await TestDb.OpenAsync(host))
            {
                await db.ExecuteAsync("""
                    WITH e AS (
                        INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                        SELECT uuidv7(), 'sortedPage', 'sorting', 'active', now(), '{"kind":"system","id":"seed"}'::jsonb FROM generate_series(1, 5000) RETURNING id)
                    INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys)
                    SELECT 'sorting', id, 'en', 'sortedPage',
                           jsonb_build_object('fields', jsonb_build_object('heading', 'Seeded', 'lede', id::text)),
                           'seed', now() - random() * interval '300 days', 'seed',
                           jsonb_build_object('sys.title', 'x', 'lede', id::text)
                    FROM e
                    """);
                await db.ExecuteAsync("ANALYZE aronia.published_documents");
            }
        }

        var sorted = context.Published<SortedPage>(SortingSite.Definition, "en")
            .OrderBy(d => d.Field(s => s.Lede))
            .Take(20)
            .Select(d => new { d.Id, Lede = d.Field(s => s.Lede) });
        var sql = sorted.ToQueryString();
        var orderBy = sql[sql.LastIndexOf("ORDER BY ", StringComparison.Ordinal)..];
        Assert.Contains(SortKeySql("lede"), orderBy, StringComparison.Ordinal);
        Assert.Contains(SortCollation, orderBy, StringComparison.Ordinal);
        Assert.DoesNotContain(FieldSql("lede"), orderBy, StringComparison.Ordinal);
        if (!SqliteTestStorage.Selected)
        {
            Assert.Contains("aronia_s_sortedPage_lede", await ExplainAsync(context, sorted), StringComparison.Ordinal);
        }

        // A text field that isn't [Sortable], a sortable number and sorting after a projection stay on the value.
        var noteSql = context.Published<SortedText>(SortingSite.Definition, "en")
            .OrderBy(d => d.Field(s => s.Note))
            .ToQueryString();
        var noteOrder = noteSql[noteSql.LastIndexOf("ORDER BY ", StringComparison.Ordinal)..];
        Assert.Contains(FieldSql("note"), noteOrder, StringComparison.Ordinal);
        Assert.DoesNotContain("sort_keys", noteOrder, StringComparison.Ordinal);
        var rankSql = context.Published<SortedText>(SortingSite.Definition, "en")
            .OrderBy(d => d.Field(s => s.Rank))
            .ToQueryString();
        var rankOrder = rankSql[rankSql.LastIndexOf("ORDER BY ", StringComparison.Ordinal)..];
        Assert.Contains(FieldSql("rank"), rankOrder, StringComparison.Ordinal);
        Assert.DoesNotContain("sort_keys", rankOrder, StringComparison.Ordinal);
        var projectedSql = context.Published<SortedText>(SortingSite.Definition, "en")
            .Select(d => new { d.Id, Lede = d.Field(s => s.Lede) })
            .OrderBy(x => x.Lede)
            .ToQueryString();
        var projectedOrder = projectedSql[projectedSql.LastIndexOf("ORDER BY ", StringComparison.Ordinal)..];
        Assert.DoesNotContain("sort_keys", projectedOrder, StringComparison.Ordinal);
        Assert.Contains(FieldSql("lede"), projectedOrder, StringComparison.Ordinal);
        // Filters and comparisons still read the value, not the key.
        var whereSql = context.Published<SortedText>(SortingSite.Definition, "en")
            .Where(d => d.Field(s => s.Lede) == "Alta")
            .ToQueryString();
        Assert.Contains(FieldSql("lede"), whereSql, StringComparison.Ordinal);
        Assert.DoesNotContain(SortKeySql("lede"), whereSql, StringComparison.Ordinal);
    }

    /// <summary>The manifest of an older applied schema: <paramref name="changes"/> edits it in place.</summary>
    private static async Task PretendOlderAsync(AroniaTestHost host, Action<JsonArray> changes)
    {
        var manifest = JsonNode.Parse(ReadingModel.ManifestJson)!.AsObject();
        var types = manifest["types"]!.AsArray();
        changes(types);
        manifest["hash"] = "sha256:older";
        await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
    }

    private static JsonObject FieldOf(JsonArray types, string type, string field) =>
        (JsonObject)types.Single(t => (string?)t!["key"] == type)!["fields"]!.AsArray().Single(f => (string?)f!["key"] == field)!;

    private static void AddObsoleteField(JsonArray types, string type) =>
        types.Single(t => (string?)t!["key"] == type)!["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "key": "obsolete", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));

    private static async Task<Guid> CreateSortedTextAsync(AroniaTestHost host, string heading, string lede, string? deck = null)
    {
        var fields = new JsonObject { ["heading"] = heading, ["lede"] = lede };
        if (deck is not null)
        {
            fields["deck"] = deck;
        }
        var body = new JsonObject { ["type"] = "sorted", ["locale"] = "en", ["fields"] = fields };
        return Guid.Parse(await Entries.CreateAndPublishAsync(host, body));
    }

    [Fact]
    public async Task A_sortable_field_added_by_a_plan_applied_while_the_app_runs_rebuilds_cached_queries()
    {
        var host = await StartSortingAsync();
        try
        {
            var ids = new[]
            {
                await CreateSortedTextAsync(host, "Ten", "Chapter 10"),
                await CreateSortedTextAsync(host, "Two", "Chapter 2"),
            };
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"obsolete\":\"old\"}' WHERE entry_id = $1::uuid", ids[0]);
            await PretendOlderAsync(host, types =>
            {
                FieldOf(types, "sorted", "lede").Remove("sortable");
                AddObsoleteField(types, "sorted");
            });
            host = await host.RestartAsync();
            Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsPending);

            var references = ids.Select(id => new Ref<SortedText>(id)).ToArray();
            var context = SortingDbContext(host);
            var entries = context.Published<SortedText>(SortingSite.Definition, "en").Where(d => references.Contains(d.Id));
            var before = entries.OrderBy(d => d.Field(s => s.Lede)).Select(d => d.Id);
            var beforeSql = before.ToQueryString();
            Assert.DoesNotContain(AnySortKeySql, beforeSql, StringComparison.Ordinal);
            Assert.Contains(FieldSql("lede"), beforeSql, StringComparison.Ordinal);
            Assert.Equal(2, await before.CountAsync(Ct));

            // A query with a captured parameter caches the same way.
            var wanted = "Two";
            var filteredBefore = entries.Where(d => d.Field(s => s.Heading) == wanted).OrderBy(d => d.Field(s => s.Lede)).Select(d => d.Id);
            Assert.DoesNotContain(AnySortKeySql, filteredBefore.ToQueryString(), StringComparison.Ordinal);
            Assert.Equal(ids[1], (await filteredBefore.SingleAsync(Ct)).Id);

            (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
            Assert.False(host.Services.GetRequiredService<SchemaRegistry>().IsPending);
            var expected = await QueryApiOrderAsync(host, "sorted", "en", ids, "lede");

            // The same query, in the same context and in a new one, uses the schema the plan applied.
            await using var fresh = SortingDbContext(host);
            var sameContext = context.Published<SortedText>(SortingSite.Definition, "en").Where(d => references.Contains(d.Id))
                .OrderBy(d => d.Field(s => s.Lede)).Select(d => d.Id);
            var freshContext = fresh.Published<SortedText>(SortingSite.Definition, "en").Where(d => references.Contains(d.Id))
                .OrderBy(d => d.Field(s => s.Lede)).Select(d => d.Id);
            Assert.Contains(SortKeySql("lede"), sameContext.ToQueryString(), StringComparison.Ordinal);
            Assert.Contains(SortKeySql("lede"), freshContext.ToQueryString(), StringComparison.Ordinal);
            Assert.Equal(expected, (await sameContext.ToListAsync(Ct)).Select(r => r.Id));
            Assert.Equal(expected, (await freshContext.ToListAsync(Ct)).Select(r => r.Id));

            var filteredFresh = fresh.Published<SortedText>(SortingSite.Definition, "en").Where(d => references.Contains(d.Id))
                .Where(d => d.Field(s => s.Heading) == wanted).OrderBy(d => d.Field(s => s.Lede)).Select(d => d.Id);
            Assert.Contains(SortKeySql("lede"), filteredFresh.ToQueryString(), StringComparison.Ordinal);
            Assert.Equal(ids[1], (await filteredFresh.SingleAsync(Ct)).Id);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_field_renamed_by_a_plan_applied_while_the_app_runs_rebuilds_cached_queries()
    {
        var host = await StartSortingAsync();
        try
        {
            var id = await CreateSortedTextAsync(host, "A", "Alta", deck: "Deck value");
            // Stored under the field's earlier key, with a value of a field the code no longer has (keeping the plan pending).
            await Database.ExecuteAsync(host, """
                UPDATE aronia.versions
                SET data = (data - 'deck') || jsonb_build_object('blurb', data -> 'deck', 'obsolete', 'old')
                WHERE entry_id = $1::uuid
                """, id);
            await Database.ExecuteAsync(host, """
                UPDATE aronia.published_documents
                SET doc = jsonb_set(doc, '{fields}', ((doc -> 'fields') - 'deck') || jsonb_build_object('blurb', doc -> 'fields' -> 'deck', 'obsolete', 'old'))
                WHERE entry_id = $1::uuid
                """, id);
            await PretendOlderAsync(host, types =>
            {
                var deck = FieldOf(types, "sorted", "deck");
                deck["key"] = "blurb";
                deck.Remove("renamedFrom");
                AddObsoleteField(types, "sorted");
            });
            host = await host.RestartAsync();
            Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsPending);
            var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
            Assert.Contains(plan["steps"]!.AsArray(), s => (string?)s!["kind"] == "rename");

            var context = SortingDbContext(host);
            var before = context.Published<SortedText>(SortingSite.Definition, "en").Where(d => d.Field(s => s.Deck) == "Deck value").Select(d => d.Id);
            var beforeSql = before.ToQueryString();
            Assert.Contains(FieldSql("blurb"), beforeSql, StringComparison.Ordinal);
            Assert.DoesNotContain(FieldSql("deck"), beforeSql, StringComparison.Ordinal);
            Assert.Equal(id, (await before.SingleAsync(Ct)).Id);

            (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
            Assert.False(host.Services.GetRequiredService<SchemaRegistry>().IsPending);

            var sameContext = context.Published<SortedText>(SortingSite.Definition, "en").Where(d => d.Field(s => s.Deck) == "Deck value").Select(d => d.Id);
            var afterSql = sameContext.ToQueryString();
            Assert.Contains(FieldSql("deck"), afterSql, StringComparison.Ordinal);
            Assert.DoesNotContain(FieldSql("blurb"), afterSql, StringComparison.Ordinal);
            Assert.Equal(id, (await sameContext.SingleAsync(Ct)).Id);

            await using var fresh = SortingDbContext(host);
            var freshQuery = fresh.Published<SortedText>(SortingSite.Definition, "en").Where(d => d.Field(s => s.Deck) == "Deck value").Select(d => d.Id);
            Assert.Contains(FieldSql("deck"), freshQuery.ToQueryString(), StringComparison.Ordinal);
            Assert.Equal(id, (await freshQuery.SingleAsync(Ct)).Id);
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
