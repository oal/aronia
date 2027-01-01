# Import content

Bring existing content in with one plan, keep original publish dates, handle refused asset files, and review the result as a changeset.

> **At a glance**
>
> A single plan file can import any number of entries and assets into one changeset, and re-applying it with the same `namespace` and keys updates only drifted fields.
>
> - Put every entry in [one plan](/docs/how-to/import-content#write-one-plan-for-the-whole-import) with a permanent `namespace` UUID; changing a `key` on a step with no explicit `id` creates a new entry instead of updating the old one, and an explicit `id` wins over the key.
> - Check the plan with `dotnet aronia apply import/plan.yaml --check` ([check the plan](/docs/how-to/import-content#check-the-plan-before-applying-it)) and apply with `--no-publish` when you [apply, validate, and publish](/docs/how-to/import-content#apply-validate-and-publish), especially if approvals are required or the plan exceeds the default 500-step dry-run limit (`Aronia:Plans:DryRunStepLimit`).
> - To [keep original publish dates](/docs/how-to/import-content#keep-original-publish-dates), grant `content.backdate` (not included in the `admin` role's `*`) and use a non-future `publishedAt` consistent across locales.
> - Pass `--skip-refused-files` to [handle refused files](/docs/how-to/import-content#handle-refused-files) in optional fields or reference lists; [Refused file uploads](/docs/ref/plan-format#refused-file-uploads) lists every case. If an earlier apply left an open changeset, set `changeset: { id: ... }` to [apply again](/docs/how-to/import-content#fix-a-file-and-apply-again) into it.

Use a plan to bring existing content into Aronia from files or from another Aronia site. One plan can hold any number of entries and asset files, and it applies as a single [changeset](/docs/topics/changesets), so with `publish: false` nothing goes live until you review and publish it. This guide shows how to write or export the plan, check and apply it without publishing, handle refused files, and keep original publish dates.

## What you need

- The Aronia CLI (`dotnet aronia`).
- A token with `content:write`, plus `content:publish` whenever you publish: in the same apply or with a later `cs publish`.
- `content.backdate` if your plan sets `publishedAt`. The `admin` role's `*` does not include it; the local developer has it.

For the content types and field names of your site, see [The content model](/docs/topics/content-model). For the value syntax of each field kind, see [Values in plans](/docs/ref/plan-format#values-in-plans).

## Write one plan for the whole import

Put every entry in one plan file. A plan can have any number of steps. Large plans apply as a run in chunks of 100 steps and publish atomically at the end when the plan publishes. Only dry runs are limited to 500 steps (`Aronia:Plans:DryRunStepLimit`).

Give the plan a `namespace` (a UUID) and keep it. Each `create` step with a `key` (and no explicit `id`) gets a deterministic entry ID from the namespace and key, so applying the plan again finds the same entry and updates only fields that changed. The `changeset.title` names the changeset.

```yaml
version: 1
namespace: 6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c
changeset: { title: Import the blog }
publish: false
steps:
  - create: person
    key: team
    fields: { name: The Aronia team }
  - create: post
    key: launch-notes
    site: main
    locale: en
    publishedAt: 2019-05-14T08:00:00Z
    fields:
      slug: launch-notes
      heading: Launch notes
      publishedOn: 2019-05-14
      authors: [ { $key: team } ]
      hero: { $asset: "@files/hero.jpg", alt: A lead image }
      body: { $markdown: "@texts/launch-notes.md" }
```

A `$key` reference points to an entry the same plan creates, forward or backward. `@texts/launch-notes.md` reads Markdown relative to the plan's folder; use `{ $html: "@texts/launch-notes.html" }` instead when your source exports HTML (links stay external, images are skipped, and unsupported markup unwraps with warnings). `@files/hero.jpg` reads an asset file relative to the plan's folder, or to the folder you give with `--files`. The `publish: false` line keeps the changeset open for review. For how several `$asset` values for one file combine, see [Two values for one file](/docs/ref/plan-format#two-values-for-one-file).

### Start from an export

To see the exact shapes for your model, export content from a source environment and read the plan Aronia writes:

```sh
dotnet aronia export --type post --with-refs --published-at --out export/
```

The export sets `publish: false` and writes each step by `id`, without a `namespace` or `key`. Copy the folder, adjust the plan, and apply it in the target environment. [Export content to a plan](/docs/how-to/export-content) explains the export options, including `--with-refs` and `--published-at`, and how to write CMS edits back into an existing plan.

### Plans in JSON

Name a JSON plan with a `.json` extension. Aronia reads files ending in `.json` as JSON and all other files as YAML. YAML flow collections must stay on one line, so a JSON object written over several lines needs the `.json` extension. JSON plans may include comments and trailing commas. See [Plan files](/docs/ref/plan-format#plan-files).

## Keep original publish dates

When imported posts were already published elsewhere, put `publishedAt` on each `create` step with the time they first went live. The entry's first publish records that time as `firstPublishedAt` and `publishedAt`, so listings keep their original order instead of sorting every imported post at the import date. Later publishes record their own time and keep `firstPublishedAt`; a variant first published later records its own `firstPublishedAt`.

It needs `content.backdate` (the `admin` role's `*` does not include it; the local developer has it), the time cannot be later than now, and every `create` step for the same entry must give the same time. [Keeping original publish dates](/docs/ref/plan-format#keeping-original-publish-dates) covers re-application and the remaining rules.

## Put asset files in another folder

`$asset` and `$blob` values resolve paths against the plan's folder by default. If the asset files live somewhere else, pass `--files <dir>` to `dotnet aronia apply` (or `dotnet aronia seed` for the project's seed plan):

```sh
dotnet aronia apply import/plan.yaml --files original-site/images --no-publish
```

With `--files`, `$asset` and `$blob` paths are looked up in that folder instead of the plan's folder:

- `$markdown` and `$html` files (`@texts/...`) stay relative to the plan's folder.
- The plan file cannot set the files folder; pass `--files` on the command line.

> **Warning: Paths must stay inside the files folder**
>
> Paths must be relative and stay inside the folder: no leading `/`, no drive letter, no `..`, and no symbolic link that resolves outside the folder.

A missing or non-directory `--files` folder fails with `fileNotFound` before anything is applied.

## Check the plan before applying it

Check the plan before applying or uploading anything. `--check` validates types, fields, values, components, rich text, Markdown, keys, and references without writing, taking locks, or starting a transaction:

```sh
dotnet aronia apply import/plan.yaml --check
```

It exits `0` when the plan is valid and `5` when it finds problems, and lists what it did not check. See [Check a plan before applying it](/docs/ref/plan-format#check-a-plan-before-applying-it) for the checks, limits, and how to call `plans.check` from another tool.

## Apply, validate, and publish

Apply any plan file with [`dotnet aronia apply`](/docs/ref/cli) `<plan>` (or `dotnet aronia seed` for the project's default seed plan configured in `aronia.json`):

```sh
dotnet aronia apply seed/plan.yaml --dry-run      # preview every step in a rolled-back transaction
dotnet aronia apply seed/plan.yaml --no-publish   # stage as an open changeset for review/approval
```

`--no-publish`, or `publish: false` in the plan, keeps the plan's changeset open instead of publishing it. `--no-publish` overrides `publish: true` in the plan file.

The changeset gets its name from `changeset.title` in the plan. When you apply the same plan again and again, as with a seed, pass `--title` (and `--description`) to `apply` or `seed` to say what changed this time. Otherwise every changeset in the admin has the same name:

```sh
dotnet aronia seed --title "Add the shipping guide"
```

A changeset the plan already writes into (`changeset.id`) keeps its own title. Both `apply` and `seed` take `--files <dir>` and `--skip-refused-files` (see [Markdown, directives, and assets](/docs/ref/plan-format#markdown-directives-and-assets)). `seed` also takes `--if-empty` to skip when the database has any entries.

Apply with `--no-publish`, then validate, diff, preview and publish the changeset:

```sh
dotnet aronia apply import/plan.yaml --no-publish
dotnet aronia cs validate <changeset>
dotnet aronia cs diff <changeset>
dotnet aronia cs preview <changeset>
dotnet aronia cs publish <changeset>
```

Replace `<changeset>` with the ID the apply printed. Validation checks the state publishing would create, and the preview shows the site with the changeset applied. Preview includes the shared drafts by default; use `--no-shared` for the changeset over published content only. When you are satisfied, publish it, or request a review and let an approver publish it. See [Work a changeset](/docs/how-to/work-a-changeset).

> **Warning: A large publishing plan keeps written chunks**
>
> If publishing requires human approval, a plan with `publish: true` within the dry-run limit fails with `approvalRequired` and saves nothing. A larger publishing plan keeps the chunks it already wrote in an open changeset when its final publish is refused.

Steps can be in any order: a page's step can come before its parent's. If a page depends on a chain of more than 100 parents that all come later in the plan, Aronia refuses the plan with `tooComplex`, so put parents first in very deep trees.

Each step in a plan's answer names the entry it touched: `index`, `action`, `entry`, `outcome`, and, when known, `type`, `key` (when the plan gives one) and `title` (the title listings show, read after all steps and before publishing). `title` is `null` when the entry's type is unknown, its site is not readable, or the title is personal data the caller may not see. `dotnet aronia apply --dry-run` prints one line per changed step, for example:

```text
  3: delete article 'Old news' (old-news) 0b6f8a1c-5b26-4a0e-9d3a-1c2b3d4e5f60 deleted
```

### Large imports

When a plan has more steps than `Aronia:Plans:DryRunStepLimit` (default 500), Aronia applies it asynchronously in transactional chunks of 100 steps (`Aronia:Plans:ChunkSize`) and publishes atomically at the end. A plan large enough to run in chunks lists no steps in its answer or result: it reports outcome counts and its changeset.

Pass `apply --no-wait` to detach immediately; `seed` has no `--no-wait` and always follows the run to completion. If a run fails or is canceled midway, re-applying the same plan resumes from its last checkpoint. The title and description count as part of the plan, so pass the same `--title` and `--description` as before. Each actor can have five unfinished runs at a time (`Aronia:Plans:MaxUnfinishedRuns`); starting another fails with `tooManyRuns`.

### Incomplete-field warnings

Applying a plan without publishing also warns about fields left incomplete. After all steps run, Aronia checks the final state of each entry and locale the plan touched and reports every `requiredMissing` and publish-time field validation problem in the final state, pointing to `/steps/{index}{pointer}` on the last step that wrote that entry and locale. If a later step fills the field, no warning is emitted. Publishing plans skip these warnings because publish validation already rejects incomplete content.

Both checking and applying a plan warn `assetValueConflict` when two `$asset` values for one file differ in a field. See [Two values for one file](/docs/ref/plan-format#two-values-for-one-file).

Each result returns at most 100 warnings and ends with a `moreWarnings` entry holding the remaining `count`. For large plans that run in chunks, chunk warnings are accumulated and reported once in the completed run's result, capped the same way, and `assetValueConflict` is reported once at the end. The CLI prints warnings to stderr, and JSON output includes them in `meta.warnings`.

### Applying into an existing changeset

Applying a plan into an existing open changeset (using `changeset.id`) returns an `unnamedEntries` warning for entries created in that changeset that no step of the plan names or touches. For example, renaming a `$key` leaves the old entry's draft in the changeset, and removing a step leaves behind the entry it created. Edits to entries that already existed before the changeset do not warn. The plan still applies as normal and removes nothing.

The warning includes `count` (the total) and `entries` (the first 10 IDs), and its message lists each entry by type and ID only. Run `dotnet aronia cs show <id>` to inspect the changeset with titles you have access to, and `dotnet aronia op changesets.removeEntry changeset=<id> entry=<entry>` to remove an entry. A dry run returns the same warning, and a chunked run reports it once at the end.

### Replacing a failed run's changeset

Editing a plan to fix a failed step creates a different plan. When the failed or cancelled `plans.apply` run's changeset is untouched plan output of the same actor, applying the corrected plan abandons that changeset first and applies from step 0 in its own new changeset. A key or field you removed is therefore not published.

The changeset is untouched when all of these hold:

- It is still open at version 1.
- Its only author is that actor.
- It has no live lease and no saved version.
- No queued or running run names it.
- Nobody edited it after the run failed.

If the changeset was edited, or is otherwise not replaceable, the apply is refused with `entryInAnotherChangeset`, which names the changeset in its `changeset` field. Either abandon it first (`dotnet aronia cs abandon`, which removes every entry created in it), or target it at the top of the fixed plan with `changeset: { id: <changeset>, title: <title> }`.

A failed run that is refused with a problem and wrote nothing deletes the empty changeset it made, with a `changeset.abandoned` event. The changeset stays when recording the failure is refused (for example, the actor was disabled or its token was revoked), and for a cancelled run, a run given up as `runInterrupted`, or an unexpected internal error; applying the same plan again resumes it.

### Dry runs on large plans

A plan larger than `DryRunStepLimit` cannot be dry-run because its steps are not applied until the run starts, so a dry run fails with `usage`/`notSupported`.

The exception is an agent's dry run of a plan that publishes, which it needs for the confirm token. In that case, nothing is applied, no steps are listed, and the result includes a `notDryRun` warning with the step `count` (printed on stderr by the CLI, or in `meta.warnings` in JSON).

Both the warning and the refusal name `aronia apply --check` and `plans.check` as the way to check a large plan. To check a large plan before publishing, run `dotnet aronia apply plan.yaml --check` (no transaction and no dry-run limit; the check step cap applies), then apply it with `--no-publish`, validate its changeset, and publish it.

## Handle refused files

The CLI uploads every `$asset` and `$blob` file whose blob the host does not already hold before applying the steps. If the host refuses some uploads (`badUpload`, `uploadTooLarge`, or `imageTooLarge`), the command stops before applying anything and reports the refused files. Pass `--skip-refused-files` to omit refused files that are the sole value of an optional field (including inside components and plain objects) or an item in a reference list:

```sh
dotnet aronia apply import/plan.yaml --skip-refused-files --no-publish
```

The fields or items are omitted and the result includes a `skippedFile` warning for each one. Required fields, new asset entries, rich text, and other non-skippable locations still refuse the plan. [Refused file uploads](/docs/ref/plan-format#refused-file-uploads) lists every case, the error and warning fields, and how the warnings are reported.

## Fix a file and apply again

After you fix or replace refused files, run the same command again. Already-uploaded files stay on the host, so only missing files are sent. Applying a plan again is idempotent: within the dry-run limit, matching entries report `unchanged`, drifted fields update, and a plan that changes nothing creates no changeset. A large plan's run result carries done/total progress rather than per-step outcomes. If a run leaves no drafts or changes in a changeset it created itself, Aronia deletes that changeset and emits `changeset.abandoned`; any other changeset stays.

If an earlier apply left an open changeset and you want the fixed plan to write into it, give that changeset's ID at the top of the fixed plan:

```yaml
changeset: { id: 6f1d2c3b-4a5e-4f70-8a9b-0c1d2e3f4a5b }
```

Otherwise, running the command again starts a new changeset, unless the open changeset is untouched plan output of a failed or cancelled run by the same actor: then the fixed plan abandons it first and applies from step 0 in a new changeset. Any `create` step for an entry that exists only in an open changeset that cannot be replaced is refused with `entryInAnotherChangeset` and names that changeset. See [Replacing a failed run's changeset](/docs/how-to/import-content#replacing-a-failed-run-s-changeset) and [Applying into an existing changeset](/docs/how-to/import-content#applying-into-an-existing-changeset) for the details.

### Change a key

> **Warning: Changing a key creates a different entry**
>
> An entry's ID is derived from the plan's `namespace` and the step's `key`. Changing a key in a plan creates a different entry, leaving the old entry behind.

While an import is still an open changeset, remove the old entry with `changesets.removeEntry` (**Remove** on the request's page in the admin, with **Discard edits**). [Work a changeset](/docs/how-to/work-a-changeset) explains how removal behaves and when it is refused. Then apply the fixed plan into the same changeset, or publish or abandon the changeset and apply again.

## Check that it worked

- `dotnet aronia cs validate <changeset>` reports `valid`, and `dotnet aronia cs diff <changeset>` lists the imported entries and fields.
- `dotnet aronia cs preview <changeset>` shows the imported pages with the changeset applied, and by default the shared drafts too; use `--no-shared` for the changeset over published content only. After `dotnet aronia cs publish <changeset>`, they are live with their original publish dates when `publishedAt` was set.
- Within the dry-run limit, re-applying a plan that changes nothing reports every step as `unchanged` and leaves no changeset. A large (over-limit) run keeps a changeset that holds drafts even if they repeat the shared drafts, and its result carries done/total progress rather than per-step outcomes.
- With `--skip-refused-files`, check the `skippedFile` warnings, fix those files, and apply again to fill the fields.

Source: https://getaronia.com/docs/how-to/import-content
