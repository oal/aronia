using System.Globalization;
using Aronia;
using Aronia.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Shop.Model;

namespace Shop.Cms;

public sealed record ReviewInput(Guid Article, int Rating);

/// <summary>The app's own API over its reviews and Aronia's published content, in single statements.</summary>
public static class ShopEndpoints
{
    public static void Map(WebApplication app)
    {
        var shop = app.MapGroup("/shop");

        shop.MapPost("/reviews", async (ReviewInput input, ShopDb db) =>
        {
            db.Reviews.Add(new Review { Article = new Ref<Article>(input.Article), Rating = input.Rating });
            await db.SaveChangesAsync();
            return Results.Ok(new { count = await db.Reviews.CountAsync() });
        });

        // Reviews joined to the published articles (a review of an article that isn't published doesn't join), and
        // left-joined to the articles' authors (a shared type), newest article first.
        shop.MapGet("/reviews", async (string? locale, ShopDb db) => await db.Reviews
            .Join(db.Published<Article>(MainSite.Definition, locale ?? "en"), r => r.Article, d => d.Id, (r, d) => new { r, d })
            // .NET 10's LeftJoin; the author is null where an article has none (au is null only in SQL, never in memory).
            .LeftJoin(db.Published<Author>(MainSite.Definition, locale ?? "en"), x => x.d.Field(a => a.Author), au => au.Id,
                (x, au) => new { x.r, x.d, Author = au!.Field(a => a.Name) })
            .OrderByDescending(x => x.d.Field(a => a.PublishedOn))
            .ThenBy(x => x.r.Id)
            .Select(x => new
            {
                article = x.d.Id.Id,
                heading = x.d.Field(a => a.Heading),
                locale = x.d.Locale,
                rating = x.r.Rating,
                author = x.Author,
            })
            .ToListAsync());

        // Filtered and sorted on fields, on the pooled context.
        shop.MapGet("/articles", async (DateOnly? since, string? locale, ReadDb db) => await db.Published<Article>(MainSite.Definition, locale ?? "en")
            .Where(d => since == null || d.Field(a => a.PublishedOn) >= since)
            .OrderByDescending(d => d.Field(a => a.PublishedOn))
            .Select(d => new { id = d.Id.Id, heading = d.Field(a => a.Heading), summary = d.Field(a => a.Summary), publishedOn = d.Field(a => a.PublishedOn), locale = d.Locale })
            .ToListAsync());

        // A direct OrderBy on a [Sortable] text field uses its stored language key ("Chapter 2" before "Chapter 10", missing last).
        shop.MapGet("/articles/sorted", async (string? locale, ShopDb db) => await db.Published<Article>(MainSite.Definition, locale ?? "en")
            .OrderBy(d => d.Field(a => a.Lede))
            .Select(d => new { heading = d.Field(a => a.Heading), lede = d.Field(a => a.Lede) })
            .ToListAsync());

        // A field without a [Sortable] key: empty values last ascending and first descending, on both storages.
        shop.MapGet("/articles/by-summary", async (bool? descending, ShopDb db) =>
        {
            var articles = db.Published<Article>(MainSite.Definition, "en");
            var ordered = descending == true ? articles.OrderByDescending(d => d.Field(a => a.Summary)) : articles.OrderBy(d => d.Field(a => a.Summary));
            return await ordered.Select(d => d.Field(a => a.Summary)).ToListAsync();
        });

        shop.MapGet("/articles/without-summary", async (ShopDb db) => (await db.Published<Article>(MainSite.Definition, "en")
            .Where(d => d.Field(a => a.Summary) == null)
            .Select(d => d.Id)
            .ToListAsync()).Select(r => r.Id).Order());

        // The entry as its C# type, read after the request's context is gone.
        shop.MapGet("/articles/{id:guid}", async (Guid id, IServiceProvider services) =>
        {
            PublishedDocument<Article>? document;
            using (var scope = services.CreateScope())
            {
                var article = new Ref<Article>(id);
                document = await scope.ServiceProvider.GetRequiredService<ShopDb>().Published<Article>(MainSite.Definition, "en").SingleOrDefaultAsync(d => d.Id == article);
            }
            if (document is null)
            {
                return Results.NotFound();
            }
            var entry = document.Entry;
            return Results.Ok(new { heading = entry.Heading, summary = entry.Summary, publishedOn = entry.PublishedOn, author = entry.Author?.Id });
        });

        shop.MapGet("/products", async (string site, decimal? price, ShopDb db) =>
        {
            try
            {
                var products = db.Published<Product>(site, "en");
                if (price is { } p)
                {
                    products = products.Where(d => d.Field(x => x.Price) == p);
                }
                return Results.Ok(await products.Select(d => new { name = d.Field(x => x.Name), price = d.Field(x => x.Price) }).ToListAsync());
            }
            catch (ArgumentException e)
            {
                return Results.Problem(e.Message, statusCode: 400);
            }
        });

        // A write transaction of the app's, held open with content read inside it, until /hold/release: the CMS goes on writing
        // meanwhile (on SQLite the app's BEGIN IMMEDIATE must not take Aronia's write lock).
        TaskCompletionSource? release = null;
        shop.MapGet("/hold", () => new { holding = release is { Task.IsCompleted: false } });
        shop.MapPost("/hold/release", () => release?.TrySetResult());
        shop.MapPost("/hold", async (ShopDb db) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Reviews.Add(new Review { Article = new Ref<Article>(Guid.NewGuid()), Rating = 1 });
            await db.SaveChangesAsync();
            var headings = await db.Published<Article>(MainSite.Definition, "en").Select(d => d.Field(a => a.Heading)).ToListAsync();
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await transaction.CommitAsync();
            return new { headings = headings.Count };
        });

        // What the bridge refuses, as a real app meets it.
        shop.MapGet("/refused/{what}", (string what, ShopDb db) =>
        {
            var articles = db.Published<Article>(MainSite.Definition, "en");
            var products = db.Published<Product>(MainSite.Definition, "en");
            try
            {
                var sql = what switch
                {
                    "decimal-sort" => products.OrderBy(d => d.Field(x => x.Price)).ToQueryString(),
                    "decimal-sum" => products.Sum(d => d.Field(x => x.Price)).ToString(CultureInfo.InvariantCulture),
                    "decimal-average" => products.Average(d => d.Field(x => x.Price)).ToString(CultureInfo.InvariantCulture),
                    "decimal-arithmetic" => products.Select(d => d.Field(x => x.Price) * 3).ToQueryString(),
                    // SQLite only: the app's rating as a decimal is other text than the price (CAST 20 is "20", EF Core writes "20.0").
                    "text-form" => db.Reviews.Where(r => products.Any(d => d.Field(x => x.Price) == r.Rating)).ToQueryString(),
                    "length" => articles.Where(d => d.Field(a => a.Heading).Length > 3).ToQueryString(),
                    "starts-with" => articles.Where(d => d.Field(a => a.Heading).StartsWith("Hello")).ToQueryString(),
                    _ => throw new ArgumentOutOfRangeException(nameof(what)),
                };
                return Results.Ok(new { refused = false, sql });
            }
            catch (NotSupportedException e)
            {
                return Results.Ok(new { refused = true, message = e.Message });
            }
        });
    }
}
