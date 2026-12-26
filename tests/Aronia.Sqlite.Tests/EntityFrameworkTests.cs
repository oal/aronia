using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Postgres;
using Aronia.EntityFrameworkCore;
using Aronia.Operations.Entries;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Model = Aronia.TestModel;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// What is SQLite's own in the EF Core bridge (the shared behaviour is EntityFrameworkBridgeTests, which runs on both
/// storages): the attached file, its locks, paths and plans, and the values compared as SQLite stores them.
/// </summary>
public sealed partial class EntityFrameworkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Review
    {
        public int Id { get; set; }
        public Ref<Model.LandingPage> Page { get; set; } = null!;
        public int Rating { get; set; }
    }

    public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
    {
        public DbSet<Review> Reviews => Set<Review>();
    }

    private static Task<SqliteHost> StartAsync(string? path = null) =>
        SqliteHost.StartAsync(path: path, model: cms => cms.AddContentModel<Model.TestModel>().AddSite<Model.MainSite>().AddSite<Model.DocsSite>());

    private static DbContextOptions<ShopDb> Options(IServiceProvider services, string connectionString, Action<Microsoft.EntityFrameworkCore.Infrastructure.SqliteDbContextOptionsBuilder>? sqlite = null) =>
        Options(services, o => o.UseSqlite(connectionString, x => { x.UseAronia(services); sqlite?.Invoke(x); }));

    private static DbContextOptions<ShopDb> Options(IServiceProvider services, Action<DbContextOptionsBuilder<ShopDb>> configure) =>
        Options<ShopDb>(services, o => configure((DbContextOptionsBuilder<ShopDb>)o));

    private static DbContextOptions<T> Options<T>(IServiceProvider services, Action<DbContextOptionsBuilder> configure) where T : DbContext
    {
        var builder = new DbContextOptionsBuilder<T>();
        configure(builder);
        builder.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        return builder.Options;
    }

    private static string AppPath(SqliteHost host, string name = "shop.db") => Path.Combine(Path.GetDirectoryName(host.Path)!, name);

    private static async Task<ShopDb> ShopAsync(SqliteHost host, string? name = null)
    {
        var db = new ShopDb(Options(host.Services, $"Data Source={AppPath(host, name ?? "shop.db")}"));
        await db.Database.EnsureCreatedAsync(Ct);
        return db;
    }

    /// <param name="parent">The site has one root page, so every page after the first is below it.</param>
    private static async Task<Guid> PublishAsync(SqliteHost host, JsonObject fields, Guid? parent = null)
    {
        var created = await host.RunAsync(new CreateEntry
        {
            Type = "landingPage", Site = "main", Fields = fields, Parent = parent is { } p ? new EntryRef(p) : null,
        });
        await host.RunAsync(new PublishEntry { Entry = created.Entry.Id });
        return created.Entry.Id;
    }

    private static JsonObject Page(string slug, string heading) => new() { ["slug"] = slug, ["heading"] = heading, ["publishedOn"] = "2027-03-01" };

    private static IQueryable<PublishedDocument<Model.LandingPage>> Pages(DbContext db) => db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");

    private static async Task<Guid[]> QueryApiAsync(SqliteHost host, string query)
    {
        using var response = await host.Query.GetAsync(new Uri($"/api/query/v1/entries?site=main&type=landingPage&locale=en&limit=200&select=heading&{query}", UriKind.Relative), Ct);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        return [.. json["items"]!.AsArray().Select(i => Guid.Parse((string)i!["id"]!))];
    }

    private static async Task<string> ScalarAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    [Fact]
    public async Task Field_values_compare_as_they_are_stored()
    {
        await using var host = await StartAsync();
        var full = Page("full", "Full");
        full["readingMinutes"] = 10;
        full["views"] = 5_000_000_000L;
        full["rating"] = 2;
        full["featured"] = true;
        full["opensAt"] = "09:30:00";
        full["eventStart"] = "2027-03-01T09:30:00.5Z";
        full["price"] = "19.900";
        var first = await PublishAsync(host, full);
        var empty = Page("empty", "Empty");
        empty["publishedOn"] = "2026-12-31";
        var second = await PublishAsync(host, empty, first);
        await using var db = await ShopAsync(host);
        var pages = Pages(db);

        async Task Only(Guid id, System.Linq.Expressions.Expression<Func<PublishedDocument<Model.LandingPage>, bool>> where) =>
            Assert.Equal([id], (await pages.Where(where).Select(d => d.Id).ToListAsync(Ct)).Select(r => r.Id));

        await Only(first, d => d.Field(p => p.ReadingMinutes) == 10);
        await Only(first, d => d.Field(p => p.ReadingMinutes) > 9);
        await Only(first, d => d.Field(p => p.Views) == 5_000_000_000L);
        // A double stored as 2 compares with 2.0.
        await Only(first, d => d.Field(p => p.Rating) == 2.0);
        await Only(first, d => d.Field(p => p.Rating) >= 1.5);
        await Only(second, d => d.Field(p => p.Rating) == null);
        await Only(first, d => d.Field(p => p.Featured));
        await Only(second, d => d.Field(p => p.Featured) == false);
        await Only(second, d => d.Field(p => p.PublishedOn) < new DateOnly(2027, 1, 1));
        await Only(first, d => d.Field(p => p.OpensAt) == new TimeOnly(9, 30));
        await Only(first, d => d.Field(p => p.EventStart) == new DateTimeOffset(2027, 3, 1, 9, 30, 0, 500, TimeSpan.Zero));
        await Only(first, d => d.Field(p => p.EventStart) == new DateTimeOffset(2027, 3, 1, 10, 30, 0, 500, TimeSpan.FromHours(1)));
        await Only(first, d => d.Field(p => p.EventStart) > new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero));
        await Only(first, d => d.Field(p => p.Price) == 19.9m);
        await Only(second, d => d.Field(p => p.EventStart) == null);

        var read = await pages.Where(d => d.Field(p => p.Featured)).Select(d => new
        {
            Minutes = d.Field(p => p.ReadingMinutes), Views = d.Field(p => p.Views), Rating = d.Field(p => p.Rating), Featured = d.Field(p => p.Featured),
            On = d.Field(p => p.PublishedOn), At = d.Field(p => p.OpensAt), Event = d.Field(p => p.EventStart), Price = d.Field(p => p.Price), d.PublishedAt, d.Visibility,
        }).SingleAsync(Ct);
        Assert.Equal((10, 5_000_000_000L, 2.0, true, new DateOnly(2027, 3, 1), new TimeOnly(9, 30), 19.9m),
            (read.Minutes, read.Views, read.Rating!.Value, read.Featured, read.On, read.At!.Value, read.Price));
        Assert.Equal(new DateTimeOffset(2027, 3, 1, 9, 30, 0, 500, TimeSpan.Zero), read.Event);
        Assert.Equal("public", read.Visibility);

        // published_at is in Aronia's time text: comparisons and sorts on it hold.
        var published = read.PublishedAt;
        Assert.Equal(TimeSpan.Zero, published.Offset);
        await Only(first, d => d.PublishedAt == published);
        Assert.Equal(2, await pages.CountAsync(d => d.PublishedAt > published.AddDays(-1) && d.PublishedAt <= DateTimeOffset.MaxValue, Ct));
        await Only(second, d => d.PublishedAt > published);
        Assert.Equal([second, first], (await pages.OrderByDescending(d => d.PublishedAt).Select(d => d.Id).ToListAsync(Ct)).Select(r => r.Id));

        // The app's own rows hold ids as Aronia does, so joins match.
        db.Reviews.Add(new Review { Page = first, Rating = 5 });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(first.ToString("D"), await ScalarAsync(AppPath(host), "SELECT Page FROM Reviews"));
        var joined = await (from r in db.Reviews join d in pages on r.Page equals d.Id select d.Field(p => p.Heading)).SingleAsync(Ct);
        Assert.Equal("Full", joined);
        Assert.Equal(1, await db.Reviews.CountAsync(r => pages.Any(d => d.Id == r.Page && d.Field(p => p.ReadingMinutes) == r.Rating * 2), Ct));
    }

    [Theory]
    [InlineData(ParameterTranslationMode.MultipleParameters)]
    [InlineData(ParameterTranslationMode.Parameter)]
    [InlineData(ParameterTranslationMode.Constant)]
    public async Task Collections_of_field_values_compare_as_stored(ParameterTranslationMode mode)
    {
        await using var host = await StartAsync();
        var full = Page("full", "Full");
        full["readingMinutes"] = 10;
        full["rating"] = 2;
        full["featured"] = true;
        full["opensAt"] = "09:30:00";
        full["eventStart"] = "2027-03-01T09:30:00Z";
        full["price"] = "19.9";
        var first = await PublishAsync(host, full);
        await PublishAsync(host, Page("empty", "Empty"), first);
        await (await ShopAsync(host)).DisposeAsync();
        await using var db = new ShopDb(Options(host.Services, $"Data Source={AppPath(host)}", x => x.UseParameterizedCollectionMode(mode)));
        var pages = Pages(db);

        async Task One(System.Linq.Expressions.Expression<Func<PublishedDocument<Model.LandingPage>, bool>> where) =>
            Assert.Equal([first], (await pages.Where(where).Select(d => d.Id).ToListAsync(Ct)).Select(r => r.Id));

        var headings = new[] { "Full", "Nope" };
        var ids = new[] { new Ref<Model.LandingPage>(first) };
        var minutes = new[] { 10, 11 };
        var ratings = new[] { 2.0, 3.5 };
        var flags = new[] { true };
        var times = new[] { new TimeOnly(9, 30) };
        var events = new[] { new DateTimeOffset(2027, 3, 1, 9, 30, 0, TimeSpan.Zero) };
        var prices = new[] { 19.9m };
        await One(d => headings.Contains(d.Field(p => p.Heading)));
        await One(d => ids.Contains(d.Id));
        await One(d => minutes.Contains(d.Field(p => p.ReadingMinutes)));
        await One(d => ratings.Contains(d.Field(p => p.Rating)!.Value));
        await One(d => flags.Contains(d.Field(p => p.Featured)));
        await One(d => times.Contains(d.Field(p => p.OpensAt)!.Value));
        await One(d => events.Contains(d.Field(p => p.EventStart)!.Value));
        await One(d => prices.Contains(d.Field(p => p.Price)));
        var dates = new[] { new DateOnly(2027, 3, 1) };
        Assert.Equal(2, await pages.CountAsync(d => dates.Contains(d.Field(p => p.PublishedOn)), Ct));
    }

    [Fact]
    public async Task Empty_values_of_fields_sort_as_in_the_query_api_and_the_apps_columns_as_in_sqlite()
    {
        await using var host = await StartAsync();
        var ids = new List<Guid>();
        foreach (var (slug, minutes, summary) in new (string, int?, string?)[] { ("a", 3, "Ålesund"), ("b", null, null), ("c", 1, "Zoo"), ("d", null, "") })
        {
            var fields = Page(slug, slug);
            if (minutes is { } m)
            {
                fields["readingMinutes"] = m;
                fields["eventStart"] = $"2027-03-0{m}T09:30:00Z";
            }
            if (summary is not null)
            {
                fields["summary"] = summary;
            }
            ids.Add(await PublishAsync(host, fields, ids.Count > 0 ? ids[0] : null));
        }
        await using var db = await ShopAsync(host);
        var pages = Pages(db);

        async Task Same(string sort, IOrderedQueryable<PublishedDocument<Model.LandingPage>> ordered) =>
            Assert.Equal(await QueryApiAsync(host, "sort=" + sort), (await ordered.ThenBy(d => d.Id).Select(d => d.Id).ToListAsync(Ct)).Select(r => r.Id));

        await Same("eventStart", pages.OrderBy(d => d.Field(p => p.EventStart)));
        await Same("-eventStart", pages.OrderByDescending(d => d.Field(p => p.EventStart)));
        await Same("summary", pages.OrderBy(d => d.Field(p => p.Summary)));
        await Same("-summary", pages.OrderByDescending(d => d.Field(p => p.Summary)));
        // Through a subquery the field is a column, and its empty values still sort so.
        var projected = await pages.Select(d => new { d.Id, Start = d.Field(p => p.EventStart) }).Distinct().OrderBy(x => x.Start).ThenBy(x => x.Id)
            .Skip(0).Take(10).Where(x => x.Id != null).ToListAsync(Ct);
        Assert.Equal(await QueryApiAsync(host, "sort=eventStart"), projected.Select(x => x.Id.Id));
        // The app's own columns keep SQLite's order: nulls first ascending.
        db.Reviews.AddRange(new Review { Page = ids[0], Rating = 2 }, new Review { Page = ids[1], Rating = 1 });
        await db.SaveChangesAsync(Ct);
        var sql = db.Reviews.OrderBy(r => r.Rating).ToQueryString();
        Assert.DoesNotContain("NULLS", sql, StringComparison.Ordinal);
        Assert.Contains("NULLS LAST", pages.OrderBy(d => d.Field(p => p.EventStart)).ToQueryString(), StringComparison.Ordinal);
    }

    /// <summary>Enough documents that a scan would be worse than a seek, written as the CMS's writer would.</summary>
    private static async Task SeedAsync(SqliteHost host)
    {
        await using var connection = new SqliteConnection($"Data Source={host.Path};Pooling=False");
        await connection.OpenAsync(Ct);
        SqliteDb.Register(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            BEGIN;
            CREATE TEMP TABLE seed AS
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5000) SELECT uuidv7() AS id, i FROM n;
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT id, 'landingPage', 'main', 'active', '2027-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}', 1 FROM seed;
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag, sort_keys)
                SELECT 'main', id, 'en', 'landingPage',
                       json_object('fields', json_object('heading', 'Seeded', 'summary', 's' || i, 'readingMinutes', i % 600, 'eventStart', '2027-01-01T00:00:00Z', 'featured', json(CASE WHEN i % 2 = 0 THEN 'true' ELSE 'false' END))),
                       'seed', '2027-01-01T00:00:00.000000Z', 'seed', json_object('sys.title', 'x', 'summary', 's' || i)
                FROM seed;
            COMMIT;
            """;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<string> PlanAsync<T>(DbContext db, IQueryable<T> query)
    {
        await db.Database.OpenConnectionAsync(Ct);
        try
        {
            await using var command = query.CreateDbCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
            var lines = new List<string>();
            await using DbDataReader reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(3));
            }
            return string.Join("\n", lines);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    [Fact]
    public async Task Filters_sorts_and_joins_use_the_read_models_indexes()
    {
        await using var host = await StartAsync();
        await SeedAsync(host);
        await using var db = await ShopAsync(host);
        var pages = Pages(db);

        var filtered = await PlanAsync(db, pages.Where(d => d.Field(p => p.ReadingMinutes) == 7).Select(d => d.Id));
        Assert.Contains("USING INDEX aronia_f_landingPage_readingMinutes (site_id=? AND locale=? AND <expr>=?)", filtered, StringComparison.Ordinal);

        var ranged = await PlanAsync(db, pages.Where(d => d.Field(p => p.EventStart) > new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero)).Select(d => d.Id));
        Assert.Contains("aronia_f_landingPage_eventStart (site_id=? AND locale=? AND <expr>>?)", ranged, StringComparison.Ordinal);

        var flagged = await PlanAsync(db, pages.Where(d => d.Field(p => p.Featured)).Select(d => d.Id));
        Assert.Contains("aronia_f_landingPage_featured (site_id=? AND locale=? AND <expr>=?)", flagged, StringComparison.Ordinal);
        var flaggedTrue = await PlanAsync(db, pages.Where(d => d.Field(p => p.Featured) == true).Select(d => d.Id));
        Assert.Contains("aronia_f_landingPage_featured (site_id=? AND locale=? AND <expr>=?)", flaggedTrue, StringComparison.Ordinal);

        var joined = await PlanAsync(db,
            from r in db.Reviews
            join d in pages on r.Page equals d.Id
            select new { r.Rating, Heading = d.Field(p => p.Heading) });
        Assert.Contains("SEARCH pd USING INDEX published_documents_key (<expr>=? AND entry_id=? AND locale=?)", joined, StringComparison.Ordinal);

        // A sort on a [Sortable] text field reads the key index in order: no sorting of its own for the first page.
        var sorted = await PlanAsync(db, pages.OrderBy(d => d.Field(p => p.Summary)).Select(d => d.Id).Take(20));
        Assert.Contains("aronia_s_landingPage_summary", sorted, StringComparison.Ordinal);
        Assert.DoesNotContain("TEMP B-TREE", sorted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("nb")] // A fallback chain of two.
    public async Task A_join_by_id_of_a_type_that_may_be_shared_seeks_the_documents_key(string locale)
    {
        await using var host = await StartAsync();
        var commands = new Recording();
        await using var db = new TagDb(Options<TagDb>(host.Services,
            o => o.UseSqlite($"Data Source={AppPath(host, "tags.db")}", x => x.UseAronia(host.Services)).AddInterceptors(commands)));
        await db.Database.EnsureCreatedAsync(Ct);
        var tags = db.Published<Model.Tag>(Model.DocsSite.Definition, locale);
        var joined = db.Marks.Join(tags, m => m.Tag, d => d.Id, (m, d) => new { m.Id, m.Rank, d.Locale });

        foreach (var run in new Func<Task>[]
        {
            () => joined.ToListAsync(Ct),
            () => db.Marks.LeftJoin(tags, m => m.Tag, d => d.Id, (m, d) => new { m.Id, d!.Locale }).ToListAsync(Ct),
            () => joined.GroupBy(j => j.Rank).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(Ct),
            () => joined.CountAsync(Ct),
            () => joined.Select(j => j.Locale).Distinct().ToListAsync(Ct),
            () => joined.OrderBy(j => j.Rank).Select(j => j.Id).Take(10).ToListAsync(Ct),
        })
        {
            await run();
            var plan = await ExplainAsync(db, commands.Last!);
            var searches = plan.Split('\n').Where(line => line.StartsWith("SEARCH pd USING", StringComparison.Ordinal)
                && line.Contains("INDEX published_documents_", StringComparison.Ordinal)).ToList();
            var search = Assert.Single(searches);
            Assert.DoesNotContain("SCAN pd USING", plan, StringComparison.Ordinal);
            if (locale == "en")
            {
                // Each of the app's rows seeks its entry, and nothing is read ahead into a temporary table or index.
                Assert.Contains("INDEX published_documents_key (<expr>=? AND entry_id=? AND locale=?", search, StringComparison.Ordinal);
                Assert.DoesNotContain("MATERIALIZE", plan, StringComparison.Ordinal);
                Assert.DoesNotContain("AUTOMATIC", plan, StringComparison.Ordinal);
            }
            else
            {
                // A chain's documents are read before the join, so what bounds the read is the type: without it, every
                // published document of the site.
                Assert.Contains("type=?", search, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("en", "INDEX aronia_f_note_summary (ANY(site_id) AND locale=? AND <expr>=?)")]
    // A chain picks each entry's locale before the filter applies, so it reads the type's documents.
    [InlineData("nb", "type=?")]
    public async Task A_filter_on_a_field_of_a_type_that_may_be_shared_does_not_read_other_types(string locale, string expected)
    {
        // The test model with the note's summary filterable, so that a type that may be shared has a field index.
        await using var host = await SqliteHost.StartAsync(model: cms => cms.AddContentModel<FilterableNotes>().AddSite<Model.MainSite>().AddSite<Model.DocsSite>());
        await using var db = await ShopAsync(host);
        var notes = db.Published<Model.Note>(Model.DocsSite.Definition, locale);

        // The site is no column of the field's index that the condition can seek: SQLite skips through it (Statistics.cs).
        var plan = await PlanAsync(db, notes.Where(d => d.Field(n => n.Summary) == "Ridge").Select(d => d.Id));

        var search = Assert.Single(plan.Split('\n'), line => line.StartsWith("SEARCH pd USING", StringComparison.Ordinal));
        Assert.Contains(expected, search, StringComparison.Ordinal);
    }

    private sealed class FilterableNotes : IContentModel
    {
        public static ContentModel Model { get; } = Build();

        private static ContentModel Build()
        {
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.Model.ManifestJson)!.AsObject();
            var note = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "note")!;
            note["fields"]!.AsArray().Single(f => (string?)f!["key"] == "summary")!["filterable"] = true;
            var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
            manifest["hash"] = hash;
            return new ContentModel(manifest.ToJsonString(), hash, Aronia.TestModel.TestModel.Model.Types, Aronia.TestModel.TestModel.Model.Sites);
        }
    }

    /// <summary>The last query the context ran, to ask for its plan: a count has no queryable to take it from.</summary>
    private sealed class Recording : DbCommandInterceptor
    {
        public (string Text, (string Name, object? Value)[] Parameters)? Last { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Last = (command.CommandText, [.. command.Parameters.Cast<DbParameter>().Select(p => (p.ParameterName, p.Value))]);
            return ValueTask.FromResult(result);
        }
    }

    private static async Task<string> ExplainAsync(DbContext db, (string Text, (string Name, object? Value)[] Parameters)? recorded)
    {
        await db.Database.OpenConnectionAsync(Ct);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + recorded!.Value.Text;
            foreach (var (name, value) in recorded.Value.Parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(3));
            }
            return string.Join("\n", lines);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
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
    }

    [Fact]
    public async Task Neither_the_app_nor_the_cms_stops_the_other_from_writing()
    {
        await using var host = await StartAsync();
        var first = await PublishAsync(host, Page("a", "A"));
        await using var db = await ShopAsync(host);

        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            db.Reviews.Add(new Review { Page = first, Rating = 1 });
            await db.SaveChangesAsync(Ct);
            Assert.Single(await Pages(db).ToListAsync(Ct));
            // The app holds its write transaction, and has read Aronia's file in it: the CMS still writes.
            await PublishAsync(host, Page("b", "B"), first).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            // A read transaction holds what it saw.
            Assert.Single(await Pages(db).ToListAsync(Ct));
            await transaction.CommitAsync(Ct);
        }
        Assert.Equal(2, await Pages(db).CountAsync(Ct));

        // And while the CMS holds the right to write its file, the app writes its own.
        await using var cms = new SqliteConnection($"Data Source={host.Path};Pooling=False");
        await cms.OpenAsync(Ct);
        await using (var held = cms.BeginTransaction(deferred: false))
        {
            db.Reviews.Add(new Review { Page = first, Rating = 2 });
            await db.SaveChangesAsync(Ct);
            Assert.Equal(2, await (from r in db.Reviews join d in Pages(db) on r.Page equals d.Id select r).CountAsync(Ct));
        }
    }

    [Fact]
    public async Task The_app_cant_write_aronias_tables()
    {
        await using var host = await StartAsync();
        await PublishAsync(host, Page("a", "A"));
        await using var db = await ShopAsync(host);
        Assert.Single(await Pages(db).ToListAsync(Ct));
        await db.Database.OpenConnectionAsync(Ct);
        var refused = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM aronia.published_documents", Ct));
        Assert.Contains("readonly", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("UPDATE aronia.users SET name = 'x'", Ct));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("CREATE TABLE aronia.mine (x)", Ct));
        await db.Database.CloseConnectionAsync();
    }

    [Fact]
    public async Task Pooled_connections_stay_attached_and_follow_the_host_that_uses_them()
    {
        await using var one = await StartAsync();
        await PublishAsync(one, Page("one", "One"));
        await using var two = await StartAsync();
        await PublishAsync(two, Page("two", "Two"));
        // The same app file, so the same pool, read through two hosts in turn.
        var app = $"Data Source={AppPath(one)}";
        var first = Options(one.Services, app);
        var second = Options(two.Services, app);
        for (var i = 0; i < 3; i++)
        {
            foreach (var (options, heading) in new[] { (first, "One"), (first, "One"), (second, "Two") })
            {
                await using var db = new ShopDb(options);
                Assert.Equal(heading, await Pages(db).Select(d => d.Field(p => p.Heading)).SingleAsync(Ct));
            }
        }
        // Synchronous opens too.
        using var sync = new ShopDb(first);
#pragma warning disable xUnit1051
        Assert.Equal("One", Pages(sync).Select(d => d.Field(p => p.Heading)).Single());
#pragma warning restore xUnit1051
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Many_contexts_read_and_write_at_once()
    {
        await using var host = await StartAsync();
        var first = await PublishAsync(host, Page("a", "A"));
        await (await ShopAsync(host)).DisposeAsync();
        var options = Options(host.Services, $"Data Source={AppPath(host)}");
        var tasks = Enumerable.Range(0, 24).Select(i => Task.Run(async () =>
        {
            await using var db = new ShopDb(options);
            db.Reviews.Add(new Review { Page = first, Rating = i });
            await db.SaveChangesAsync(Ct);
            Assert.True(await (from r in db.Reviews join d in Pages(db) on r.Page equals d.Id select r).CountAsync(Ct) > 0);
        }, Ct)).ToList();
        tasks.Add(PublishAsync(host, Page("b", "B"), first));
        await Task.WhenAll(tasks);
    }

    [DbContext(typeof(ShopDb))]
    [Microsoft.EntityFrameworkCore.Migrations.Migration("20270101000000_Reviews")]
    private sealed class Reviews : Microsoft.EntityFrameworkCore.Migrations.Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateTable("Reviews",
            table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false).Annotation("Sqlite:Autoincrement", true),
                Page = table.Column<string>(type: "TEXT", nullable: false),
                Rating = table.Column<int>(type: "INTEGER", nullable: false),
            },
            constraints: table => table.PrimaryKey("PK_Reviews", x => x.Id));
    }

    /// <summary>A host built and not started, so Aronia's file isn't there: what <c>dotnet ef</c> sees before the first start.</summary>
    private static Microsoft.AspNetCore.Builder.WebApplication Unstarted(string path)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions { EnvironmentName = "Development" });
        builder.AddAronia(cms => cms.UseSqlite(path).AddContentModel<Model.TestModel>().AddSite<Model.MainSite>().AddSite<Model.DocsSite>());
        return builder.Build();
    }

    [Fact]
    public async Task Before_aronias_file_exists_the_apps_database_works_and_published_content_says_why_not()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-ef-").FullName;
        try
        {
            var path = Path.Combine(folder, "aronia.db");
            var app = Path.Combine(folder, "shop.db");
            DbContextOptions<ShopDb> options;
            await using (var design = Unstarted(path))
            {
                options = Options(design.Services, $"Data Source={app}");
                await using var db = new ShopDb(options);
                Assert.DoesNotContain("published", db.Database.GenerateCreateScript(), StringComparison.OrdinalIgnoreCase);
                await db.Database.MigrateAsync(Ct);
                Assert.False(File.Exists(path));
                db.Reviews.Add(new Review { Page = Guid.NewGuid(), Rating = 1 });
                await db.SaveChangesAsync(Ct);
                Assert.Equal(1, await db.Reviews.CountAsync(Ct));
                var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Pages(db).ToListAsync(Ct));
                Assert.Contains(path, missing.Message, StringComparison.Ordinal);
                Assert.Contains("first start", missing.Message, StringComparison.Ordinal);
                Assert.False(File.Exists(path));
            }

            // The file appears (the host's first start), and the same app database, its pooled connections too, reads it.
            await using var host = await StartAsync(path);
            var first = await PublishAsync(host, Page("a", "A"));
            await using (var db = new ShopDb(Options(host.Services, $"Data Source={app}")))
            {
                Assert.Equal(first, (await Pages(db).SingleAsync(Ct)).Id.Id);
                await db.Database.MigrateAsync(Ct);
                Assert.Equal(1, await db.Reviews.CountAsync(Ct));
                // Nothing of Aronia's is in the app's file.
                Assert.Equal("0", await ScalarAsync(app, "SELECT count(*) FROM sqlite_schema WHERE name IN ('published_documents', 'entries')"));
                Assert.True(await db.Database.CanConnectAsync(Ct));
                Assert.True(await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().ExistsAsync(Ct));
                // Deleting the app's database leaves Aronia's.
                await db.Database.EnsureDeletedAsync(Ct);
                Assert.False(File.Exists(app));
                Assert.True(File.Exists(path));
                Assert.False(await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().ExistsAsync(Ct));
                await db.Database.MigrateAsync(Ct);
                Assert.True(File.Exists(app));
                Assert.Single(await Pages(db).ToListAsync(Ct));
            }
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Aronias_own_file_is_never_the_apps()
    {
        await using var host = await StartAsync();
        var folder = Path.GetDirectoryName(host.Path)!;
        var link = Path.Combine(folder, "link.db");
        var directory = Path.Combine(folder, "linked");
        var spellings = new List<string>
        {
            $"Data Source={host.Path}",
            $"Data Source={Path.GetRelativePath(Directory.GetCurrentDirectory(), host.Path)}",
            $"Data Source=file:{host.Path}",
            $"Data Source=file://{host.Path}?mode=rw",
            $"Data Source={Path.Combine(folder, ".", "..", Path.GetFileName(folder), "aronia.db")}",
        };
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(link, "aronia.db");
            Directory.CreateSymbolicLink(directory, folder);
            spellings.Add($"Data Source={link}");
            spellings.Add($"Data Source={Path.Combine(directory, "aronia.db")}");
        }
        foreach (var connection in spellings)
        {
            await using var db = new ShopDb(Options(host.Services, connection));
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Reviews.ToListAsync(Ct));
            Assert.Contains("Aronia's own file", refused.Message, StringComparison.Ordinal);
        }
        // A connection the app opened itself, too.
        await using var open = new SqliteConnection($"Data Source={host.Path};Pooling=False");
        await open.OpenAsync(Ct);
        await using var given = new ShopDb(Options(host.Services, o => o.UseSqlite(open, x => x.UseAronia(host.Services))));
        var own = await Assert.ThrowsAsync<InvalidOperationException>(() => Pages(given).ToListAsync(Ct));
        Assert.Contains("Aronia's own file", own.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("50%20 off?x=1#2")]
    [InlineData("æøå 'quoted'; mode=memory")]
    public async Task Awkward_paths_of_both_files_are_read(string name)
    {
        var folder = Directory.CreateTempSubdirectory("aronia-ef-").FullName;
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
            var path = Path.Combine(directory, name + ".db");
            await using var host = await StartAsync(path);
            await PublishAsync(host, Page("a", "A"));
            var app = Path.Combine(directory, name + " app.db");
            foreach (var source in new[] { app, Path.GetRelativePath(Directory.GetCurrentDirectory(), app) })
            {
                await using var db = new ShopDb(Options(host.Services, new SqliteConnectionStringBuilder { DataSource = source }.ToString()));
                await db.Database.EnsureCreatedAsync(Ct);
                Assert.Single(await Pages(db).ToListAsync(Ct));
                Assert.True(File.Exists(app));
            }
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Other_connection_strings_and_connections_are_read_or_refused_clearly()
    {
        await using var host = await StartAsync();
        await PublishAsync(host, Page("a", "A"));
        await (await ShopAsync(host)).DisposeAsync();
        var app = AppPath(host);

        foreach (var connection in new[] { "Data Source=:memory:", "Data Source=shared;Mode=Memory;Cache=Shared", $"Data Source={app};Mode=ReadOnly", $"Data Source={app};Cache=Shared" })
        {
            await using var db = new ShopDb(Options(host.Services, connection));
            Assert.Single(await Pages(db).ToListAsync(Ct));
        }

        AppDomain.CurrentDomain.SetData("DataDirectory", Path.GetDirectoryName(app));
        try
        {
            await using var db = new ShopDb(Options(host.Services, "Data Source=|DataDirectory|shop.db"));
            Assert.Empty(await db.Reviews.ToListAsync(Ct));
            Assert.Single(await Pages(db).ToListAsync(Ct));
        }
        finally
        {
            AppDomain.CurrentDomain.SetData("DataDirectory", null);
        }

        // A closed connection of the app's own is given a file: name before it opens.
        await using (var closed = new SqliteConnection($"Data Source={app}"))
        await using (var db = new ShopDb(Options(host.Services, o => o.UseSqlite(closed, x => x.UseAronia(host.Services)))))
        {
            Assert.Single(await Pages(db).ToListAsync(Ct));
        }

        // An open one opened with a file: name is attached to; one opened with a plain path can't be attached read-only.
        await using (var open = new SqliteConnection($"Data Source=file:{app};Pooling=False"))
        {
            await open.OpenAsync(Ct);
            await using var db = new ShopDb(Options(host.Services, o => o.UseSqlite(open, x => x.UseAronia(host.Services))));
            Assert.Single(await Pages(db).ToListAsync(Ct));
        }
        await using (var open = new SqliteConnection($"Data Source={app};Pooling=False"))
        {
            await open.OpenAsync(Ct);
            await using var db = new ShopDb(Options(host.Services, o => o.UseSqlite(open, x => x.UseAronia(host.Services))));
            Assert.Empty(await db.Reviews.ToListAsync(Ct));
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Pages(db).ToListAsync(Ct));
            Assert.Contains("already open", refused.Message, StringComparison.Ordinal);
        }

        // Someone else's writable attachment under the name is never used.
        await using (var open = new SqliteConnection($"Data Source=file:{app};Pooling=False"))
        {
            await open.OpenAsync(Ct);
            await using var attach = open.CreateCommand();
            attach.CommandText = $"ATTACH '{host.Path}' AS aronia";
            await attach.ExecuteNonQueryAsync(Ct);
            await using var db = new ShopDb(Options(host.Services, o => o.UseSqlite(open, x => x.UseAronia(host.Services))));
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Pages(db).ToListAsync(Ct));
            Assert.Contains("for writing", refused.Message, StringComparison.Ordinal);
        }
        SqliteConnection.ClearAllPools();
    }

    public sealed class Stamp
    {
        public int Id { get; set; }
        public Ref<Model.LandingPage> Page { get; set; } = null!;
        public DateTimeOffset At { get; set; }
        public DateTime Local { get; set; }
        public decimal Price { get; set; }
        public TimeOnly Time { get; set; }
        public Guid Uuid { get; set; }
        public DateOnly On { get; set; }
        public string Text { get; set; } = "";
        public bool Flag { get; set; }
        public int Number { get; set; }
        public List<DateTimeOffset> Times { get; set; } = [];
    }

    public sealed class StampDb(DbContextOptions<StampDb> options) : DbContext(options)
    {
        public DbSet<Stamp> Stamps => Set<Stamp>();
    }

    private static async Task<StampDb> StampsAsync(SqliteHost host)
    {
        var builder = new DbContextOptionsBuilder<StampDb>().UseSqlite($"Data Source={AppPath(host, "stamps.db")}", x => x.UseAronia(host.Services));
        builder.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        var db = new StampDb(builder.Options);
        await db.Database.EnsureCreatedAsync(Ct);
        return db;
    }

    private static async Task<Guid> PublishTypedAsync(SqliteHost host)
    {
        var fields = Page("full", "Full");
        fields["opensAt"] = "09:30:00.5";
        fields["eventStart"] = "2027-03-01T09:30:00Z";
        fields["price"] = "20";
        fields["featured"] = true;
        fields["readingMinutes"] = 7;
        return await PublishAsync(host, fields);
    }

    private static async Task RefusedAsync(string shape, Func<Task> run)
    {
        var refused = await Record.ExceptionAsync(run);
        Assert.True(refused is NotSupportedException, $"{shape}: {(refused is null ? "not refused" : refused.GetType().Name + " " + refused.Message)}");
        Assert.Contains("in memory", refused!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Content_values_never_meet_another_text_form_in_sql()
    {
        await using var host = await StartAsync();
        var page = await PublishTypedAsync(host);
        await using var db = await StampsAsync(host);
        var pages = Pages(db);
        var published = await pages.Select(d => d.PublishedAt).SingleAsync(Ct);
        var at = new DateTimeOffset(2027, 3, 1, 9, 30, 0, TimeSpan.Zero);
        db.Stamps.Add(new Stamp
        {
            Page = page, At = published, Local = published.UtcDateTime, Price = 20.0m, Time = new TimeOnly(9, 30, 0, 500), Uuid = page,
            On = new DateOnly(2027, 3, 1), Text = "Full", Flag = true, Number = 20, Times = [published],
        });
        await db.SaveChangesAsync(Ct);
        var stamps = db.Stamps;
        var values = new[] { at };

        var queries = new (string Shape, Func<IQueryable> Query)[]
        {
            ("== PublishedAt", () => from r in stamps from d in pages where r.At == d.PublishedAt select r.Id),
            ("!= PublishedAt", () => from r in stamps from d in pages where r.At != d.PublishedAt select r.Id),
            ("== field instant", () => from r in stamps from d in pages where r.At == d.Field(p => p.EventStart) select r.Id),
            ("DateTime column", () => from r in stamps from d in pages where r.Local == d.PublishedAt select r.Id),
            ("decimal", () => from r in stamps from d in pages where r.Price == d.Field(p => p.Price) select r.Id),
            ("int as decimal", () => from r in stamps from d in pages where r.Number == d.Field(p => p.Price) select r.Id),
            ("time", () => from r in stamps from d in pages where r.Time == d.Field(p => p.OpensAt) select r.Id),
            ("Guid as Ref", () => from r in stamps from d in pages where (Ref<Model.LandingPage>)r.Uuid == d.Id select r.Id),
            ("join", () => from r in stamps join d in pages on r.At equals d.PublishedAt select r.Id),
            ("composite join", () => from r in stamps join d in pages on new { r.Page, r.At } equals new { Page = d.Id, At = d.PublishedAt } select r.Id),
            ("in subquery", () => stamps.Where(r => pages.Select(d => d.PublishedAt).Contains(r.At))),
            ("in subquery, reversed", () => pages.Where(d => stamps.Select(r => r.At).Contains(d.PublishedAt)).Select(d => d.Id)),
            ("in columns", () => from r in stamps from d in pages where new[] { r.At, at }.Contains(d.PublishedAt) select r.Id),
            ("an inline table of columns", () => from r in stamps from d in pages where new[] { r.At, r.At }.Any(x => x == d.PublishedAt) select r.Id),
            ("in the app's JSON list", () => from r in stamps from d in pages where r.Times.Contains(d.PublishedAt) select r.Id),
            ("two content forms", () => pages.Where(d => d.PublishedAt == d.Field(p => p.EventStart)).Select(d => d.Id)),
            ("union", () => stamps.Select(r => r.At).Union(pages.Select(d => d.PublishedAt))),
            ("concat", () => pages.Select(d => d.PublishedAt).Concat(stamps.Select(r => r.At))),
            ("except", () => stamps.Select(r => r.Price).Except(pages.Select(d => d.Field(p => p.Price)))),
            ("intersect", () => stamps.Select(r => r.Time).Intersect(pages.Select(d => d.Field(p => p.OpensAt)!.Value))),
            ("coalesce", () => from r in stamps from d in pages select d.Field(p => p.EventStart) ?? r.At),
            ("conditional", () => from r in stamps from d in pages select r.Flag ? d.PublishedAt : r.At),
            ("through a subquery", () => from r in stamps from x in pages.Select(d => new { At = d.PublishedAt }).Distinct() where r.At == x.At select r.Id),
            ("through two", () => from r in stamps from x in pages.Select(d => d.PublishedAt).Distinct().Take(5).Distinct() where r.At == x select r.Id),
            ("cast to text", () => from r in stamps from d in pages where r.Text == d.PublishedAt.ToString() select r.Id),
            ("Guid text", () => from r in stamps from d in pages where r.Uuid.ToString() == d.Id.Id.ToString() select r.Id),
            ("instant text of the app's", () => from r in stamps from d in pages where r.At.ToString() == d.PublishedAt.ToString() select r.Id),
        };
        foreach (var (shape, query) in queries)
        {
            // Some shapes EF Core can't translate at all, which refuses them too.
            var refused = Record.Exception(() => query().ToQueryString());
            Assert.True(refused is NotSupportedException || refused is InvalidOperationException && shape is "Guid text",
                $"{shape}: {(refused is null ? "not refused" : refused.GetType().Name + " " + refused.Message)}");
            if (refused is NotSupportedException)
            {
                Assert.Contains("in memory", refused.Message, StringComparison.Ordinal);
            }
        }

        await RefusedAsync("update from a column", () => stamps.Join(pages, r => r.Page, d => d.Id, (r, d) => new { r, d })
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.r.At, x => x.d.PublishedAt), Ct));
        await RefusedAsync("update from a subquery", () => stamps.ExecuteUpdateAsync(s => s.SetProperty(r => r.Price, r => pages.Select(d => d.Field(p => p.Price)).First()), Ct));
        await RefusedAsync("update a Guid", () => stamps.Join(pages, r => r.Page, d => d.Id, (r, d) => new { r, d })
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.r.Page, x => (Ref<Model.LandingPage>)x.r.Uuid), Ct).ContinueWith(async t =>
            {
                await t;
                await stamps.Where(r => pages.Any(d => d.Id == (Ref<Model.LandingPage>)r.Uuid)).ExecuteDeleteAsync(Ct);
            }, Ct).Unwrap());
        await RefusedAsync("delete", () => stamps.Where(r => pages.Any(d => d.PublishedAt == r.At)).ExecuteDeleteAsync(Ct));
        Assert.Equal((published, 20m), await stamps.Select(r => new ValueTuple<DateTimeOffset, decimal>(r.At, r.Price)).SingleAsync(Ct));

        // Values of the app's code are written as the other side is; the same text in both is compared as before.
        Assert.Equal(1, await pages.CountAsync(d => d.PublishedAt == published && d.Field(p => p.EventStart) == at, Ct));
        Assert.Equal(1, await pages.CountAsync(d => values.Contains(d.Field(p => p.EventStart)!.Value), Ct));
        Assert.Equal(1, await stamps.CountAsync(r => r.At == published && r.Price == 20m && r.Uuid == page, Ct));
        Assert.Equal(1, await (from r in stamps join d in pages on r.Page equals d.Id
                               where r.Text == d.Field(p => p.Heading) && r.Flag == d.Field(p => p.Featured) && r.On == d.Field(p => p.PublishedOn)
                                   && r.Number != d.Field(p => p.ReadingMinutes)
                               select r).CountAsync(Ct));
        Assert.Equal(1, await stamps.CountAsync(r => pages.Select(d => d.Id).Contains(r.Page), Ct));
        Assert.Single(await stamps.Select(r => r.Page).Union(pages.Select(d => d.Id)).ToListAsync(Ct));
        Assert.Equal(1, await stamps.Join(pages, r => r.Page, d => d.Id, (r, d) => new { r, d })
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.r.Text, x => x.d.Field(p => p.Heading)).SetProperty(x => x.r.At, at), Ct));
        Assert.Equal(1, await stamps.CountAsync(r => r.At == at, Ct));
        // Reading both and comparing in memory.
        var both = await (from r in stamps join d in pages on r.Page equals d.Id select new { r.Price, Stored = d.Field(p => p.Price), d.PublishedAt }).SingleAsync(Ct);
        Assert.Equal((20m, 20m, published), (both.Price, both.Stored, both.PublishedAt));
    }

    [Fact]
    public async Task Stored_decimals_take_no_arithmetic()
    {
        await using var host = await StartAsync();
        await PublishTypedAsync(host);
        await using var db = await StampsAsync(host);
        var pages = Pages(db);
        var queries = new (string Shape, Func<IQueryable> Query)[]
        {
            ("times", () => pages.Select(d => d.Field(p => p.Price) * 3)),
            ("plus", () => pages.Where(d => d.Field(p => p.Price) + 1m == 21m)),
            ("minus", () => pages.Where(d => d.Field(p => p.Price) - d.Field(p => p.Price) == 0m)),
            ("divided", () => pages.Select(d => d.Field(p => p.Price) / 3)),
            ("modulo", () => pages.Where(d => d.Field(p => p.Price) % 3 == 2m)),
            ("negated", () => pages.Select(d => -d.Field(p => p.Price))),
            ("max", () => pages.Where(d => Math.Max(d.Field(p => p.Price), 1m) == 20m)),
            ("min", () => pages.Where(d => Math.Min(d.Field(p => p.Price), 1m) == 1m)),
            ("abs", () => pages.Where(d => Math.Abs(d.Field(p => p.Price)) == 20m)),
            ("round", () => pages.Where(d => Math.Round(d.Field(p => p.Price)) == 20m)),
            ("double", () => pages.Where(d => (double)d.Field(p => p.Price) == 20.0)),
            ("text", () => pages.Where(d => d.Field(p => p.Price).ToString() == "20")),
            ("through a subquery", () => pages.Select(d => d.Field(p => p.Price)).Distinct().Where(x => x * 2 == 40m)),
            ("coalesced", () => pages.Where(d => (d.Field(p => (decimal?)p.Price) ?? 0m) * 2 == 40m)),
        };
        foreach (var (shape, query) in queries)
        {
            // What SQLite's provider doesn't translate at all (Math.Abs and Round of a decimal) is refused by EF Core itself.
            var refused = Record.Exception(() => query().ToQueryString());
            Assert.True(refused is NotSupportedException || refused is InvalidOperationException && shape is "abs" or "round",
                $"{shape}: {(refused is null ? "not refused" : refused.GetType().Name + " " + refused.Message)}");
        }
        Assert.Equal(20m, await pages.Select(d => d.Field(p => p.Price)).SingleAsync(Ct));
        Assert.Equal(1, await pages.CountAsync(d => d.Field(p => p.Price) == 20m && d.Field(p => (decimal?)p.Price) != null, Ct));
        Assert.Single(await pages.Select(d => d.Field(p => p.Price)).Distinct().ToListAsync(Ct));
        Assert.Equal(1, await pages.GroupBy(d => d.Field(p => p.Price)).Select(g => g.Count()).SingleAsync(Ct));
    }

    [Fact]
    public async Task Nulls_of_anything_computed_from_content_sort_as_on_postgres()
    {
        await using var host = await StartAsync();
        var full = Page("full", "Full");
        full["rating"] = 3;
        full["featured"] = true;
        var first = await PublishAsync(host, full);
        var second = await PublishAsync(host, Page("empty", "Empty"), first);
        await using var db = await StampsAsync(host);
        var pages = Pages(db);
        db.Stamps.AddRange(new Stamp { Page = first, Number = 1 }, new Stamp { Page = Guid.NewGuid(), Number = 2 });
        await db.SaveChangesAsync(Ct);
        var stamps = db.Stamps;

        // Ascending puts the null last, descending first: the second page has no minutes, the second stamp no page.
        async Task Same<T>(string shape, IQueryable<T> query, params T[] expected) =>
            Assert.True(expected.SequenceEqual(await query.ToListAsync(Ct)), shape + ": " + query.ToQueryString());

        await Same("coalesce", pages.OrderBy(d => d.Field(p => p.Rating) ?? null).Select(d => d.Id), (Ref<Model.LandingPage>)first, second);
        await Same("conditional", pages.OrderBy(d => d.Field(p => p.Featured) == true ? d.Field(p => p.Rating) : null).Select(d => d.Id),
            (Ref<Model.LandingPage>)first, second);
        await Same("arithmetic", pages.OrderBy(d => d.Field(p => p.Rating) * 2).Select(d => d.Id), (Ref<Model.LandingPage>)first, second);
        await Same("arithmetic descending", pages.OrderByDescending(d => d.Field(p => p.Rating) + 1).Select(d => d.Id), (Ref<Model.LandingPage>)second, first);
        await Same("max of a group", pages.GroupBy(d => d.Id).OrderBy(g => g.Max(d => d.Field(p => p.Rating))).Select(g => g.Key),
            (Ref<Model.LandingPage>)first, second);
        await Same("subquery column", pages.Select(d => new { d.Id, M = d.Field(p => p.Rating) * 1 }).Distinct().OrderBy(x => x.M).Select(x => x.Id),
            (Ref<Model.LandingPage>)first, second);
        await Same("published after a left join",
            from r in stamps join d in pages on r.Page equals d.Id into g from d in g.DefaultIfEmpty() orderby (DateTimeOffset?)d.PublishedAt select r.Number, 1, 2);
        await Same("published after a left join, descending",
            from r in stamps join d in pages on r.Page equals d.Id into g from d in g.DefaultIfEmpty() orderby (DateTimeOffset?)d.PublishedAt descending select r.Number, 2, 1);
        await Same("id after a left join", from r in stamps join d in pages on r.Page equals d.Id into g from d in g.DefaultIfEmpty() orderby d.Id select r.Number, 1, 2);
        await Same("union, content first",
            pages.Select(d => d.Field(p => p.Rating)).Union(stamps.Select(r => (double?)r.Number)).OrderBy(x => x), 1, 2, 3, null);
        await Same("union, app first",
            stamps.Select(r => (double?)r.Number).Union(pages.Select(d => d.Field(p => p.Rating))).OrderBy(x => x), 1, 2, 3, null);
    }

    [Fact]
    public async Task A_stopped_host_leaves_its_file_whole_though_the_apps_connections_stay_attached()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-ef-").FullName;
        try
        {
            var path = Path.Combine(folder, "aronia.db");
            var app = $"Data Source={Path.Combine(folder, "shop.db")}";
            await using (var host = await StartAsync(path))
            {
                await using var db = new ShopDb(Options(host.Services, app));
                await db.Database.EnsureCreatedAsync(Ct);
                await PublishAsync(host, Page("a", "A"));
                Assert.Single(await Pages(db).ToListAsync(Ct));
            }
            var copy = Path.Combine(folder, "copy.db");
            File.Copy(path, copy);
            Assert.Equal("1", await ScalarAsync(copy, "SELECT count(*) FROM published_documents WHERE type = 'landingPage'"));
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_replaced_file_is_read_by_the_next_hosts_contexts()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-ef-").FullName;
        try
        {
            var path = Path.Combine(folder, "aronia.db");
            var other = Path.Combine(folder, "other.db");
            var app = $"Data Source={Path.Combine(folder, "shop.db")}";
            await using (var host = await StartAsync(other))
            {
                await PublishAsync(host, Page("two", "Two"));
            }
            await using (var host = await StartAsync(path))
            {
                await PublishAsync(host, Page("one", "One"));
                await using var db = new ShopDb(Options(host.Services, app));
                Assert.Equal("One", await Pages(db).Select(d => d.Field(p => p.Heading)).SingleAsync(Ct));
            }
            foreach (var file in new[] { path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
            File.Move(other, path, overwrite: true);
            await using (var host = await StartAsync(path))
            {
                await using var db = new ShopDb(Options(host.Services, app));
                Assert.Equal("Two", await Pages(db).Select(d => d.Field(p => p.Heading)).SingleAsync(Ct));
            }
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class Renaming : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            var options = new SqliteConnectionStringBuilder(connection.ConnectionString);
            options.DataSource = options.DataSource.Replace("file://", "", StringComparison.Ordinal);
            connection.ConnectionString = options.ToString();
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task What_the_app_replaces_is_refused_with_a_message_that_says_so()
    {
        await using var host = await StartAsync();
        await PublishAsync(host, Page("a", "A"));
        await (await ShopAsync(host)).DisposeAsync();
        var app = $"Data Source={AppPath(host)}";

        await using (var db = new ShopDb(Options(host.Services, o => o.UseSqlite(app, x => x.UseAronia(host.Services)).AddInterceptors(new Renaming()))))
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Pages(db).ToListAsync(Ct));
            Assert.Contains("already open", refused.Message, StringComparison.Ordinal);
            Assert.Contains("changed its connection string", refused.Message, StringComparison.Ordinal);
        }

#pragma warning disable EF1001
        await using (var db = new ShopDb(Options(host.Services, o => o.UseSqlite(app, x => x.UseAronia(host.Services))
            .ReplaceService<Microsoft.EntityFrameworkCore.Query.IQuerySqlGeneratorFactory, Microsoft.EntityFrameworkCore.Sqlite.Query.Internal.SqliteQuerySqlGeneratorFactory>())))
#pragma warning restore EF1001
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Pages(db).Select(d => d.Field(p => p.Heading)).ToListAsync(Ct));
            Assert.Contains("IQuerySqlGeneratorFactory", refused.Message, StringComparison.Ordinal);
        }
        SqliteConnection.ClearAllPools();
    }

    private sealed class Reading(DbContextOptions<Reading> options) : DbContext(options);

    [Fact]
    public async Task A_provider_that_isnt_the_hosts_storage_is_refused()
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        builder.AddAronia(cms => cms.UsePostgres("Host=localhost").AddContentModel<Model.TestModel>().AddSite<Model.MainSite>().AddSite<Model.DocsSite>());
        await using var app = builder.Build();
        var refused = Assert.Throws<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<Reading>().UseSqlite("Data Source=x.db", x => x.UseAronia(app.Services)));
        Assert.Contains("UseNpgsql", refused.Message, StringComparison.Ordinal);
    }
}
