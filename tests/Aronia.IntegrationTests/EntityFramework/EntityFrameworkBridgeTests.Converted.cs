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
        });
    }
}

public sealed partial class EntityFrameworkBridgeTests
{
    private sealed record ConvSetup(ConvDb Db, IQueryable<ConvX> Query, List<ConvRow> Rows, List<ConvContent> Contents);

    private static readonly string[] ConvStrings = ["aqb", "azb", "ajb", "akb", "a-b"];
    private static readonly DateOnly[] ConvDates = [new(2027, 3, 1), new(2027, 3, 2), new(2027, 3, 3)];
    private static readonly decimal[] ConvDecimals = [20m, 19.9m, 5m];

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
}
