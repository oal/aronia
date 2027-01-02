# Plans

A portable YAML format for seeding, importing, and exporting content as a single changeset.

> **At a glance**
>
> A plan declares content changes in YAML or JSON and applies them in one changeset. A keyed step's entry ID is a deterministic UUIDv5 from the plan's `namespace` and key, so re-applying a plan updates only drifted fields.
>
> - Run `dotnet aronia apply` (or `dotnet aronia seed`) with `--dry-run` to preview or `--no-publish` to keep the changeset open; [Import content](/docs/how-to/import-content) covers apply commands, large runs, and failed runs.
> - [Plan format](/docs/ref/plan-format) lists every step action and value, original publish dates, Markdown and asset files, and what `--check` verifies before you apply.
> - `publish: true` publishes the changeset when every step validates; `publish: false` (the default) or `--no-publish` keeps it open for review ([how a plan applies as a changeset](/docs/topics/plans#how-a-plan-applies-as-a-changeset)).
> - Use [Export content to a plan](/docs/how-to/export-content) to serialize entries into a plan, or `--into seed/plan.yaml` to write CMS edits back into your seed.

A **plan** is Aronia's portable YAML or JSON format for declaring intended content changes: seeding new environments, running imports, exporting content, and writing test fixtures. Plans apply as a single [changeset](/docs/topics/changesets), so nothing goes live until every step validates and publishes together. For a walk-through of an import, see [Import content](/docs/how-to/import-content).

```yaml
version: 1
namespace: 5d0f7a3e-2c81-4b6a-9e47-8b1f6c3d2a95
changeset: { title: Seed the blog }
publish: true
steps:
  - create: frontPage
    key: home
    site: main
    locale: en
    fields:
      slug: home
      name: Loose Ends
      heading: Weekend projects, finished or not
      intro: Mostly bread, garden beds, old chairs and long walks.
  - create: category
    key: outdoors
    site: main
    locale: en
    parent: { $key: home }
    fields:
      slug: outdoors
      heading: Outdoors
      intro: Walks, weather and nights under canvas.
  - create: author
    key: marcus
    fields: { name: Marcus Bell, bio: "Marcus Bell repairs things, then goes for a walk." }
  - create: post
    key: lake
    site: main
    locale: en
    fields:
      slug: the-long-way-round-the-lake
      heading: The long way round the lake
      summary: "Eleven kilometres, one thermos and nobody else on the path."
      publishedOn: "2025-12-28"
      category: { $key: outdoors }
      author: { $key: marcus }
      body: { $markdown: "@texts/lake.md" }
```

The example creates a front page, a category under it, an author, and a post that references both, with its body read from a Markdown file. `version` is the format version, `namespace` is the UUID keys derive their entry IDs from, `changeset` names the changeset, `publish` says whether to publish it, and `steps` holds one action per entry. [Plan format](/docs/ref/plan-format) lists every top-level key, step action, value and file rule.

## Idempotent re-application

Each keyed step's entry ID is a deterministic UUIDv5 computed from the plan's `namespace` and the step's `key` (or an explicit `id` when provided). Re-applying a plan locates every existing entry for a keyed or `id`\-bearing step and updates only the fields that drifted. A `create` step with neither `key` nor `id` gets a fresh ID on every application, so it is not located on re-application and running an unchanged plan again is not a no-op for it.

A `$key` reference can point forward to an entry declared later in the file. Pages preserve the order in which the plan creates them unless you specify `after` or `before`.

Applying a plan again creates no draft or changeset for an asset referenced by multiple `$asset` values. When updating an existing asset, each earlier `$asset` value omits fields that a later value for the same file also sets, and uses the last value's file name. See [Two values for one file](/docs/ref/plan-format#two-values-for-one-file).

## How a plan applies as a changeset

`dotnet aronia apply <plan>` applies a plan file, and `dotnet aronia seed` applies the project's default seed plan from `aronia.json`, with `--if-empty` to skip when the database already has entries. Every step writes into one [changeset](/docs/topics/changesets). Its name comes from `changeset.title`, and `changeset: { id: … }` at the top of a plan writes into that existing open changeset instead.

The plan's `publish: true` publishes the changeset once every step is written and validates. `publish: false` (the default), or `--no-publish` on the command line, keeps the changeset open so you can validate, preview and publish it yourself. A plan that changes nothing creates no changeset. A large plan applies as a resumable run instead of in one transaction.

For the apply commands, large runs, warnings and failed runs, see [Import content](/docs/how-to/import-content). To check a plan without applying it, see [Check a plan before applying it](/docs/ref/plan-format#check-a-plan-before-applying-it). To write content back into a plan, see [Export content to a plan](/docs/how-to/export-content).

Source: https://getaronia.com/docs/topics/plans
