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
        shop.MapGet("/reviews", async (string? locale, ShopDb db) => await (
            from r in db.Reviews
            join d in db.Published<Article>("main", locale ?? "en") on r.Article equals d.Id
            join au in db.Published<Author>("main", locale ?? "en") on d.Field(a => a.Author) equals au.Id into authors
            from au in authors.DefaultIfEmpty()
            orderby d.Field(a => a.PublishedOn) descending, r.Id
            select new
            {
                article = d.Id.Id,
                heading = d.Field(a => a.Heading),
                locale = d.Locale,
                rating = r.Rating,
                author = au.Field(x => x.Name),
            }).ToListAsync());

        // Filtered and sorted on fields, on the pooled context.
        shop.MapGet("/articles", async (DateOnly? since, string? locale, ReadDb db) => await db.Published<Article>("main", locale ?? "en")
            .Where(d => since == null || d.Field(a => a.PublishedOn) >= since)
            .OrderByDescending(d => d.Field(a => a.PublishedOn))
            .Select(d => new { id = d.Id.Id, heading = d.Field(a => a.Heading), summary = d.Field(a => a.Summary), publishedOn = d.Field(a => a.PublishedOn), locale = d.Locale })
            .ToListAsync());

        shop.MapGet("/articles/without-summary", async (ShopDb db) => (await db.Published<Article>("main", "en")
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
                document = await scope.ServiceProvider.GetRequiredService<ShopDb>().Published<Article>("main", "en").SingleOrDefaultAsync(d => d.Id == article);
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

        // What the bridge refuses, as a real app meets it.
        shop.MapGet("/refused/{what}", (string what, ShopDb db) =>
        {
            var articles = db.Published<Article>("main", "en");
            var products = db.Published<Product>("main", "en");
            try
            {
                var sql = what switch
                {
                    "decimal-sort" => products.OrderBy(d => d.Field(x => x.Price)).ToQueryString(),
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
