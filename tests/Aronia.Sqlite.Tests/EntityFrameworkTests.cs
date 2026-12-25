using System.Data.Common;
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
public sealed class EntityFrameworkTests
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

    private static DbContextOptions<ShopDb> Options(IServiceProvider services, Action<DbContextOptionsBuilder<ShopDb>> configure)
    {
        var builder = new DbContextOptionsBuilder<ShopDb>();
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
                       json_object('fields', json_object('heading', 'Seeded', 'summary', 's' || i, 'readingMinutes', i % 600, 'eventStart', '2027-01-01T00:00:00Z')),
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
