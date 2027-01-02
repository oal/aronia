# Backfill or reshape content

Update published content after a model change using a typed content migration, reviewed in a changeset.

> **At a glance**
>
> Content migrations run on demand through `migrations.run` and never execute automatically at startup. Every migrated value goes through normal editor validation inside a changeset.
>
> - Skip writing a migration if you are only renaming a field; use `[RenamedFrom]` to [rename instead](/docs/how-to/content-migrations#rename-instead).
> - Keep `Migrate` synchronous and I/O-free when you [write a migration](/docs/how-to/content-migrations#write-a-migration): it reads published entries leniently (ignoring open drafts) and runs once per published locale for localized types.
> - Register the class in `Program.cs` and preview it with `--dry-run` when you [run it](/docs/how-to/content-migrations#run-it). For ordinary callers, migrations over the default 500-step limit cannot be dry-run.
> - An agent's `publish: true` dry run over the limit applies nothing and returns only a confirm token with a `notDryRun` warning. Over-limit migrations execute asynchronously in chunks on the worker.
> - Once the migration changeset is published, later runs return `alreadyApplied: true`, and you can safely delete the migration class during an [expand, migrate, contract](/docs/how-to/content-migrations#change-a-field-s-shape-expand-migrate-contract) cleanup.

Some model changes require updating existing content as well, such as populating a new required field, splitting one field into two, or converting text into a list. A content migration is a C# class that transforms one entry at a time. Aronia runs it across every published entry of that type and writes the updates into a dedicated changeset for you to review and publish.

Content migrations never modify published versions directly, and every migrated value goes through normal editor validation. This guide shows how to write, register, run, and test a migration, and how to use it in an [expand/contract](/docs/topics/schema-migrations) rollout. If you are only renaming a field, skip migrations and use `[RenamedFrom]` as shown in [Rename instead](/docs/how-to/content-migrations#rename-instead).

## Write a migration

Suppose the `Page` type adds a required `SeoTitle` field. Pages published before the change lack this field and cannot be republished until it is populated, as flagged by the schema plan's `addField` step. The following migration fills `SeoTitle` from `Heading`:

```csharp
[Page("page"), Localized]
public sealed partial record Page : IPage<Page>
{
    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    [MaxLength(60)]
    public required string SeoTitle { get; init; }

    // …
}
```

```csharp
using Aronia.Plans;

public sealed class BackfillSeoTitles() : ContentMigration<Page>("2027-03-backfill-seo-titles")
{
    public override void Migrate(Page current, EntryPlan<Page> plan)
    {
        if (string.IsNullOrEmpty(current.SeoTitle))
        {
            plan.Set(p => p.SeoTitle, current.Heading.Length <= 60 ? current.Heading : current.Heading[..60]);
        }
    }
}
```

- The string passed to `ContentMigration<T>` is the permanent migration ID. Aronia tracks applied migrations by this ID, so prefixing it with a date keeps IDs ordered and unique.
- `Migrate` receives the entry's current values and an `EntryPlan<T>` to record changes. If you record no changes, the entry is skipped. Checking whether the field is already populated ensures the migration and its dry run touch only entries that need updating.
- `Migrate` runs synchronously with no I/O; compute new values strictly from the entry's fields.

### What `Migrate` sees

> **Warning: Migrate sees published values only, not drafts**
>
> Aronia invokes `Migrate` for every live entry of the target type across all sites using its published values. Drafts are ignored, so any entry with an open draft is migrated from its published state; check the changeset diff to reconcile drafts.

- **Lenient field reading.** Entries are deserialized leniently, so a required field added after the entry was last published reads as `null` (or `0` / `false` for value types). That is why the example checks `string.IsNullOrEmpty(current.SeoTitle)` even though `SeoTitle` is declared `required string`.
- **One call per locale.** For localized types, `Migrate` runs once for each locale in which the entry is published, using that locale's values. Changes to localized fields apply to that locale, while changes to invariant fields are taken only from the first call in locale order. Always compute invariant values identically across locales.

If an entry's published data for a locale cannot be deserialized as `T` (for example, due to an incompatible value type), `Migrate` is not called for that locale. Instead, that locale appears in the result's `skipped` list with its locale and reason, and remains unchanged for that locale. Other published locales of the same entry may still be migrated.

### Record changes

`EntryPlan<T>` has two methods:

| Method | What it does |
| --- | --- |
| `Set(x => x.Field, value)` | Sets one field, specified as an inline property expression on `T`. Pass values in their stored form: text, numbers, booleans, dates, times, instants, enums, slugs, rich text, references, links, components, `GeoPoint`s, `JsonElement`/`JsonNode` values, or lists of these. |
| `Replace(value)` | Sets every field from a whole instance of `T`, such as `current with { … }`. Use it for plain objects and whole replacements: values `Set` cannot write on its own, which throw a `NotSupportedException` naming the unsupported type. |

Both methods return the plan so you can chain calls: `plan.Set(p => p.SeoTitle, …).Set(p => p.Summary, …)`.

## Register it

Register the migration on the host in `Program.cs`. The class must have a parameterless constructor, such as the primary constructor shown above:

```csharp
builder.AddAronia(cms => cms
    .UsePostgres(connectionString)
    .AddContentModel<SiteModel>()
    .AddSite<MainSite>()
    .AddContentMigration<BackfillSeoTitles>());
```

Registering a migration does not execute it; migrations never run automatically at startup.

> **Warning: Duplicate migration IDs stop the host**
>
> Registering two migrations with the same ID prevents the host from starting.

## Run it

Run migrations via the `migrations.run` operation. Start with a dry run from the CLI to preview the changes:

```sh
dotnet aronia op migrations.run migration=2027-03-backfill-seo-titles --dry-run
```

A dry run executes the migration inside a rolled-back transaction so nothing is persisted. The output lists a `set` step for every entry and locale that would change, along with any `skipped` entries. Once verified, run the migration for real:

```sh
dotnet aronia op migrations.run migration=2027-03-backfill-seo-titles
```

Over HTTP, send `POST /api/authoring/v1/migrations/{migration}/run`. Pass `{ "publish": true }` in the body to publish immediately, or `?dryRun=true` for a dry run. Running a migration requires a token with content write permission, plus `content.publish` if publishing in the same call.

The response matches the format of a [plan](/docs/topics/plans) run:

```json
{
  "changeset": "6f1d…",
  "steps": [
    { "index": 0, "action": "set", "entry": "0b6f…", "outcome": "updated", "type": "article", "key": null, "title": "A guide" },
    { "index": 1, "action": "set", "entry": "0b6f…", "outcome": "updated", "type": "article", "key": null, "title": "A guide" }
  ],
  "published": false,
  "dryRun": false,
  "run": null,
  "warnings": [],
  "skipped": [],
  "migration": "2027-03-backfill-seo-titles",
  "alreadyApplied": false
}
```

If the migration changes no entries on a first (synchronous) run, no changeset is left behind and `changeset` is `null`; re-runs into an already-open changeset reuse it, and an async run returns its changeset id in the initial `202 Accepted` response, before any chunk runs.

### Review and publish the changeset

Without `publish`, updates are staged in a changeset of kind `migration` titled `Content migration 2027-03-backfill-seo-titles`. Its ID is derived from the migration ID, so re-runs reuse the same changeset while that changeset is still `open`. A re-run when the deterministic changeset is in another state (including `in_review` or `approved`) creates a separate changeset with a generated id rather than writing into it; unschedule/reopen or abandon it first if a single changeset is wanted. [Review and publish](/docs/how-to/work-a-changeset) it like any other [changeset](/docs/topics/changesets):

```sh
dotnet aronia cs diff <changeset>       # first page of changed fields, before → after (add --all for every page)
dotnet aronia cs validate <changeset>   # validate it as publishing would
dotnet aronia cs preview <changeset>    # print a preview link/token for the changeset
dotnet aronia cs publish <changeset>
```

Publishing the changeset applies all migrated entries at once. If your approval policy requires reviews, the changeset goes through the normal approval workflow.

### Running it again

- **While its changeset is still `open`**, running the migration again writes into the same changeset. Once it leaves `open` (including `in_review` or `approved`), a re-run creates a separate changeset with a generated id instead. This lets you fix migration code, restart the host, and re-run. Entries that the updated migration no longer modifies retain changes from the earlier run; abandon the changeset if you need a clean slate.
- **Once its changeset is published**, the migration is marked as applied. Subsequent runs detect the published changeset, make no edits, and return `"alreadyApplied": true`.
- **If its changeset was abandoned**, the deterministic changeset ID is consumed, so the next run creates a new changeset. Re-runs write into that new changeset while it is open. Abandon or publish it only if you want a clean slate.

### Large migrations

Migrations with more steps than `Aronia:Plans:DryRunStepLimit` (`500` by default, counting entry+locale calls that record a surviving change; invariant changes count only from the first locale) execute asynchronously as a resumable background run on the worker. The worker processes chunks of `Aronia:Plans:ChunkSize` (`100`) and returns `202 Accepted` with the run details. By default, `aronia op` polls until completion unless you pass `--no-wait`.

If a run fails or is canceled while its changeset is still open, the same user can run the migration again to resume from the last completed chunk, provided the migration code (and hence the plan) is unchanged; changed code starts a new run. Otherwise, it starts over.

> **Note: Large migrations cannot be dry-run for ordinary callers**
>
> For ordinary callers, migrations above `DryRunStepLimit` cannot be dry-run. An agent calling with `publish: true` gets a dry run that applies nothing and returns only a confirm token with a `notDryRun` warning. Run the migration without `publish`, inspect the resulting changeset, and then publish it.

## Change a field's shape: expand, migrate, contract

Content migrations fit in the middle of a multi-step schema change when live front ends and replicas must keep running without downtime. In this example, an article's comma-separated `Tags` string is replaced by a `Keywords` list.

**1\. Expand.** Add the new field alongside the old one and deploy. The schema plan adds the new field safely while running front ends and replicas continue reading the old one.

```csharp
[Page("article"), Localized]
public sealed partial record Article : IPage<Article>
{
    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    [Invariant]
    public string? Tags { get; init; }   // "cycling, commuting"

    [Invariant]
    public IReadOnlyList<string> Keywords { get; init; } = [];
}
```

**2\. Migrate.** Populate the new field from the old one, run the migration, and publish its changeset:

```csharp
public sealed class SplitArticleTags() : ContentMigration<Article>("2027-04-split-article-tags")
{
    public override void Migrate(Article current, EntryPlan<Article> plan)
    {
        if (current.Keywords is { Count: > 0 } || string.IsNullOrWhiteSpace(current.Tags))
        {
            return;
        }
        plan.Set(a => a.Keywords, current.Tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }
}
```

Because both fields are invariant, each article is updated once from its first locale. Once published, update front ends and any other consumers to read `keywords` instead of `tags`.

**3\. Retire.** Mark the old field `[Retired]` and deploy. Existing values remain stored and readable (marked deprecated in GraphQL and generated TypeScript), while new writes to the field are blocked:

```csharp
[Invariant, Retired]
public string? Tags { get; init; }
```

**4\. Contract.** Once nothing reads the old field, delete the property and the migration code that references it. The schema plan generates a `prune` step that deletes the stored values. A `prune` with nothing stored is not destructive. One with stored values is destructive: in development it runs only when explicitly permitted via `dotnet aronia schema apply --allow-destructive`, and elsewhere only as an approved plan (`dotnet aronia schema apply --plan <approved hash>`) (see [Schema migrations](/docs/topics/schema-migrations)).

Deleting an applied migration class from your code is safe because the database retains the record that it ran.

### Rename instead

If you only need to rename a field without transforming its values, use `[RenamedFrom]` instead of writing a migration:

```csharp
[Invariant, RenamedFrom("tags")]
public string? Labels { get; init; }
```

The schema plan renames the field, and the old name remains available as a deprecated alias while the attribute is present. Write a migration only when the values themselves must change.

## Test it

Because a migration is plain C# code over typed values, you can test it against a [test host](/docs/how-to/testing): publish entries in the old shape, run the migration, and assert on the resulting values. The example below uses the starter's `Page` type and a migration that backfills its `Summary` from `Heading`:

```csharp
using Aronia.Plans;
using Aronia.Reading;
using Aronia.Testing;
using AroniaStarter.Model;
using Microsoft.Extensions.DependencyInjection;

public sealed class BackfillSummaries() : ContentMigration<Page>("2027-03-backfill-summaries")
{
    public override void Migrate(Page current, EntryPlan<Page> plan)
    {
        if (string.IsNullOrEmpty(current.Summary))
        {
            plan.Set(p => p.Summary, current.Heading);
        }
    }
}

public sealed class MigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_migration_backfills_summaries_once()
    {
        await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms => cms
            .AddSite<MainSite>()
            .AddContentMigration<BackfillSummaries>());
        var page = await host.CreateAsync(new Page { Heading = "Ride to work" }, MainSite.Definition, slug: "ride");
        await host.PublishAsync(page.Entry.Id);

        var dry = await host.ExecuteAsync(new RunContentMigration { Migration = "2027-03-backfill-summaries" }, dryRun: true);
        Assert.Equal(page.Entry.Id, Assert.Single(dry.Steps).Entry);

        var run = await host.ExecuteAsync(new RunContentMigration { Migration = "2027-03-backfill-summaries", Publish = true });
        Assert.True(run.Published);
        Assert.Empty(run.Skipped);

        var site = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main" }, cancellationToken: Ct);
        var read = Assert.Single(await site.Query<Page>().ToListAsync(Ct));
        Assert.Equal("Ride to work", read.Entry.Summary);

        var again = await host.ExecuteAsync(new RunContentMigration { Migration = "2027-03-backfill-summaries", Publish = true });
        Assert.True(again.AlreadyApplied);
    }
}
```

Pass `dryRun: true` to `ExecuteAsync` to preview the steps without persisting changes.

> **Tip: Test legacy data against staging, not a test host**
>
> Note that test hosts create entries using your current C# types, so cases like legacy values or fields missing from older published entries are hard to reproduce there. To test a migration against real production-like data, run a dry run against staging or a local database [synced](/docs/topics/sync) from it.

Source: https://getaronia.com/docs/how-to/content-migrations
