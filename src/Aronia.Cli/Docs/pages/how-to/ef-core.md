# Query published content from EF Core

Join published entries with your own tables in one SQL statement through your DbContext.

> **At a glance**
>
> The EF Core bridge is a read-only bridge for application screens, reports, and internal APIs running inside the Aronia host. It supports PostgreSQL and SQLite and leaves Aronia tables out of your EF Core migrations.
>
> - [Add Aronia to your DbContext](/docs/how-to/ef-core#add-aronia-to-your-dbcontext) with `UseNpgsql(…, x => x.UseAronia(sp))` on Aronia's database, or [on SQLite](/docs/how-to/ef-core#on-sqlite-storage) with `UseSqlite` on a separate file.
> - Store entry links as `Ref<T>` (`uuid` columns on PostgreSQL, lowercase uuid `TEXT` columns on SQLite, with no foreign key). Select `d.Entry` for full typed records, or filter and sort on fields with `d.Field(...)`: see the [EF Core bridge reference](/docs/ref/ef-core) for field translation, limits, renames, and the SQLite comparison rules.
> - Pass a `Reader` to control [visibility](/docs/how-to/ef-core#visibility-what-the-bridge-reads); it defaults to `Reader.Anonymous` and filters entries only, not `[Visibility]`\-restricted fields.
> - Keep front-end pages on the Query API or Razor `SiteReader`, because of [what the bridge leaves out](/docs/how-to/ef-core#what-the-bridge-leaves-out) such as previews, routes, and cache tags.

Applications often keep their own tables (such as orders, reviews, and bookings) beside Aronia's content. The EF Core bridge lets an EF Core `DbContext` in the host reference Aronia entries from those tables and query published content in the same SQL statement, so you can join, filter, and sort across both in a single round trip.

The bridge is read-only: entries are modified only through Aronia operations (the [Authoring API](/docs/topics/apis), admin, or plans), never via EF Core, and no Aronia tables are added to your EF Core migrations. Use this bridge for application screens, reports, and internal APIs. Front-end pages should continue reading through the [Query API](/docs/ref/query-api) or a Razor `SiteReader` for previews, URLs, and cache tags (see [What the bridge leaves out](/docs/how-to/ef-core#what-the-bridge-leaves-out)).

The bridge supports both PostgreSQL and [SQLite storage](/docs/how-to/sqlite), with a separate package for each. The examples below use PostgreSQL; queries work the same on both, and [On SQLite storage](/docs/how-to/ef-core#on-sqlite-storage) covers the SQLite setup. The [EF Core bridge reference](/docs/ref/ef-core) covers the SQLite differences.

The examples below use this model of localized articles with an optional reference to a shared author:

```csharp
public sealed partial class ShopModel : IContentModel;

[Site("main", "en", "nb")]
public sealed partial class MainSite : ISite;

[Page("article"), Localized]
public sealed partial record Article : IPage<Article>
{
    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    [MaxLength(300)]
    public string? Summary { get; init; }

    [Invariant, Filterable, Sortable]
    public required DateOnly PublishedOn { get; init; }

    [Invariant]
    public Ref<Author>? Author { get; init; }
}

[Entry("author")]
public sealed partial record Author : IEntry
{
    [Title]
    public required string Name { get; init; }
}
```

## Install the package

Install the package for your host's storage at the same version as your other Aronia packages:

| Storage | Package | EF Core provider |
| --- | --- | --- |
| PostgreSQL | `Aronia.EntityFrameworkCore.Postgres` | `Npgsql.EntityFrameworkCore.PostgreSQL` |
| SQLite | `Aronia.EntityFrameworkCore.Sqlite` | `Microsoft.EntityFrameworkCore.Sqlite.Core` |

Both packages depend on `Aronia.EntityFrameworkCore` for their shared types. In template projects, add the version to `Directory.Packages.props`:

```xml
<PackageVersion Include="Aronia.EntityFrameworkCore.Postgres" Version="$(AroniaVersion)" />
```

Reference the package from the host project (`MySite.Cms.csproj`):

```xml
<PackageReference Include="Aronia.EntityFrameworkCore.Postgres" />
```

Add `Microsoft.EntityFrameworkCore.Design` as well if you run `dotnet ef` for your own migrations, pinning its version separately from `$(AroniaVersion)` and marking the reference `PrivateAssets="all"`:

```xml
<PackageReference Include="Microsoft.EntityFrameworkCore.Design" PrivateAssets="all" />
```

## Add Aronia to your DbContext

Your `DbContext` remains a standard EF Core context. Place your own tables in a separate schema to keep them isolated from Aronia's `aronia` schema:

```csharp
using Aronia;
using Microsoft.EntityFrameworkCore;

public sealed class Review
{
    public int Id { get; set; }
    public Ref<Article> Article { get; set; } = null!;   // a uuid column
    public int Rating { get; set; }
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Review> Reviews => Set<Review>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("shop");
        modelBuilder.Entity<Review>().ToTable("reviews");
    }
}
```

Register the context in `Program.cs` and pass `UseAronia(sp)` inside `UseNpgsql`:

```csharp
using Aronia.EntityFrameworkCore;

builder.AddAronia(cms => cms
    .UsePostgres(connectionString)
    .AddContentModel<ShopModel>()
    .AddSite<MainSite>());

builder.Services.AddDbContext<ShopDb>((sp, o) => o.UseNpgsql(connectionString, x => x.UseAronia(sp)));
```

`AddDbContextPool` works the same way. `UseAronia` requires the host's `IServiceProvider` so it can read the content model and Aronia's schema name, which carries four requirements:

- **Host-only execution.** The `DbContext` must run inside the Aronia host with `AddAronia`. Separate applications should query the Query API instead.
- **Matching storage.** `UseAronia` from the PostgreSQL package rejects a SQLite host, and vice versa.
- **Same database.** On PostgreSQL, the context's connection string must point to the same PostgreSQL database as Aronia so SQL queries can join both schemas.
- **Read access to Aronia's read model.** On PostgreSQL, the bridge queries `published_documents` and calls `visibility_admits` in Aronia's schema (`aronia` by default). Using the host's database user grants this automatically; if your context connects as a separate user, grant read access from the owner of Aronia's tables:

```sql
GRANT USAGE ON SCHEMA aronia TO shop_app;
GRANT SELECT ON aronia.published_documents TO shop_app;
```

Do not replace the bridge's services with `ReplaceService` or an extension after `UseAronia`: this makes `Published<T>` throw an `InvalidOperationException` naming the replacement.

> **Warning: Do not publish the bridge host with PublishAot**
>
> The bridge builds types and queries at runtime, so it does not run trimmed or as [native AOT](/docs/how-to/native-aot). Publish this host without `PublishAot`.

## Refer to entries from your own tables

A `Ref<T>` property on your entity maps to a `uuid` column. It behaves as a scalar property rather than an EF navigation, and supports comparisons, joins, and indexes as a `uuid`:

```csharp
db.Reviews.Add(new Review { Article = new Ref<Article>(articleId), Rating = 5 });
await db.SaveChangesAsync();
```

By design, there is no foreign key into Aronia's schema: deleted entries can be restored, entries created in a [changeset](/docs/topics/changesets) disappear if the changeset is abandoned, and a [synced](/docs/topics/sync) database may not include every entry. Rows referencing an unpublished entry simply do not match in joins. If you want to clean up your own rows when entries are removed, write an [event handler](/docs/topics/event-handlers) for `entry.unpublished` or `entry.deleted`.

## Query published content

Call `db.Published<T>(site, locale)` to query published documents of `T` using standard `IQueryable` operators:

```csharp
var articles = await db.Published<Article>(MainSite.Definition, "en")
    .Where(d => d.Field(a => a.PublishedOn) >= new DateOnly(2027, 1, 1))
    .OrderByDescending(d => d.Field(a => a.PublishedOn))
    .Select(d => new { Id = d.Id.Id, Heading = d.Field(a => a.Heading), d.Locale })
    .ToListAsync();
```

Pass the site's generated definition (`MainSite.Definition`) so the compiler and IDE refactoring track it. When the site is known only at runtime, pass its string ID instead: `db.Published<Article>("main", "en")`. Both overloads throw `ArgumentException` if the host does not serve the site, the site lacks that locale, or the type is excluded from the site by `[AllowedIn]`.

Each row returns a keyless, untracked `PublishedDocument<T>`:

| Property | What it is |
| --- | --- |
| `Id` | The entry ID as a `Ref<T>`, for joining with your own `Ref<T>` columns. |
| `SiteId` | The site ID, or `null` for a shared entry (one document per locale serves every site). |
| `Locale` | The document's locale: the requested locale, or the first live locale in its fallback chain. |
| `Visibility` | Who can see the entry: `public`, `signedIn`, a group, or combined requirements (`"a|b"` for any name in one requirement, `"a&b"` for all requirements, combining the entry's own visibility, its type's minimum, and (for tree pages) ancestors' visibilities). Use `visibility_admits` instead of comparing this string directly. |
| `PublishedAt` | When it was published (`sys.publishedAt`). |
| `Document` | The raw stored JSON (`sys` and `fields`). Prefer `Field` or `Entry`. |
| `Entry` | The entry materialized as its C# type in memory. |

## Join with your own tables

Join on `Id` against your `Ref<T>` column so the database runs the entire query as one SQL statement:

```csharp
var rows = await (
    from r in db.Reviews
    where r.Rating >= 4
    join d in db.Published<Article>(MainSite.Definition, "en") on r.Article equals d.Id
    orderby d.Field(a => a.PublishedOn) descending
    select new { r.Rating, Heading = d.Field(a => a.Heading), On = d.Field(a => a.PublishedOn) }).ToListAsync();
```

Reference fields evaluate to the target entry's `Ref<T>`, so you can join across two published content types the same way. With .NET 10's `LeftJoin`, articles without an author are preserved:

```csharp
var rows = await db.Reviews
    .Join(db.Published<Article>(MainSite.Definition, "en"), r => r.Article, d => d.Id, (r, d) => new { r, d })
    .LeftJoin(db.Published<Author>(MainSite.Definition, "en"), x => x.d.Field(a => a.Author), au => au.Id,
        (x, au) => new { x.r.Rating, Heading = x.d.Field(a => a.Heading), Author = au!.Field(a => a.Name) })
    .ToListAsync();
```

> **Note: A type can hold shared entries and site entries**
>
> `Published<Author>` returns the named site's own authors and the shared ones, which have no site, so their `SiteId` is `null`. Another site's authors are left out. Earlier versions returned only the shared entries of such a type, so after an upgrade your app can get more rows.

For a complete example with a table, endpoints, and a sorted list, see [Add likes and other counters](/docs/how-to/likes-and-counters). For rows that belong to signed-in members and an authenticated API between TanStack Start and the host, see [Give members data of their own](/docs/how-to/members-data).

`d.Field(x => x.Property)` reads one field inside a LINQ query, and filters and sorts on fields match the Query API's `where` and `sort` semantics. See [EF Core bridge](/docs/ref/ef-core) for how fields translate to SQL, which field kinds can be filtered and sorted, field renames during a rolling deploy, and the limits.

## Read the whole entry

`d.Entry` materializes the entry as its C# type. Stored JSON fields are upgraded to match your current code shape (applying renamed fields and new defaults) and read by the model's generated reader, matching the Query API. During a rolling deployment with a pending schema plan, the bridge reads the currently applied model while `Entry` uses your code's shape:

```csharp
var id = new Ref<Article>(articleId);
var document = await db.Published<Article>(MainSite.Definition, "en").SingleOrDefaultAsync(d => d.Id == id);
var article = document?.Entry;
```

> **Tip: Project fields for list views**
>
> Selecting `Entry` materializes it in memory and loads the full JSON document. For list views that only need a few fields, project them with `Field` instead.

`d.Entry` and `d.Field` can differ once a stored key has gone to another field: `Field` resolves the field by key history and reads that field's value, while `Entry` reads what is stored under the key now (through your code manifest's upgrade), so on a host running an older model it can show another field's value.

Each `PublishedDocument<T>` holds no reference to its `DbContext`, so you can read `Entry` after the context is disposed.

## Visibility: what the bridge reads

- **Published content only.** Drafts, changesets, and previews are never returned, regardless of the `Reader` passed.
- **Site scoping.** Pages, singletons, and redirects return that site's documents. Any other type returns that site's documents and the shared ones, as the Query API's listings do.
- **Locale fallback.** Each entry resolves in the first locale along the requested locale's fallback chain where it is live. For example, if `nb` falls back to `en`, an article published only in English is returned in English, and `d.Locale` reports `"en"`.
- **Visibility filtering.** The optional third parameter accepts a `Reader` from `Aronia.Query`. By default, `Reader.Anonymous` admits only `public` entries. `Reader.WithGroups(groups)` admits `public`, `signedIn`, and the listed groups (matching a read token with those groups). `Reader.Preview` admits all visibilities while still reading only published documents.

```csharp
var forMembers = db.Published<Article>(MainSite.Definition, "en", Reader.WithGroups(["members"]));
```

> **Warning: Reader filters entries, not fields**
>
> Each returned document contains all stored fields, including fields marked [`[Visibility]`](/docs/topics/visibility#fields-only-some-readers-get) (which the Query API omits for unauthorized readers) and authoring-only fields. The bridge does not check a field's visibility or required permission when filtering or sorting either; check the visitor's permissions in your own code before displaying restricted fields.

## What the bridge leaves out

The bridge only reads published documents. Use the Query API (or `SiteReader` in Razor sites) when you need:

- Drafts, changesets, and previews.
- Routes and URLs.
- Reference expansion (includes) and per-field locale fallback.
- Cache tags. Pages rendered directly from bridge queries have no cache tags to purge on publish, so front-end pages should read through the Query API.

## On SQLite storage

Install `Aronia.EntityFrameworkCore.Sqlite` and point your `DbContext` at its own SQLite file:

```csharp
builder.Services.AddDbContext<ShopDb>((sp, o) =>
    o.UseSqlite("Data Source=data/shop.db", x => x.UseAronia(sp)));
```

The bridge attaches Aronia's database file read-only to each connection opened by your context, so a single SQL query can join your tables with published content. Keeping your tables in a separate file means your app's writes and CMS writes do not block each other. The bridge rejects configurations that point directly at Aronia's database file.

You can run `dotnet ef migrations add` and `dotnet ef database update` before starting the host for the first time. Until the host starts and creates Aronia's database file, calling `Published<T>` throws an error indicating that no published content exists yet.

> **Warning: Back up your own file**
>
> The `storage.backup` job backs up Aronia's database only. Configure a separate backup for your own database file.

The [EF Core bridge reference](/docs/ref/ef-core#comparing-your-columns-with-content) covers which SQLite comparisons the bridge rejects, and [the differences on SQLite](/docs/ref/ef-core#other-differences-on-sqlite) covers sort order, transactions, connections, and naming.

## Migrations and compiled models

The bridge creates no Aronia tables or migrations: `dotnet ef migrations add` ignores its `PublishedDocument<T>` entity types. If you use a compiled EF Core model (`dotnet ef dbcontext optimize`), re-run it whenever you add or remove a content entry type.

## Test it

In an integration [test](/docs/how-to/testing), configure your `DbContext` using the test host's connection string and service provider:

```csharp
await using var host = await AroniaTestHost.StartAsync<ShopModel>(cms => cms.AddSite<MainSite>());
await using var db = new ShopDb(new DbContextOptionsBuilder<ShopDb>()
    .UseNpgsql(host.ConnectionString, x => x.UseAronia(host.Services)).Options);
await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript(), TestContext.Current.CancellationToken);   // your own tables
```

On SQLite, pass the context a temporary database file of its own instead of `host.ConnectionString`.

Seed and publish content through the test host, then run your queries and assertions. Call `ToQueryString()` to inspect the generated SQL.

Source: https://getaronia.com/docs/how-to/ef-core
