# Add likes and other counters

Store visitor-updated counters in your own table, increment them safely, and list the most-liked entries.

Store visitor-updated counters (such as likes, votes, or ratings) in your own database table beside Aronia's content. This guide uses article likes as an example: you add an EF Core table, expose endpoints to increment and read counts, rate-limit writes, fetch counts in the browser, and query a "most liked" list.

You need a host with the [EF Core bridge](/docs/how-to/ef-core) configured. The examples reuse `Article`, `MainSite`, and `ShopDb` from that guide. The [EF Core bridge reference](/docs/ref/ef-core) lists how fields translate and what differs on SQLite.

## When to use your own table

Do not store visitor-updated counters as fields on an Aronia content type. Updating a content field creates a publish, which:

- Saves a new permanent version of the entry (published versions are never deleted).
- Purges cached pages that display the entry or list its content type.
- Editing an entry inside an approved [changeset](/docs/topics/changesets) drops that changeset's approval, so it must be re-approved. A publish that rebases another changeset's drafts drops its approval the same way.

Use a content field only when an editor sets the value or when it needs review, scheduling, or preview alongside the rest of the entry.

If you only want to count page views, turn on [statistics](/docs/how-to/statistics) instead of building your own table.

## 1\. Add the table

Key the table by `Ref<Article>` so each article has at most one row:

```csharp
using Aronia;
using Microsoft.EntityFrameworkCore;

public sealed class ArticleLikes
{
    public Ref<Article> Article { get; set; } = null!;
    public long Count { get; set; }
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<ArticleLikes> Likes => Set<ArticleLikes>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("shop");
        modelBuilder.Entity<ArticleLikes>(likes =>
        {
            likes.ToTable("article_likes");
            likes.HasKey(l => l.Article);
        });
    }
}
```

With `Article` as the sole key, all locales of an article share one counter. To track counts per locale, add a `Locale` property and include it in a composite key.

For an average rating, store the total sum and the rating count as separate columns, then divide when reading. That lets concurrent ratings update atomically without overwriting each other.

Create and apply the migration:

```sh
dotnet ef migrations add ArticleLikes
dotnet ef database update
```

## 2\. Add the like endpoints

Expose two endpoints: `POST /api/likes/{id}` to record a like and `GET /api/likes?id=...` to read counts for up to 100 articles at once.

Increment the count in the database with `ExecuteUpdateAsync` instead of loading the row, adding one in C#, and saving it back. A read-modify-write loses updates when two visitors click at the same time.

```csharp
using Aronia;
using Aronia.EntityFrameworkCore;
using Aronia.Query;
using Microsoft.EntityFrameworkCore;

public static class LikeEndpoints
{
    public static void MapLikes(this WebApplication app)
    {
        var likes = app.MapGroup("/api/likes").RequireCors("likes");

        likes.MapPost("/{id:guid}", async (Guid id, ShopDb db, CancellationToken ct) =>
        {
            var article = new Ref<Article>(id);
            if (!await db.Published<Article>(MainSite.Definition, "en").AnyAsync(d => d.Id == article, ct))
            {
                return Results.NotFound();
            }
            await AddLikeAsync(db, article, ct);
            return Results.NoContent();
        }).RequireRateLimiting("likes");

        likes.MapGet("/", async (Guid[] id, ShopDb db, CancellationToken ct) =>
        {
            var articles = id.Take(100).Select(i => new Ref<Article>(i)).ToList();
            var rows = await db.Likes.Where(l => articles.Contains(l.Article)).ToListAsync(ct);
            return rows.ToDictionary(l => l.Article.Id, l => l.Count);
        }).RequireRateLimiting("likes");
    }

    private static async Task AddLikeAsync(ShopDb db, Ref<Article> article, CancellationToken ct)
    {
        if (await IncrementAsync() > 0)
        {
            return;
        }
        db.Likes.Add(new ArticleLikes { Article = article, Count = 1 });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another request added the row first.
            db.ChangeTracker.Clear();
            if (await IncrementAsync() == 0)
            {
                throw;
            }
        }

        Task<int> IncrementAsync() => db.Likes
            .Where(l => l.Article == article)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Count, l => l.Count + 1), ct);
    }
}
```

Checking `Published<Article>` returns `404` for unknown or unpublished IDs, so callers cannot fill your table with bogus rows. The query checks the locale you pass and its fallback chain; if some articles are published only in another locale, check that locale as well.

By default, `Published<Article>` admits only `public` articles. For [restricted](/docs/topics/visibility) articles, verify the visitor's access first and pass a matching `Reader`, for example `db.Published<Article>(MainSite.Definition, "en", Reader.WithGroups(groups))` after the access check, with `using Aronia.Query;`.

## 3\. Rate-limit the endpoint

Aronia's built-in rate limits do not apply to your custom endpoints. Register ASP.NET Core's rate limiter and map your endpoints in `Program.cs`:

```csharp
using System.Threading.RateLimiting;

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("likes", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
app.UseRateLimiter();
app.MapAronia();
app.MapLikes();
app.Run();
```

Behind a reverse proxy, configure `Aronia:ForwardedHeaders` as shown in [Deploy Aronia to production](/docs/how-to/deploy). Otherwise every visitor appears to come from the proxy's IP address and shares a single limit.

> **Warning: Rate limiting is not one like per person**
>
> A rate limit still allows someone to like the same article repeatedly over time. To enforce one like per person, require sign-in and store one row per user and article with a unique constraint on both columns. For an example of sign-in, member tokens, and one row per member, see [Give members data of their own](/docs/how-to/members-data).

## 4\. Display the count on the page

Fetch counts from the browser instead of rendering them into the HTML. That way, the page stays cached even while the count changes. If the number has to be in the HTML, [shorten that page's lifetime](/docs/how-to/cdn#shorten-one-page-s-lifetime).

Put the article's entry ID on the button and leave the count element empty:

```html
<button type="button" data-like="0195…">Like <span></span></button>
```

Place the client script in an external file so it works under a strict Content Security Policy:

```js
const button = document.querySelector("[data-like]");
if (button) {
  const id = button.dataset.like;
  const show = async () => {
    const response = await fetch(`/api/likes?id=${id}`);
    if (response.ok) button.querySelector("span").textContent = (await response.json())[id] ?? 0;
  };
  button.addEventListener("click", async () => {
    const response = await fetch(`/api/likes/${id}`, { method: "POST" });
    if (response.ok) {
      button.disabled = true;
      await show();
    }
  });
  show();
}
```

On listing pages, fetch all visible articles in one request with repeated query parameters (`/api/likes?id=…&id=…`). Articles with zero likes are omitted from the JSON response, so default missing keys to `0`.

### Cross-origin (headless) sites

If your front end runs on a different origin from the Aronia host, call the host's full URL in `fetch` and enable CORS on the host:

```csharp
builder.Services.AddCors(o => o.AddPolicy("likes", p => p.WithOrigins("https://www.example.com").AllowAnyMethod().AllowAnyHeader()));

// after builder.Build(), before UseRateLimiter()
app.UseCors("likes");
```

The policy is attached to the original `likes` group inside `MapLikes` with `.RequireCors("likes")`. Do not create a second `MapGroup("/api/likes")` for this. If your site sends a Content Security Policy, add the host's origin to `connect-src`.

## 5\. List the most-liked articles

The [Query API](/docs/ref/query-api) cannot sort by columns in your own tables. Instead, join `Published<Article>` with `db.Likes` in the host using `LeftJoin` so articles without a row default to `0`. Add this endpoint to `MapLikes`:

```csharp
likes.MapGet("/top", async (ShopDb db, CancellationToken ct) =>
    await db.Published<Article>(MainSite.Definition, "en")
        .LeftJoin(db.Likes, d => d.Id, l => l.Article, (d, l) => new { d, Count = l == null ? 0 : l.Count })
        .OrderByDescending(x => x.Count)
        .ThenByDescending(x => x.d.Field(a => a.PublishedOn))
        .Take(10)
        .Select(x => new { Id = x.d.Id.Id, x.Count })
        .ToListAsync(ct)).RequireRateLimiting("likes");
```

The EF Core bridge does not return page URLs. Fetch the full articles by ID (up to 100 at a time) using `where[id][in]` in the Query API or `.WhereIn("id", ids)` on a Razor `SiteReader`. Because that query uses its own sort order, re-sort the returned articles in your front end to match `/api/likes/top`.

If you render this list into a cached page, its order stays stale until the cache expires or is purged. Fetch `/api/likes/top` in the browser if you need live ordering.

## Check that it worked

Send a like for a published article, then read its count:

```sh
curl -i -X POST http://localhost:5180/api/likes/<entry-id>
curl "http://localhost:5180/api/likes?id=<entry-id>"
```

- The `POST` request returns `204 No Content`.
- The `GET` request returns a JSON object mapping the entry ID to its updated count.
- A `POST` for an unknown or unpublished ID returns `404 Not Found`. The `GET` handler does not check publication: it returns `{}` for an unknown ID and the stored count for an unpublished article that has a row.
- Exceeding 20 requests per minute from the same IP returns `429 Too Many Requests`.

Open the article in the admin and check its version history: no new version was created.

## Operational notes

- Counters live outside Aronia's content model: the admin does not display them, and [environment sync](/docs/topics/sync) does not copy them.
- Unpublishing or deleting an article leaves its counter row intact, so the count survives if the article is restored. To delete rows when an entry is removed, handle `entry.deleted` in an [event handler](/docs/topics/event-handlers).
- [Restoring an earlier version](/docs/how-to/work-a-changeset) of an article does not change its counter.

Source: https://getaronia.com/docs/how-to/likes-and-counters
