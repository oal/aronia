using Aronia;
using Microsoft.EntityFrameworkCore;
using Shop.Model;

namespace Shop.Cms;

/// <summary>The app's own table: reviews of articles, with a reference to the entry as a uuid column.</summary>
public sealed class Review
{
    public int Id { get; set; }
    public Ref<Article> Article { get; set; } = null!;
    public int Rating { get; set; }
}

/// <summary>The app's DbContext: its own tables in the "shop" schema (migrated with dotnet ef), Aronia's content beside them.</summary>
public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Review> Reviews => Set<Review>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("shop");
        modelBuilder.Entity<Review>().ToTable("reviews");
    }
}

/// <summary>A pooled context with no tables of its own (AddDbContextPool).</summary>
public sealed class ReadDb(DbContextOptions<ReadDb> options) : DbContext(options);

/// <summary>
/// The compiled model hook: after `dotnet ef dbcontext optimize`, the script adds the other half of this partial method
/// (UseModel), so the same host runs once on the model built at runtime and once on the compiled one.
/// </summary>
public static partial class ModelSwitch
{
    public static DbContextOptionsBuilder Use(DbContextOptionsBuilder options)
    {
        UseCompiled(options);
        return options;
    }

    static partial void UseCompiled(DbContextOptionsBuilder options);
}
