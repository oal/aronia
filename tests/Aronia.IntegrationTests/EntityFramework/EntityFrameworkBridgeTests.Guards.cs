using Aronia.EntityFrameworkCore;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Model = Aronia.TestModel;
#pragma warning disable EF1001 // Services the app replaces.
using Microsoft.EntityFrameworkCore.Sqlite.Query.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace Aronia.IntegrationTests.EntityFramework;

public sealed class Basket
{
    public int Id { get; set; }
    public List<BasketLine> Lines { get; set; } = [];
}

public sealed class BasketLine
{
    public int Id { get; set; }
    public int BasketId { get; set; }
    public decimal Price { get; set; }

    /// <summary>A decimal of the app's own behind a converter, on Postgres in a jsonb column.</summary>
    public decimal Written { get; set; }
}

public sealed class BasketDb(DbContextOptions<BasketDb> options) : DbContext(options)
{
    public DbSet<Basket> Baskets => Set<Basket>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        if (Database.IsNpgsql())
        {
            modelBuilder.HasDefaultSchema("baskets");
        }
        var written = modelBuilder.Entity<BasketLine>().Property(l => l.Written)
            .HasConversion(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture), s => decimal.Parse(s, System.Globalization.CultureInfo.InvariantCulture));
        if (Database.IsNpgsql())
        {
            written.HasColumnType("jsonb");
        }
    }
}

public sealed partial class EntityFrameworkBridgeTests
{
    private static async Task<BasketDb> BasketsAsync(AroniaTestHost host)
    {
        var db = new BasketDb(EntityFrameworkTestOptions.For<BasketDb>(host));
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript(), Ct);
        return db;
    }

    [Fact]
    public async Task Decimals_are_refused_in_split_queries_and_setters_and_the_apps_own_never()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, LandingPage("home", "Home", "19.900"));
        await using var db = await BasketsAsync(host);
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        db.Baskets.Add(new Basket { Lines = [new BasketLine { Price = 5m, Written = 5m }] });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        foreach (var split in new[] { false, true })
        {
            IQueryable<Basket> Baskets() => split ? db.Baskets.AsSplitQuery() : db.Baskets.AsSingleQuery();
            Assert.Throws<NotSupportedException>(() => Baskets().Include(b => b.Lines.Where(l => pages.Any(d => d.Field(p => p.Price) > 100m))).ToQueryString());
            Assert.Throws<NotSupportedException>(() => Baskets().Select(b => new { b.Id, X = b.Lines.Select(l => pages.Select(d => d.Field(p => p.Price) * 3).First()).ToList() }).ToQueryString());
        }
        await Assert.ThrowsAsync<NotSupportedException>(() => db.Set<BasketLine>()
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Price, l => pages.Select(d => d.Field(p => p.Price) * 3).First()), Ct));

        // The app's own decimals, converted or not, in a query that reads content too.
        var lines = from l in db.Set<BasketLine>() from d in pages select l;
        Assert.Single(await lines.Where(l => l.Written == 5m).ToListAsync(Ct));
        lines.OrderBy(l => l.Written).ToQueryString();
        Assert.Single(await db.Set<BasketLine>().Where(l => l.Written == 5m).ToListAsync(Ct));
        db.Set<BasketLine>().OrderBy(l => l.Written).ToQueryString();
    }

    [Fact]
    public async Task A_replaced_postprocessor_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        var builder = new DbContextOptionsBuilder<BasketDb>(EntityFrameworkTestOptions.For<BasketDb>(host));
        if (SqliteTestStorage.Selected)
        {
            builder.ReplaceService<IQueryTranslationPostprocessorFactory, SqliteQueryTranslationPostprocessorFactory>();
        }
        else
        {
            builder.ReplaceService<IQueryTranslationPostprocessorFactory, NpgsqlQueryTranslationPostprocessorFactory>();
        }
        await using var db = new BasketDb(builder.Options);
        var refused = Assert.Throws<InvalidOperationException>(() => db.Published<Model.LandingPage>(Model.MainSite.Definition, "en"));
        Assert.Contains("IQueryTranslationPostprocessorFactory", refused.Message, StringComparison.Ordinal);
    }
}
