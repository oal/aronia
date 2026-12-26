using System.Globalization;
using Aronia.Content;
using Aronia.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Model = Aronia.TestModel;

namespace Aronia.Sqlite.Tests;

public sealed partial class EntityFrameworkTests
{
    public enum FormColor
    {
        Full,
        Other,
    }

    public sealed class FormJson
    {
        public string Name { get; set; } = "Full";
        public bool B { get; set; } = true;
        public DateOnly D { get; set; } = new(2027, 3, 1);
    }

    public sealed class FormRow
    {
        public int Id { get; set; }
        public string Label { get; set; } = "Full";
        public string? Nick { get; set; }
        public string Upper { get; set; } = "Full";
        public string Same { get; set; } = "Full";
        public string Code { get; set; } = "Full";
        public string? Code2 { get; set; } = "Full";
        public DateTime Day { get; set; } = new(2027, 3, 1, 4, 5, 6);
        public bool Flag { get; set; } = true;
        public bool YN { get; set; } = true;
        public bool One { get; set; } = true;
        public DateOnly On { get; set; } = new(2027, 3, 1);
        public DateOnly OnInt { get; set; } = new(2027, 3, 1);
        public DateOnly OnIso { get; set; } = new(2027, 3, 1);
        public DateTimeOffset At { get; set; }
        public DateTimeOffset At2 { get; set; }
        public decimal Price { get; set; } = 20m;
        public decimal Cents { get; set; } = 20m;
        public decimal? Np { get; set; }
        public Guid Key { get; set; } = new("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        public FormColor Color { get; set; }
        public List<string> Tags { get; set; } = ["Full"];
        public FormJson J { get; set; } = new();
    }

    public sealed class FormDb(DbContextOptions<FormDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<FormRow>(e =>
        {
            e.Property(c => c.YN).HasConversion(v => v ? "Y" : "N", s => s == "Y");
            e.Property(c => c.One).HasConversion<int>();
            e.Property(c => c.OnInt).HasConversion(v => v.DayNumber, s => DateOnly.FromDayNumber(s));
            e.Property(c => c.OnIso).HasConversion(v => v.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                s => DateOnly.Parse(s, CultureInfo.InvariantCulture));
            e.Property(c => c.Upper).HasConversion(v => v.ToUpperInvariant(), s => s);
            e.Property(c => c.Same).HasConversion(v => v, s => s);
            e.Property(c => c.Code).HasConversion(v => v.ToUpperInvariant(), s => s);
            e.Property(c => c.Code2).HasConversion(v => v == null ? null : v.ToUpperInvariant(), s => s);
            e.Property(c => c.Cents).HasConversion(v => (long)(v * 100), s => s / 100m);
            e.Property(c => c.Color).HasConversion<string>();
            e.OwnsOne(c => c.J, j => j.ToJson());
        });
    }

    private static async Task<(SqliteHost Host, FormDb Db, IQueryable<FormRow> Rows, IQueryable<PublishedDocument<Model.LandingPage>> Pages,
        IQueryable<FormRow> QueryRows, DateTimeOffset At)> FormsAsync()
    {
        var host = await StartAsync();
        var fields = Page("full", "Full");
        fields["readingMinutes"] = 7;
        fields["featured"] = true;
        fields["price"] = "20.0";
        fields["summary"] = "Full";
        fields["publishedOn"] = "2027-03-01";
        await PublishAsync(host, fields);
        var builder = new DbContextOptionsBuilder<FormDb>()
            .UseSqlite($"Data Source={AppPath(host, "forms.db")}", x => x.UseAronia(host.Services));
        builder.ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning,
            CoreEventId.RowLimitingOperationWithoutOrderByWarning, CoreEventId.FirstWithoutOrderByAndFilterWarning));
        var db = new FormDb(builder.Options);
        await db.Database.EnsureCreatedAsync(Ct);
        var pages = Pages(db);
        var at = await pages.Select(d => d.PublishedAt).SingleAsync(Ct);
        db.Add(new FormRow { At = at, At2 = at });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        return (host, db, db.Set<FormRow>(), pages, db.Set<FormRow>(), at);
    }

    private static void Refused(IQueryable query)
    {
        var thrown = Assert.Throws<NotSupportedException>(() => query.ToQueryString());
        Assert.Contains("in memory", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inline_lists_are_refused_when_they_meet_content_and_the_apps_columns()
    {
        var (host, db, rows, pages, _, at) = await FormsAsync();
        await using var _ = host;
        await using var __ = db;
        var q = from r in rows from d in pages select new { r, d };

        Refused(q.Where(x => new[] { at }.Any(v => v == x.r.At && v == x.d.PublishedAt)));
        Refused(q.Where(x => new List<decimal> { 20m }.Any(v => v == x.r.Price && v == x.d.Field(p => p.Price))));
        await RefusedAsync("inline list delete", () => rows
            .Where(r => !pages.Any(d => new[] { at }.Any(v => v == r.At && v == d.PublishedAt)))
            .ExecuteDeleteAsync(Ct));
        Assert.Equal(1, await rows.CountAsync(Ct));

        // Each side on its own is compared in its own form.
        Assert.Equal(1, await q.CountAsync(x => new[] { at }.Any(v => v == x.r.At), Ct));
        Assert.Equal(1, await q.CountAsync(x => new[] { at }.Any(v => v == x.d.PublishedAt), Ct));
    }

    [Fact]
    public async Task Converted_bool_columns_are_refused_against_computed_booleans_and_1_or_0_converters_work()
    {
        var (host, db, rows, pages, _, _) = await FormsAsync();
        await using var _ = host;
        await using var __ = db;
        var q = from r in rows from d in pages select new { r, d };

        Refused(q.Where(x => x.r.YN == (x.d.Field(p => p.ReadingMinutes) > 5)));
        Refused(q.Where(x => x.r.YN != (x.d.Field(p => p.ReadingMinutes) > 5)));
        Refused(q.Where(x => x.d.Field(p => p.Featured) ? x.r.YN : false));
        await RefusedAsync("converted bool delete", () => rows
            .Where(r => !pages.Any(d => r.YN == (d.Field(p => p.ReadingMinutes) > 5)))
            .ExecuteDeleteAsync(Ct));
        Assert.Equal(1, await rows.CountAsync(Ct));
        await RefusedAsync("converted bool update", () => rows
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.YN, r => pages.Any(d => d.Field(p => p.ReadingMinutes) > 5)), Ct));
        Assert.True(await rows.Select(r => r.YN).SingleAsync(Ct));

        // Unconverted columns and converters that write 1/0 compare.
        Assert.Equal(1, await q.CountAsync(x => x.r.Flag == x.d.Field(p => p.Featured), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.One == x.d.Field(p => p.Featured), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.On == x.d.Field(p => p.PublishedOn), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.OnIso == x.d.Field(p => p.PublishedOn), Ct));
        Refused(q.Where(x => x.r.OnInt == x.d.Field(p => p.PublishedOn)));
    }

    [Fact]
    public async Task Decimal_setters_check_the_target_columns_form()
    {
        var (host, db, rows, pages, _, _) = await FormsAsync();
        await using var _ = host;
        await using var __ = db;
        var q = from r in rows from d in pages select new { r, d };
        var ps = new[] { 20m };

        Assert.Equal(1, await q.CountAsync(x => x.r.Price * x.d.Field(p => p.ReadingMinutes) == 140m, Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.Price * x.d.Field(p => p.ReadingMinutes) > 100m, Ct));
        await RefusedAsync("converted decimal update from computed content", () => rows
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Cents, r => r.Price * pages.Select(d => d.Field(p => p.ReadingMinutes)).First()), Ct));
        Assert.Equal(20m, await rows.Select(r => r.Cents).SingleAsync(Ct));

        // Setting a converted decimal column to a constant or a variable that took its converter works.
        Assert.Equal(1, await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Cents, 30m), Ct));
        Assert.Equal(30m, await rows.Select(r => r.Cents).SingleAsync(Ct));
        Assert.Equal(1, await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Cents, r => ps[0]), Ct));
        Assert.Equal(20m, await rows.Select(r => r.Cents).SingleAsync(Ct));

        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            Assert.Equal(1, await rows.ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Price, r => r.Price * pages.Select(d => d.Field(p => p.ReadingMinutes)).First()), Ct));
            Assert.Equal(140m, await rows.Select(r => r.Price).SingleAsync(Ct));
            await transaction.RollbackAsync(Ct);
        }
    }

    [Fact]
    public async Task String_and_date_queries_still_work_without_converters()
    {
        var (host, db, rows, pages, _, at) = await FormsAsync();
        await using var _ = host;
        await using var __ = db;
        var q = from r in rows from d in pages select new { r, d };
        var ats = new[] { at };
        var dates = new[] { new DateOnly(2027, 3, 1) };
        var ds = new[] { 10m };
        var ss = new[] { "full" };
        var gs = new[] { new Guid("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d") };

        Assert.Equal(1, await q.CountAsync(x => x.r.Label == x.d.Field(p => p.Heading), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.Heading) == x.r.Label.Trim(), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.Heading) == x.r.Label.Substring(0, 4), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.Heading) == x.r.Label + "", Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.Heading) == x.r.Label.Substring(0, 2) + "ll", Ct));
        Assert.Equal(1, await q.CountAsync(x => (x.r.Nick ?? x.d.Field(p => p.Heading)) == x.d.Field(p => p.Heading), Ct));
        Assert.Equal(1, await q.CountAsync(x => (x.d.Field(p => p.Summary) ?? x.r.Label.ToUpper()) == "Full", Ct));
        Assert.Equal(1, await q.CountAsync(x => (x.r.Id == 1 ? x.d.Field(p => p.Heading) : x.d.Field(p => p.Heading) + "!") == "Full", Ct));
        Assert.Equal(0, await q.CountAsync(x => x.d.Locale == x.r.Label.ToLower(), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Locale != x.r.Label.ToLower(), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.Heading) != x.r.Id.ToString(), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.Heading) == x.r.Color.ToString(), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.Heading) == (string)(object)x.r.Color, Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.Tags.Contains(x.d.Field(p => p.Heading)), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.J.Name == x.d.Field(p => p.Heading), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.J.B == x.d.Field(p => p.Featured), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.J.D == x.d.Field(p => p.PublishedOn), Ct));
        Assert.Equal(0, await q.CountAsync(x => x.d.Field(p => p.Heading) == x.r.Id.ToString(), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.On == x.d.Field(p => p.PublishedOn), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.PublishedOn) == x.r.On.AddDays(0), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.On.Year == x.d.Field(p => p.PublishedOn).Year, Ct));
        Assert.Equal(1, await q.CountAsync(x => x.d.Field(p => p.PublishedOn).AddDays(1) > x.r.On, Ct));
        Assert.Equal(2, await pages.Select(d => d.Field(p => p.Heading)).Union(rows.Select(r => r.Label.ToUpper())).CountAsync(Ct));
        Assert.Equal(2, await pages.Select(d => d.Field(p => p.Heading)).Concat(rows.Select(r => r.Label + "!")).CountAsync(Ct));
        Assert.Equal(1, await q.CountAsync(x => ds.Any(v => v * 2 == x.r.Price), Ct));
        Assert.Equal(1, await q.CountAsync(x => ds.Any(v => v * 2 > x.r.Price - 1), Ct));
        Assert.Equal(1, await q.CountAsync(x => ds.Sum() < x.r.Price, Ct));
        Assert.Equal(1, await q.CountAsync(x => ds.Any(v => v == x.r.Price / 2), Ct));
        Assert.Equal(1, await q.CountAsync(x => ats.Any(v => v == x.r.At), Ct));
        Assert.Equal(1, await q.CountAsync(x => ats.Any(v => v == x.r.At && v == x.r.At2), Ct));
        Assert.Equal(1, await q.CountAsync(x => dates.Any(v => v.Year == x.r.On.Year), Ct));
        Assert.Equal(1, await q.CountAsync(x => ss.Any(v => v == x.r.Label.ToLower()), Ct));
        Assert.Equal(1, await q.CountAsync(x => new[] { "Full" }.Where(z => z != "").Any(v => v == x.r.Label), Ct));
        Assert.Equal(1, await q.CountAsync(x => gs.Any(v => v.ToString() == x.r.Key.ToString()), Ct));
        Assert.Equal(1, await q.CountAsync(x => gs.Any(v => v == x.r.Key), Ct));
        Assert.Equal(1, await q.CountAsync(x => gs.Any(v => v.ToString() != x.r.Label), Ct));

        // A converted column still meets content with its own converter refused.
        Refused(q.Where(x => x.r.Upper == x.d.Field(p => p.Heading)));
        Refused(q.Where(x => x.r.Same == x.d.Field(p => p.Heading)));
        Refused(q.Where(x => x.r.Upper + "" == x.d.Field(p => p.Heading)));
        Refused(q.Where(x => x.r.Upper.Trim() == x.d.Field(p => p.Heading)));
    }

    [Fact]
    public async Task Converted_columns_compare_with_their_own_converters_and_unconverted_lists_keep_working()
    {
        var (host, db, rows, pages, _, at) = await FormsAsync();
        await using var _ = host;
        await using var __ = db;
        var q = from r in rows from d in pages select new { r, d };
        var code = "Full";
        var codes = new[] { "Full", "x" };
        var days = new[] { new DateTime(2027, 3, 2, 4, 5, 6) };
        var ps = new[] { 20m };

        Assert.Equal(1, await q.CountAsync(x => x.r.Code == code, Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.Code == "Full", Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.Code != "z", Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.Code == x.r.Code2, Ct));
        Assert.Equal(1, await (from r in rows join s in rows on r.Code equals s.Code from d in pages select r).CountAsync(Ct));
        Assert.Equal(1, await q.CountAsync(x => (x.r.Code2 ?? "x") == "Full", Ct));
        Assert.Equal(1, await q.CountAsync(x => (x.r.Id == 1 ? x.r.Code : "x") == code, Ct));
        Assert.Equal(1, await q.GroupBy(x => x.r.Code).Where(g => g.Key == code).Select(g => g.Key).CountAsync(Ct));
        Assert.Equal(1, await q.Select(x => x.r.Code).Union(rows.Select(r => r.Code2!)).CountAsync(Ct));
        Assert.Equal(1, await q.CountAsync(x => codes.Any(v => v == x.r.Label), Ct));
        Assert.Equal(1, await q.CountAsync(x => codes.Any(v => v + "!" == x.r.Label + "!"), Ct));
        Assert.Equal(1, await q.CountAsync(x => days.Any(v => v > x.r.Day.Date), Ct));
        Assert.Equal(1, await q.CountAsync(x => days.Any(v => v == x.r.Day.AddDays(1)), Ct));
        Assert.Equal(1, await q.CountAsync(x => ps.Any(v => v == x.r.Price), Ct));
        Assert.Equal(1, await q.CountAsync(x => x.r.Code == x.r.Code2 && x.r.Code.StartsWith("FU"), Ct));

        Assert.Equal(1, await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Code, "Full"), Ct));
        Assert.Equal(1, await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Code, r => code), Ct));
        Assert.Equal(1, await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Code, r => r.Code2!), Ct));
        Assert.Equal(1, await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Cents, 20m), Ct));
        Assert.Equal(1, await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.Cents, r => ps[0]), Ct));
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            Assert.Equal(0, await rows.Where(r => !pages.Any(d => d.Field(p => p.Heading) == r.Label && r.Code == code)).ExecuteDeleteAsync(Ct));
            await transaction.RollbackAsync(Ct);
        }

        // Differently written app values are still refused when they meet content or each other.
        Refused(q.Where(x => x.r.Code == x.d.Field(p => p.Heading)));
        Refused(q.Where(x => x.r.Code == x.r.Label));
        Refused(q.Where(x => x.r.YN == (x.d.Field(p => p.ReadingMinutes) > 5)));
    }
}
