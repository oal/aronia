using System.Globalization;
using Aronia.Content;
using Aronia.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Model = Aronia.TestModel;
#pragma warning disable EF1001 // Services the app replaces.
using Microsoft.EntityFrameworkCore.Sqlite.Query.Internal;

namespace Aronia.Sqlite.Tests;

/// <summary>What the bridge's refusals reach, and what they leave alone.</summary>
public sealed partial class EntityFrameworkTests
{
    public sealed class Order
    {
        public int Id { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    public sealed class Line
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
        public DateTimeOffset At { get; set; }
        public decimal Price { get; set; }
        public List<Remark> Remarks { get; set; } = [];
    }

    public sealed class Remark
    {
        public int Id { get; set; }
        public int LineId { get; set; }
        public DateTimeOffset At { get; set; }
    }

    /// <summary>An app's own values behind converters of its own.</summary>
    public sealed class Odd
    {
        public int Id { get; set; }
        public Ref<Model.LandingPage> Page { get; set; } = null!;
        public Guid Key { get; set; }
        public DateTime When { get; set; }
        public decimal Cents { get; set; }
        public DateTimeOffset AsContent { get; set; }
    }

    public sealed class Box
    {
        public int Id { get; set; }
        public Held One { get; set; } = new();
        public List<Held> Many { get; set; } = [];
    }

    public sealed class Held
    {
        public Ref<Model.LandingPage> Page { get; set; } = null!;
    }

    /// <summary>The app's own values behind converters that change bool, DateOnly and string forms.</summary>
    public sealed class Converted
    {
        public int Id { get; set; }
        public Ref<Model.LandingPage> Page { get; set; } = null!;
        public bool Flag { get; set; }
        public DateOnly On { get; set; }
        public string Label { get; set; } = "";
    }

    public sealed class GuardDb(DbContextOptions<GuardDb> options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();
        public DbSet<Odd> Odds => Set<Odd>();
        public DbSet<Box> Boxes => Set<Box>();
        public DbSet<Converted> Converteds => Set<Converted>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Odd>(e =>
            {
                e.Property(o => o.Key).HasConversion<string>();
                e.Property(o => o.When).HasConversion(v => v.ToString("O", CultureInfo.InvariantCulture),
                    s => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
                // Takes five and nothing else, as a converter over a closed set of values does.
                e.Property(o => o.Cents).HasConversion(v => Five(v), s => 5m);
                e.Property(o => o.AsContent).HasConversion(v => v.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture),
                    s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture));
            });
            modelBuilder.Entity<Box>(e =>
            {
                e.OwnsOne(b => b.One, o => o.ToJson());
                e.OwnsMany(b => b.Many, o => o.ToJson());
            });
            modelBuilder.Entity<Converted>(e =>
            {
                e.Property(c => c.Flag).HasConversion(v => v ? "Y" : "N", s => s == "Y");
                e.Property(c => c.On).HasConversion(v => v.DayNumber, s => DateOnly.FromDayNumber(s));
                e.Property(c => c.Label).HasConversion(v => v.ToUpperInvariant(), s => s);
            });
        }

        private static string Five(decimal value) => value == 5m ? "five" : throw new ArgumentOutOfRangeException(nameof(value), "Only five.");
    }

    private static DbContextOptions<GuardDb> GuardOptions(SqliteHost host, Action<DbContextOptionsBuilder<GuardDb>>? more = null,
        Action<Microsoft.EntityFrameworkCore.Infrastructure.SqliteDbContextOptionsBuilder>? sqlite = null)
    {
        var builder = new DbContextOptionsBuilder<GuardDb>().UseSqlite($"Data Source={AppPath(host, "guard.db")}", x => { x.UseAronia(host.Services); sqlite?.Invoke(x); });
        builder.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning, CoreEventId.RowLimitingOperationWithoutOrderByWarning,
            CoreEventId.FirstWithoutOrderByAndFilterWarning));
        more?.Invoke(builder);
        return builder.Options;
    }

    private static async Task<GuardDb> GuardAsync(SqliteHost host)
    {
        var db = new GuardDb(GuardOptions(host));
        await db.Database.EnsureCreatedAsync(Ct);
        return db;
    }

    [Fact]
    public async Task Every_statement_of_a_query_is_checked_the_split_ones_too()
    {
        await using var host = await StartAsync();
        await PublishTypedAsync(host);
        await using var db = await GuardAsync(host);
        var pages = Pages(db);
        var at = await pages.Select(d => d.PublishedAt).SingleAsync(Ct);
        db.Orders.Add(new Order { Lines = [new Line { At = at, Price = 20m, Remarks = [new Remark { At = at }] }] });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var orders = db.Orders;

        var queries = new (string Shape, Func<IQueryable> Query)[]
        {
            ("filtered include", () => orders.Include(o => o.Lines.Where(l => pages.Any(d => d.PublishedAt == l.At)))),
            ("filtered include, ordered decimal", () => orders.Include(o => o.Lines.Where(l => pages.Any(d => d.Field(p => p.Price) > 100m)))),
            ("filtered include, app decimal", () => orders.Include(o => o.Lines.Where(l => pages.Any(d => d.Field(p => p.Price) == l.Price)))),
            ("then include", () => orders.Include(o => o.Lines).ThenInclude(l => l.Remarks.Where(r => pages.Any(d => d.PublishedAt == r.At)))),
            ("two includes down", () => orders.Include(o => o.Lines.Where(l => l.Id > 0)).ThenInclude(l => l.Remarks.Where(r => pages.Any(d => d.PublishedAt != r.At)))),
            ("projected list", () => orders.Select(o => new { o.Id, X = o.Lines.Select(l => pages.Select(d => d.Field(p => p.Price) * 3).First()).ToList() })),
            ("projected list of lists", () => orders.Select(o => new
            {
                o.Id,
                X = o.Lines.Select(l => new { Y = l.Remarks.Where(r => pages.Any(d => d.PublishedAt == r.At)).ToList() }).ToList(),
            })),
            ("projected ids", () => orders.Select(o => new { o.Id, X = o.Lines.Where(l => pages.Any(d => d.PublishedAt == l.At)).Select(l => l.Id).ToList() })),
        };
        foreach (var (shape, query) in queries)
        {
            foreach (var split in new[] { false, true })
            {
                var refused = Record.Exception(() => Split(query(), split).ToQueryString());
                Assert.True(refused is NotSupportedException, $"{shape}, split {split}: {(refused is null ? "not refused" : refused.GetType().Name + " " + refused.Message)}");
            }
        }

        // The same from the context's own setting.
        await using var splitting = new GuardDb(GuardOptions(host, sqlite: x => x.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
        var theirs = Pages(splitting);
        await Assert.ThrowsAsync<NotSupportedException>(() => splitting.Orders.Include(o => o.Lines.Where(l => theirs.Any(d => d.PublishedAt == l.At))).ToListAsync(Ct));

        // And split queries that compare as stored still answer.
        var read = await orders.Include(o => o.Lines.Where(l => pages.Any(d => d.PublishedAt == at))).ThenInclude(l => l.Remarks).AsSplitQuery().AsNoTracking().SingleAsync(Ct);
        Assert.Single(Assert.Single(read.Lines).Remarks);
        var projected = await orders.Select(o => new { o.Id, H = o.Lines.Select(l => pages.Select(d => d.Field(p => p.Price)).First()).ToList() }).AsSplitQuery().SingleAsync(Ct);
        Assert.Equal([20m], projected.H);

        await RefusedAsync("update with arithmetic", () => db.Set<Line>().ExecuteUpdateAsync(s => s.SetProperty(l => l.Price, l => pages.Select(d => d.Field(p => p.Price) * 3).First()), Ct));
    }

    private static IQueryable Split(IQueryable query, bool split)
    {
        var method = typeof(RelationalQueryableExtensions).GetMethod(split ? nameof(RelationalQueryableExtensions.AsSplitQuery) : nameof(RelationalQueryableExtensions.AsSingleQuery))!;
        return (IQueryable)method.MakeGenericMethod(query.ElementType).Invoke(null, [query])!;
    }

    [Fact]
    public async Task Queries_that_read_no_content_behave_as_in_plain_ef_core()
    {
        await using var host = await StartAsync();
        await PublishAsync(host, Page("a", "A"));
        await using var db = await GuardAsync(host);
        var key = new Guid("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        var when = new DateTime(2027, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        db.Odds.Add(new Odd { Page = Guid.NewGuid(), Key = key, When = when, Cents = 5m, AsContent = new DateTimeOffset(when) });
        await db.SaveChangesAsync(Ct);
        var odds = db.Odds;

        Assert.Equal(1, await odds.CountAsync(o => o.Key.ToString().StartsWith("0a1b"), Ct));
        Assert.Equal(1, await odds.CountAsync(o => "k-" + o.Key.ToString() != "k-", Ct));
        Assert.Equal(1, await odds.CountAsync(o => o.When.Year == 2027, Ct));
        Assert.Equal(1, await odds.CountAsync(o => o.Cents == 5m, Ct));
        Assert.Equal(1, await odds.CountAsync(o => o.AsContent != default, Ct));
        Assert.Equal(1, await odds.Where(o => o.Cents == 5m).ExecuteUpdateAsync(s => s.SetProperty(o => o.Cents, 5m), Ct));
    }

    [Fact]
    public async Task Content_is_known_by_where_a_value_comes_from()
    {
        await using var host = await StartAsync();
        var page = await PublishTypedAsync(host);
        await using var db = await GuardAsync(host);
        var pages = Pages(db);
        var published = await pages.Select(d => d.PublishedAt).SingleAsync(Ct);
        var key = new Guid("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        db.Odds.Add(new Odd { Page = page, Key = key, When = published.UtcDateTime, Cents = 5m, AsContent = published });
        await db.SaveChangesAsync(Ct);
        var odds = db.Odds;

        // The app's columns in a query that reads content too: theirs, whatever they are written as.
        var mixed = from o in odds join d in pages on o.Page equals d.Id select new { o, d };
        Assert.Equal(1, await mixed.CountAsync(x => x.o.Key.ToString().StartsWith("0a1b"), Ct));
        Assert.Equal(1, await mixed.CountAsync(x => x.o.When.Year == 2027 || x.o.When.Year != 2027, Ct));
        Assert.Equal(1, await mixed.CountAsync(x => x.o.Cents == 5m, Ct));
        Assert.Equal(1, await mixed.CountAsync(x => x.o.AsContent != default, Ct));
        Assert.Equal(1, await mixed.CountAsync(x => odds.Select(o => o.AsContent).Union(odds.Select(o => o.AsContent)).Any(a => a == x.o.AsContent), Ct));
        // A converter that writes Aronia's form compares.
        Assert.Equal(1, await mixed.CountAsync(x => x.o.AsContent == x.d.PublishedAt, Ct));

        // Another form, whatever the converter makes of the check's own values.
        var refused = new (string Shape, Func<IQueryable> Query)[]
        {
            ("a converter that takes few values", () => mixed.Where(x => x.o.Cents == x.d.Field(p => p.Price))),
            ("content through a subquery", () => mixed.Where(x => pages.Select(d => d.Field(p => p.Price)).Distinct().Any(a => a == x.o.Cents))),
            ("content in a union with the app's", () => odds.Select(o => o.Cents).Union(pages.Select(d => d.Field(p => p.Price)))),
            ("content number as a decimal", () => mixed.Where(x => (decimal)x.d.Field(p => p.ReadingMinutes) == 7m)),
        };
        foreach (var (shape, query) in refused)
        {
            var thrown = Record.Exception(() => query().ToQueryString());
            Assert.True(thrown is NotSupportedException, $"{shape}: {(thrown is null ? "not refused" : thrown.GetType().Name + " " + thrown.Message)}");
        }
    }

    [Fact]
    public async Task A_choice_of_the_apps_values_in_two_forms_of_id_meets_no_content()
    {
        await using var host = await StartAsync();
        var page = await PublishAsync(host, Page("a", "A"));
        await using var db = await StampsAsync(host);
        var pages = Pages(db);
        var stamps = db.Stamps;

        // The reference is lowercase as content's id; EF Core writes the Guid in uppercase.
        var refused = new (string Shape, Func<IQueryable> Query)[]
        {
            ("conditional", () => stamps.Where(o => pages.Any(d => d.Id == (o.Id > 0 ? (Ref<Model.LandingPage>)o.Uuid : o.Page)))),
            ("union", () => stamps.Select(o => o.Page).Union(stamps.Select(o => (Ref<Model.LandingPage>)o.Uuid)).Where(r => pages.Any(d => d.Id == r))),
            ("set on a reference", () => stamps.Where(o => pages.Any(d => d.Id == (Ref<Model.LandingPage>)o.Uuid))),
        };
        foreach (var (shape, query) in refused)
        {
            var thrown = Record.Exception(() => query().ToQueryString());
            Assert.True(thrown is NotSupportedException, $"{shape}: {(thrown is null ? "not refused" : thrown.GetType().Name + " " + thrown.Message)}");
        }
        await RefusedAsync("set", () => stamps.Where(o => pages.Any(d => d.Id == o.Page))
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Page, o => (Ref<Model.LandingPage>)o.Uuid), Ct));
    }

    [Fact]
    public async Task A_reference_in_a_json_column_compares_with_contents_id()
    {
        await using var host = await StartAsync();
        var page = await PublishAsync(host, Page("a", "A"));
        await using var db = await GuardAsync(host);
        var pages = Pages(db);
        db.Boxes.Add(new Box { One = new Held { Page = page }, Many = [new Held { Page = page }] });
        await db.SaveChangesAsync(Ct);
        var boxes = db.Boxes;

        Assert.Equal(1, await boxes.CountAsync(b => pages.Any(d => d.Id == b.One.Page), Ct));
        Assert.Equal("A", await (from b in boxes join d in pages on b.One.Page equals d.Id select d.Field(p => p.Heading)).SingleAsync(Ct));
        Assert.Equal(1, await boxes.CountAsync(b => pages.Select(d => d.Id).Contains(b.One.Page), Ct));
        Assert.Equal(1, await boxes.CountAsync(b => b.Many.Any(m => pages.Any(d => d.Id == m.Page)), Ct));
    }

    [Fact]
    public async Task Each_host_holds_the_apps_file_against_its_own()
    {
        await using var one = await StartAsync();
        await PublishAsync(one, Page("one", "One"));
        await using var two = await StartAsync();
        await PublishAsync(two, Page("two", "Two"));
        // The second host's own file as an app's: the first host's context takes it, the second's doesn't.
        var app = $"Data Source={two.Path}";
        await using (var db = new ShopDb(Options(one.Services, app)))
        {
            Assert.Equal("One", await Pages(db).Select(d => d.Field(p => p.Heading)).SingleAsync(Ct));
        }
        await using (var db = new ShopDb(Options(two.Services, app)))
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Pages(db).ToListAsync(Ct));
            Assert.Contains("own file", refused.Message, StringComparison.Ordinal);
        }
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_reader_over_content_outlives_another_hosts_start()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-ef-").FullName;
        try
        {
            var path = Path.Combine(folder, "aronia.db");
            var app = $"Data Source={Path.Combine(folder, "shop.db")}";
            var first = await StartAsync(path);
            var page = await PublishAsync(first, Page("a", "A"));
            await PublishAsync(first, Page("b", "B"), page);
            await using var db = new ShopDb(Options(first.Services, app));
            await db.Database.EnsureCreatedAsync(Ct);
            await db.Database.OpenConnectionAsync(Ct);
            var read = 0;
            SqliteHost? again = null;
            await using (var other = await StartAsync())
            {
                await foreach (var _ in Pages(db).AsAsyncEnumerable().WithCancellation(Ct))
                {
                    // Another database's host: nothing of this file changed.
                    Assert.Equal(2, await Pages(db).CountAsync(Ct));
                    if (read++ == 0)
                    {
                        // The same file's next host: what is attached is in use, so it stays for now.
                        await first.DisposeAsync();
                        again = await StartAsync(path);
                        Assert.Equal(2, await Pages(db).CountAsync(Ct));
                    }
                }
            }
            Assert.Equal(2, read);
            Assert.Equal(2, await Pages(db).CountAsync(Ct));
            await db.Database.CloseConnectionAsync();
            await again!.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_link_pointed_at_another_file_is_read_by_the_next_hosts_contexts()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-ef-").FullName;
        try
        {
            var link = Path.Combine(folder, "aronia.db");
            var (one, two) = (Path.Combine(folder, "one.db"), Path.Combine(folder, "two.db"));
            var app = $"Data Source={Path.Combine(folder, "shop.db")}";
            await using (var host = await StartAsync(two))
            {
                await PublishAsync(host, Page("two", "Two"));
            }
            await using (var host = await StartAsync(one))
            {
                await PublishAsync(host, Page("one", "One"));
            }
            foreach (var (file, heading) in new[] { (one, "One"), (two, "Two"), (one, "One") })
            {
                File.Delete(link);
                File.CreateSymbolicLink(link, file);
                await using var host = await StartAsync(link);
                await using var db = new ShopDb(Options(host.Services, app));
                await db.Database.EnsureCreatedAsync(Ct);
                Assert.Equal(heading, await Pages(db).Select(d => d.Field(p => p.Heading)).SingleAsync(Ct));
            }
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_replaced_query_service_is_refused_whatever_the_query_reads()
    {
        await using var host = await StartAsync();
        await PublishAsync(host, Page("a", "A"));
        await (await GuardAsync(host)).DisposeAsync();

        await using (var db = new GuardDb(GuardOptions(host, o => o.ReplaceService<IQuerySqlGeneratorFactory, SqliteQuerySqlGeneratorFactory>())))
        {
            var refused = Assert.Throws<InvalidOperationException>(() => Pages(db).OrderBy(d => d.PublishedAt).ToQueryString());
            Assert.Contains("IQuerySqlGeneratorFactory", refused.Message, StringComparison.Ordinal);
        }
        await using (var db = new GuardDb(GuardOptions(host, o => o.ReplaceService<IQueryTranslationPostprocessorFactory, SqliteQueryTranslationPostprocessorFactory>())))
        {
            var refused = Assert.Throws<InvalidOperationException>(() => Pages(db).Where(d => d.PublishedAt == DateTimeOffset.MinValue).ToQueryString());
            Assert.Contains("IQueryTranslationPostprocessorFactory", refused.Message, StringComparison.Ordinal);
        }
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_list_compared_with_content_and_the_apps_columns_is_refused_and_a_negated_delete_too()
    {
        await using var host = await StartAsync();
        await PublishTypedAsync(host);
        await using var db = await GuardAsync(host);
        var pages = Pages(db);
        var published = await pages.Select(d => d.PublishedAt).SingleAsync(Ct);
        db.Orders.Add(new Order { Lines = [new Line { At = published, Price = 20m, Remarks = [new Remark { At = published }] }] });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var orders = db.Orders;
        var ats = new[] { published };

        var refused = new (string Shape, Func<IQueryable> Query)[]
        {
            ("any, both", () => from o in orders from l in o.Lines from r in l.Remarks from d in pages where ats.Any(v => v == r.At && v == d.PublishedAt) select r.Id),
            ("where contains, both", () => from o in orders from l in o.Lines from r in l.Remarks from d in pages where ats.Where(v => v == r.At).Contains(d.PublishedAt) select r.Id),
        };
        foreach (var (shape, query) in refused)
        {
            var thrown = Record.Exception(() => query().ToQueryString());
            Assert.True(thrown is NotSupportedException, $"{shape}: {(thrown is null ? "not refused" : thrown.GetType().Name + " " + thrown.Message)}");
        }
        await RefusedAsync("negated delete", () => db.Set<Remark>()
            .Where(r => pages.Any(d => !ats.Any(v => v == r.At && v == d.PublishedAt)))
            .ExecuteDeleteAsync(Ct));
        Assert.Equal(1, await db.Set<Remark>().CountAsync(Ct));

        // Each side alone is still compared in its own form.
        Assert.Equal(1, await (from o in orders from l in o.Lines from r in l.Remarks from d in pages
                               where ats.Any(v => v == r.At) && ats.Any(v => v == d.PublishedAt) select r.Id).CountAsync(Ct));
    }

    [Fact]
    public async Task Converters_on_bool_DateOnly_and_string_columns_are_refused_against_content()
    {
        await using var host = await StartAsync();
        var page = await PublishTypedAsync(host);
        await using var db = await GuardAsync(host);
        db.Converteds.Add(new Converted { Page = page, Flag = true, On = new DateOnly(2027, 3, 1), Label = "FULL" });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var pages = Pages(db);
        var mixed = from c in db.Converteds from d in pages select new { c, d };

        var shapes = new (string Shape, Func<IQueryable> Query)[]
        {
            ("bool", () => mixed.Where(x => x.c.Flag == x.d.Field(p => p.Featured))),
            ("DateOnly", () => mixed.Where(x => x.c.On == x.d.Field(p => p.PublishedOn))),
            ("string", () => mixed.Where(x => x.c.Label == x.d.Field(p => p.Heading))),
        };
        foreach (var (shape, query) in shapes)
        {
            var thrown = Record.Exception(() => query().ToQueryString());
            Assert.True(thrown is NotSupportedException, $"{shape}: {(thrown is null ? "not refused" : thrown.GetType().Name + " " + thrown.Message)}");
            Assert.Contains("in memory", thrown!.Message, StringComparison.Ordinal);
        }
        // The app's own rows without content are left alone.
        Assert.Equal(1, await db.Converteds.CountAsync(c => c.Flag, Ct));
    }

    [Fact]
    public async Task Arithmetic_on_the_apps_decimals_over_a_field_stays_in_ef_cores_form()
    {
        await using var host = await StartAsync();
        await PublishTypedAsync(host);
        await using var db = await GuardAsync(host);
        db.Orders.Add(new Order { Lines = [new Line { Price = 20m }] });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var pages = Pages(db);
        var lineId = await db.Set<Line>().Select(l => l.Id).SingleAsync(Ct);
        var lines = from o in db.Orders from l in o.Lines from d in pages select new { l, d };

        Assert.Equal(lineId, await (from o in db.Orders from l in o.Lines from d in pages
                                    where l.Price * d.Field(p => p.ReadingMinutes) == 140m select l.Id).SingleAsync(Ct));
        Assert.Equal(1, await (from o in db.Orders from l in o.Lines from d in pages
                                where l.Price * d.Field(p => p.ReadingMinutes) > 100m select l.Id).CountAsync(Ct));
        Assert.Equal([140m], await lines.Select(x => x.d.Field(p => p.ReadingMinutes) > 0 ? x.l.Price * x.d.Field(p => p.ReadingMinutes) : 0m).ToListAsync(Ct));
        Assert.Equal([140m], await lines.Select(x => (decimal?)(x.l.Price * x.d.Field(p => p.ReadingMinutes)) ?? 0m).ToListAsync(Ct));
        Assert.Equal(140m, await lines.Select(x => x.l.Price * x.d.Field(p => p.ReadingMinutes)).SumAsync(Ct));
        Assert.Equal(140m, await lines.Select(x => x.l.Price * x.d.Field(p => p.ReadingMinutes)).MaxAsync(Ct));
        Assert.Equal(140m, await lines.Select(x => x.l.Price * x.d.Field(p => p.ReadingMinutes)).AverageAsync(Ct));

        Assert.Equal(1, await lines.ExecuteUpdateAsync(s => s.SetProperty(x => x.l.Price, x => x.l.Price * x.d.Field(p => p.ReadingMinutes)), Ct));
        Assert.Equal(140m, await db.Set<Line>().Select(l => l.Price).SingleAsync(Ct));
    }
}
