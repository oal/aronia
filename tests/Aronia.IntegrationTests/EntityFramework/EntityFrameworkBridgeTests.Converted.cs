using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.EntityFrameworkCore;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Model = Aronia.TestModel;

namespace Aronia.IntegrationTests.EntityFramework;

public sealed class ConvRow
{
    public int Id { get; set; }
    public string Label { get; set; } = "a-b";
    public string? Nick { get; set; }
    public string Rev { get; set; } = "aa";
    public string Rev2 { get; set; } = "aa";
    public string? RevN { get; set; }
    public string Qz { get; set; } = "aa";
    public string Jk { get; set; } = "aa";
    public string Same { get; set; } = "aa";
    public string Norm { get; set; } = "a-b";
    public bool Flag { get; set; } = true;
    public bool YN { get; set; } = true;
    public bool YN2 { get; set; } = true;
    public bool One { get; set; } = true;
    public bool Inv { get; set; }
    public bool? Opt { get; set; } = true;
    public DateOnly On { get; set; } = new(2027, 3, 1);
    public DateOnly OnInt { get; set; } = new(2027, 3, 1);
    public DateOnly OnInt2 { get; set; } = new(2027, 3, 1);
    public DateTimeOffset At { get; set; }
    public DateTimeOffset? AtN { get; set; }
    public decimal Price { get; set; } = 20m;
    public decimal? Np { get; set; }
    public decimal Cents { get; set; } = 20m;
    public decimal Cents2 { get; set; } = 20m;
    public decimal Dbl { get; set; } = 20m;
    public decimal Dbl2 { get; set; } = 5m;
    public decimal? DblN { get; set; }
    public decimal Whole { get; set; } = 20m;
    public decimal Exp { get; set; } = 0.0000001m;
    public DateTimeOffset AtTicks { get; set; }
    public DateTimeOffset AtTicks2 { get; set; }
    public DateTime Created { get; set; } = new(2027, 3, 1, 8, 0, 0, DateTimeKind.Utc);
    public DateTime? Updated { get; set; } = new DateTime(2027, 3, 2, 8, 0, 0, DateTimeKind.Utc);
    public DateTime Due { get; set; } = new(2027, 3, 3, 8, 0, 0, DateTimeKind.Utc);
    public TimeOnly Time { get; set; } = new(5, 6, 7);
    public TimeOnly TimeTicks { get; set; } = new(5, 6, 7);
    public Guid Uid { get; set; } = new("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
    public Guid UidText { get; set; } = new("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
}

/// <summary>A content row's values, as the in-memory reference has them.</summary>
public sealed class ConvContent
{
    public string Heading { get; set; } = "";
    public string? Summary { get; set; }
    public bool Featured { get; set; }
    public DateOnly PublishedOn { get; set; }
    public decimal Price { get; set; }
    public int ReadingMinutes { get; set; }
}

public sealed class ConvX
{
    public ConvRow R { get; set; } = null!;
    public PublishedDocument<Model.LandingPage> D { get; set; } = null!;
    public ConvContent T { get; set; } = null!;
}

public sealed class ConvDb(DbContextOptions<ConvDb> options) : DbContext(options)
{
    private static string Reversed(string text)
    {
        var characters = text.ToCharArray();
        Array.Reverse(characters);
        return new(characters);
    }

    private static string Swapped(string text, char a, char b) => new(text.Select(c => c == a ? b : c == b ? a : c).ToArray());

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        if (Database.IsNpgsql())
        {
            modelBuilder.HasDefaultSchema("conv");
        }
        modelBuilder.Entity<ConvRow>(e =>
        {
            var reversed = new ValueConverter<string, string>(v => Reversed(v), v => Reversed(v));
            var yesNo = new ValueConverter<bool, string>(v => v ? "Y" : "N", v => v == "Y");
            var days = new ValueConverter<DateOnly, int>(v => v.DayNumber, v => DateOnly.FromDayNumber(v));
            var cents = new ValueConverter<decimal, long>(v => (long)(v * 100), v => v / 100m);
            e.Property(x => x.Rev).HasConversion(reversed);
            e.Property(x => x.Rev2).HasConversion(reversed);
            e.Property(x => x.RevN).HasConversion((ValueConverter)reversed);
            // These change none of the texts the guard probes a converter with.
            e.Property(x => x.Qz).HasConversion(v => Swapped(v, 'q', 'z'), v => Swapped(v, 'q', 'z'));
            e.Property(x => x.Jk).HasConversion(v => Swapped(v, 'j', 'k'), v => Swapped(v, 'j', 'k'));
            e.Property(x => x.Norm).HasConversion(v => v.Replace('-', '_'), v => v.Replace('_', '-'));
            e.Property(x => x.Same).HasConversion(v => v, v => v);
            e.Property(x => x.YN).HasConversion(yesNo);
            e.Property(x => x.YN2).HasConversion(yesNo);
            e.Property(x => x.Opt).HasConversion(v => v == true ? "Y" : "N", v => v == "Y");
            e.Property(x => x.One).HasConversion(v => v ? 1 : 0, v => v == 1);
            e.Property(x => x.Inv).HasConversion(v => v ? 0 : 1, v => v == 0);
            e.Property(x => x.OnInt).HasConversion(days);
            e.Property(x => x.OnInt2).HasConversion(days);
            e.Property(x => x.Cents).HasConversion(cents);
            e.Property(x => x.Cents2).HasConversion(cents);
            e.Property(x => x.Dbl).HasConversion<double>();
            e.Property(x => x.Dbl2).HasConversion<double>();
            e.Property(x => x.DblN).HasConversion<double?>();
            e.Property(x => x.Whole).HasConversion<long>();
            e.Property(x => x.Exp).HasConversion(v => v.ToString("G29", CultureInfo.InvariantCulture),
                v => decimal.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture));
            var ticks = new ValueConverter<DateTimeOffset, long>(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
            e.Property(x => x.AtTicks).HasConversion(ticks);
            e.Property(x => x.AtTicks2).HasConversion(ticks);
            // The usual pair that gives a read DateTime its kind, one for each type; Due has neither.
            e.Property(x => x.Created).HasConversion(v => v.ToUniversalTime(), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
            e.Property(x => x.Updated).HasConversion(v => v.HasValue ? v.Value.ToUniversalTime() : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
            e.Property(x => x.TimeTicks).HasConversion(v => v.Ticks, v => new TimeOnly(v));
            e.Property(x => x.UidText).HasConversion(v => v.ToString("N"), v => Guid.Parse(v));
        });
    }
}

public sealed partial class EntityFrameworkBridgeTests
{
    private sealed record ConvSetup(ConvDb Db, IQueryable<ConvX> Query, List<ConvRow> Rows, List<ConvContent> Contents);

    private static readonly string[] ConvStrings = ["aqb", "azb", "ajb", "akb", "a-b"];
    private static readonly DateOnly[] ConvDates = [new(2027, 3, 1), new(2027, 3, 2), new(2027, 3, 3)];
    private static readonly decimal[] ConvDecimals = [20m, 19.9m, 5m];
    private static readonly decimal[] ConvDoubles = [20m, 19.5m, 5m];

    private static async Task<ConvSetup> ConvSetupAsync(AroniaTestHost host, bool generated)
    {
        var db = new ConvDb(EntityFrameworkTestOptions.For<ConvDb>(host));
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript(), Ct);
        var landing = ContentSchema.From(Model.TestModel.Model).FindType("landingPage")!;
        var contents = new List<ConvContent>();
        for (var i = 0; i < (generated ? 4 : 1); i++)
        {
            contents.Add(new ConvContent
            {
                Heading = generated ? ConvStrings[i] : "a-b",
                Summary = i == 2 ? null : generated ? ConvStrings[(i + 1) % 5] : "a-b",
                Featured = i % 2 == 0,
                PublishedOn = ConvDates[i % 3],
                Price = ConvDecimals[i % 3],
                ReadingMinutes = generated ? i * 4 : 7,
            });
        }
        await using (var store = await TestDb.OpenAsync(host))
        {
            await using var transaction = await store.BeginAsync();
            for (var i = 0; i < contents.Count; i++)
            {
                var content = contents[i];
                var fields = new JsonObject
                {
                    ["slug"] = "c" + i, ["heading"] = content.Heading, ["featured"] = content.Featured,
                    ["publishedOn"] = content.PublishedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["price"] = Aronia.Serialization.FieldJson.FormatDecimal(content.Price), ["readingMinutes"] = content.ReadingMinutes,
                };
                if (content.Summary is not null)
                {
                    fields["summary"] = content.Summary;
                }
                await InsertPublishedAsync(store, Guid.NewGuid(), "landingPage", "main", "en", fields, content.Heading, landing);
            }
            await transaction.CommitAsync(Ct);
        }
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        var rows = new List<ConvRow>();
        if (generated)
        {
            var random = new Random(7);
            string Text() => ConvStrings[random.Next(5)];
            bool Bit() => random.Next(2) == 0;
            for (var i = 1; i <= 8; i++)
            {
                rows.Add(new ConvRow
                {
                    Id = i, Label = Text(), Nick = i % 3 == 0 ? null : Text(), Rev = Text(), Rev2 = Text(), RevN = i % 3 == 1 ? null : Text(),
                    Qz = Text(), Jk = Text(), Same = Text(), Flag = Bit(), YN = Bit(), YN2 = Bit(), One = Bit(), Inv = Bit(),
                    On = ConvDates[random.Next(3)], OnInt = ConvDates[random.Next(3)], OnInt2 = ConvDates[random.Next(3)],
                    Price = ConvDecimals[random.Next(3)], Cents = ConvDecimals[random.Next(3)], Cents2 = ConvDecimals[random.Next(3)],
                    // Exact in binary, so that a double computes what C# does.
                    Dbl = ConvDoubles[random.Next(3)], Dbl2 = ConvDoubles[random.Next(3)],
                });
            }
        }
        else
        {
            var at = await pages.Select(d => d.PublishedAt).SingleAsync(Ct);
            rows.Add(new ConvRow { Id = 1, At = at });
            rows.Add(new ConvRow { Id = 2, At = at, YN = false, YN2 = false, Opt = null });
        }
        db.AddRange(rows);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var query = from r in db.Set<ConvRow>() from d in pages select new ConvX { R = r, D = d };
        return new(db, query, rows, contents);
    }

    private static bool IsRefusal(Exception thrown) => thrown is NotSupportedException
        || thrown is InvalidOperationException && (thrown.Message.Contains("can't be compared with, mixed with", StringComparison.Ordinal)
            || thrown.Message.StartsWith("A list or inline list", StringComparison.Ordinal));

    /// <summary>The rows a delete takes, rolled back.</summary>
    private static async Task<int> DeletedAsync(ConvDb db, IQueryable<ConvRow> rows)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        try
        {
            return await rows.ExecuteDeleteAsync(Ct);
        }
        finally
        {
            await transaction.RollbackAsync(Ct);
        }
    }

    [Fact]
    public async Task Converted_columns_keep_their_converter_through_set_operations_and_coalesces()
    {
        await using var host = await Hosts.StartAsync();
        var (db, q, _, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;
        var rows = db.Set<ConvRow>();
        var both = q.Select(x => new { x.R.Id, x.R.YN }).Concat(rows.Select(r => new { r.Id, r.YN }));

        Assert.Equal([false, true], (await q.Select(x => x.R.YN).Union(rows.Select(r => r.YN)).ToListAsync(Ct)).Order());
        Assert.Equal([1, 1], (await both.Where(y => y.YN).Select(y => y.Id).ToListAsync(Ct)).Order());
        Assert.Equal([2, 2], (await both.Where(y => !y.YN).Select(y => y.Id).ToListAsync(Ct)).Order());
        Assert.Equal([true], await q.Select(x => new { x.R.Id, x.R.YN }).Distinct().Where(y => y.YN).Select(y => y.YN).ToListAsync(Ct));
        Assert.Equal(1, await DeletedAsync(db, rows.Where(r => !both.Any(y => y.Id == r.Id && y.YN))));
        Assert.Equal(0, await DeletedAsync(db, rows.Where(r => !rows.Where(z => q.Any(x => x.D.Field(p => p.Featured))).Select(z => z.YN)
            .Union(rows.Select(z => z.YN)).Any(y => y))));

        Assert.Equal([false, true], (await q.Select(x => x.R.Opt ?? false).ToListAsync(Ct)).Order());
        Assert.Equal([1], await q.Where(x => (x.R.Opt ?? false) == true).Select(x => x.R.Id).ToListAsync(Ct));
        Assert.Equal([false, true], (await q.Select(x => x.R.Id == 1 ? x.R.YN : x.R.YN2).ToListAsync(Ct)).Order());
        Assert.Equal([1], await q.Where(x => (x.R.Id == 1 ? x.R.YN : x.R.YN2) == true).Select(x => x.R.Id).ToListAsync(Ct));
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        Assert.Equal([true], await (from d in pages from r in rows.Where(r => r.Id == 1).DefaultIfEmpty() select (bool?)r!.YN ?? false)
            .ToListAsync(Ct));
        if (SqliteTestStorage.Selected)
        {
            // SQLite reads 'Y' as false in a condition, and NOT gives 1 or 0.
            Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.Opt ?? false).ToQueryString());
            await Assert.ThrowsAsync<NotSupportedException>(() => rows
                .Where(r => q.Any(x => x.R.Id == r.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.YN, r => !r.YN2), Ct));
        }
        else
        {
            // A stored boolean would be written into the text column as true or false.
            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => q
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.R.YN, x => x.D.Field(p => p.Featured)), Ct));
            Assert.Contains("converter", thrown.Message, StringComparison.Ordinal);
            Assert.Throws<InvalidOperationException>(() => q.Where(x => x.R.YN == x.D.Field(p => p.Featured)).ToQueryString());
        }
    }

    [Fact]
    public async Task A_list_compared_with_content_refuses_what_may_be_written_another_way()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite holds these values as text of different forms; Postgres compares them as what they are.");
        await using var host = await Hosts.StartAsync();
        var (db, q, stored, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;
        var rows = db.Set<ConvRow>();
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        var ats = new[] { stored[0].At };
        var prices = new[] { 20m };
        var codes = new[] { "a-b", "x" };

        Task RefusedAsync(Func<Task<int>> run) => Assert.ThrowsAsync<NotSupportedException>(run);
        await RefusedAsync(() => q.CountAsync(x => ats.Any(v => v == (x.R.AtN ?? x.R.At) && v == x.D.PublishedAt), Ct));
        await RefusedAsync(() => q.CountAsync(x => ats.Where(v => v == (x.R.AtN ?? x.R.At)).Contains(x.D.PublishedAt), Ct));
        await RefusedAsync(() => DeletedAsync(db, rows.Where(r => !pages.Any(d => ats.Any(v => v == (r.AtN ?? r.At) && v == d.PublishedAt)))));
        await RefusedAsync(() => q.CountAsync(x => prices.Any(v => v == (x.R.Np ?? x.R.Price) && v == x.D.Field(p => p.Price)), Ct));
        await RefusedAsync(() => DeletedAsync(db,
            rows.Where(r => !pages.Any(d => prices.Any(v => v == (r.Np ?? r.Price) && v == d.Field(p => p.Price))))));
        await RefusedAsync(() => q.CountAsync(x => codes.Any(v => v == x.R.Norm && v == x.D.Field(p => p.Heading)), Ct));
        await RefusedAsync(() => DeletedAsync(db,
            rows.Where(r => !pages.Any(d => codes.Any(v => v == r.Norm && v == d.Field(p => p.Heading))))));
        await RefusedAsync(() => q.CountAsync(x => x.R.Norm == x.R.Label, Ct));
        // A statement that reads no content is plain EF Core's.
        Assert.Equal(0, await rows.CountAsync(r => r.Norm == r.Label, Ct));
        // Each side on its own is compared in its own form.
        Assert.Equal(2, await q.CountAsync(x => codes.Any(v => v == x.R.Norm), Ct));
        Assert.Equal(2, await q.CountAsync(x => ats.Any(v => v == (x.R.AtN ?? x.R.At)), Ct));
    }

    [Fact]
    public async Task Arithmetic_over_a_decimal_converted_to_double_works_beside_content()
    {
        await using var host = await Hosts.StartAsync();
        var (db, q, _, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;
        var rows = db.Set<ConvRow>();
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        await rows.Where(r => r.Id == 2).ExecuteUpdateAsync(s => s.SetProperty(r => r.Dbl, 60m).SetProperty(r => r.DblN, (decimal?)2m), Ct);
        var hundred = 100m;
        Task<List<int>> IdsAsync(IQueryable<ConvX> query) => query.Select(x => x.R.Id).OrderBy(id => id).ToListAsync(Ct);

        Assert.Equal([2], await IdsAsync(q.Where(x => x.R.Dbl * x.R.Id > 100m)));
        Assert.Equal([2], await IdsAsync(q.Where(x => x.R.Dbl * x.R.Id > hundred)));
        Assert.Equal([2], await IdsAsync(q.Where(x => x.R.Dbl - (x.R.DblN ?? 0m) > 30m)));
        Assert.Equal([2], await IdsAsync(q.Where(x => (x.R.Dbl + x.R.Dbl2) / 2m > 30m)));
        Assert.Equal([2], await IdsAsync(q.Where(x => x.R.Dbl > rows.Average(r => r.Dbl))));
        Assert.Equal([20m, 30m], (await q.Select(x => x.R.DblN > 0 ? x.R.Dbl * 0.5m : x.R.Dbl).ToListAsync(Ct)).Order());
        Assert.Equal([80m], await q.GroupBy(x => x.D.Id).Select(g => g.Sum(x => x.R.Dbl)).ToListAsync(Ct));
        Assert.Equal([1], await q.GroupBy(x => x.D.Id).Where(g => g.Sum(x => x.R.Dbl) > 50m).Select(g => 1).ToListAsync(Ct));
        Assert.Equal([1], await pages.Where(d => rows.Where(r => r.Id == 2).Sum(r => r.Dbl) > 50m).Select(d => 1).ToListAsync(Ct));

        var some = rows.Where(r => q.Any(x => x.R.Id == r.Id));
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            await some.ExecuteUpdateAsync(s => s.SetProperty(r => r.Dbl, r => r.Dbl * 1.5m), Ct);
            Assert.Equal([30m, 90m], await rows.OrderBy(r => r.Id).Select(r => r.Dbl).ToListAsync(Ct));
            await transaction.RollbackAsync(Ct);
        }
        Assert.Equal(1, await DeletedAsync(db, some.Where(r => r.Dbl * r.Id < 100m)));

        if (SqliteTestStorage.Selected)
        {
            // Another notation, whole numbers and another converter still give other results.
            Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.Dbl * 2m == x.D.Field(p => p.Price)).ToQueryString());
            Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.Dbl + x.R.Dbl2 == x.R.Price).ToQueryString());
            Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.Cents + x.R.Cents2 > 30m).ToQueryString());
            Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.Whole / 3m > 6m).ToQueryString());
            Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.Dbl % 7m > 5m).ToQueryString());
        }
    }

    [Fact]
    public async Task A_converted_bool_is_set_from_a_subquery_without_a_stored_boolean()
    {
        await using var host = await Hosts.StartAsync();
        var (db, q, _, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;
        var rows = db.Set<ConvRow>();
        var some = rows.Where(r => q.Any(x => x.R.Id == r.Id));

        await some.ExecuteUpdateAsync(s => s.SetProperty(r => r.YN, r => rows.Where(z => z.Id == 1).Select(z => z.YN2).First()), Ct);
        Assert.Equal([true, true], await rows.Select(r => r.YN).ToListAsync(Ct));
        // Content in the subquery's filter, none in its value.
        await some.ExecuteUpdateAsync(s => s.SetProperty(r => r.YN,
            r => q.Where(x => x.R.Id == 2 && x.D.Field(p => p.Featured)).Select(x => x.R.YN2).First()), Ct);
        Assert.Equal([false, false], await rows.Select(r => r.YN).ToListAsync(Ct));

        if (!SqliteTestStorage.Selected)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => some.ExecuteUpdateAsync(
                s => s.SetProperty(r => r.YN, r => q.Select(x => x.D.Field(p => p.Featured)).First()), Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => some.ExecuteUpdateAsync(
                s => s.SetProperty(r => r.YN, r => q.Select(x => !x.D.Field(p => p.Featured)).First()), Ct));
        }
    }

    [Fact]
    public async Task A_converter_that_writes_some_decimals_with_an_exponent_is_refused_against_content()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite holds decimals as text; Postgres compares them as numbers.");
        await using var host = await Hosts.StartAsync();
        var (db, q, _, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;

        Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.Exp == x.D.Field(p => p.Price)).ToQueryString());
    }

    [Fact]
    public async Task Converters_that_write_an_instant_the_same_way_compare_beside_content()
    {
        await using var host = await Hosts.StartAsync();
        var (db, q, _, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;
        var rows = db.Set<ConvRow>();
        var at = new DateTime(2027, 3, 2, 8, 0, 0, DateTimeKind.Utc);

        Assert.Equal(2, await q.CountAsync(x => x.R.Updated > x.R.Created, Ct));
        Assert.Equal(0, await q.CountAsync(x => x.R.Created >= x.R.Due, Ct));
        Assert.Equal(2, await q.CountAsync(x => (x.R.Updated ?? x.R.Created) == at, Ct));
        Assert.Equal(2, await q.CountAsync(x => rows.Max(r => r.Updated) < x.R.Due, Ct));
        await rows.Where(r => q.Any(x => x.R.Id == r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.Updated, r => r.Created), Ct);
        Assert.Equal(2, await q.CountAsync(x => x.R.Updated == x.R.Created, Ct));
    }

    [Fact]
    public async Task A_decimal_converted_to_double_is_a_number_when_it_is_cast()
    {
        await using var host = await Hosts.StartAsync();
        var (db, q, _, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;
        var half = 19.5;

        Assert.Equal(2, await q.CountAsync(x => (double)x.R.Dbl > half, Ct));
        Assert.Equal(2, await q.CountAsync(x => (int)x.R.Dbl == 20, Ct));
    }

    [Fact]
    public async Task A_choice_of_variables_in_a_list_with_content_is_refused_when_it_is_written_otherwise()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite holds decimals as text; Postgres compares them as numbers.");
        await using var host = await Hosts.StartAsync();
        var (db, q, _, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;
        var (number, other) = (5m, 5m);

        Assert.Throws<NotSupportedException>(() => q.Where(x =>
            new[] { (x.R.Id == 1 ? number : (decimal?)null) ?? other, x.D.Field(p => p.Price) }.Contains(number)).ToQueryString());
        Assert.Throws<NotSupportedException>(() => q.Where(x =>
            new[] { (x.R.Id == 1 ? number : other) * 1m, x.D.Field(p => p.Price) }.Contains(number)).ToQueryString());
        Assert.Throws<NotSupportedException>(() => q.Where(x => new[] { x.D.Field(p => p.Price), x.R.Price }.Contains(number)).ToQueryString());
        // One that EF Core writes in content's form works.
        Assert.Equal(2, await q.CountAsync(x => new[] { x.R.Id == 1 ? number : other, x.D.Field(p => p.Price) }.Contains(number), Ct));
    }

    [Fact]
    public async Task Instants_times_and_ids_with_different_converters_are_refused_beside_content()
    {
        Assert.SkipUnless(SqliteTestStorage.Selected, "SQLite holds these as text of different forms; Postgres refuses the types itself.");
        await using var host = await Hosts.StartAsync();
        var (db, q, _, _) = await ConvSetupAsync(host, generated: false);
        await using var _ = db;

        Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.AtTicks == x.R.At).ToQueryString());
        Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.TimeTicks == x.R.Time).ToQueryString());
        Assert.Throws<NotSupportedException>(() => q.Where(x => x.R.UidText == x.R.Uid).ToQueryString());
        Assert.Throws<NotSupportedException>(() => q.Select(x => x.R.Id == 1 ? x.R.AtTicks : x.R.At).ToQueryString());
        // What is computed from one is plain EF Core's.
        Assert.Equal(2, await q.CountAsync(x => x.R.UidText.ToString().StartsWith("0a"), Ct));
        // One converter writes both, or the value takes the column's.
        var at = DateTimeOffset.UnixEpoch;
        Assert.Equal(2, await q.CountAsync(x => x.R.AtTicks == x.R.AtTicks2, Ct));
        Assert.Equal(2, await q.CountAsync(x => x.R.AtTicks != at, Ct));
        Assert.Equal(2, await q.CountAsync(x => x.R.TimeTicks == new TimeOnly(5, 6, 7), Ct));
        Assert.Equal(2, await q.CountAsync(x => x.R.UidText == new Guid("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"), Ct));
    }
}
