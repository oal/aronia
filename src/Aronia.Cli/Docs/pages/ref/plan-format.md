# Plan format

Every step action and field value a plan supports, plus what aronia apply --check verifies.

> **At a glance**
>
> Step actions, field value formats, file rules, and `--check` (`plans.check`) validation behavior for YAML and JSON plans.
>
> - Each step takes one action: `create`, `set`, `move`, `unpublish`, or `delete`. See [Plan step actions](/docs/ref/plan-format#plan-step-actions) for target resolution and refused keys.
> - [Values in plans](/docs/ref/plan-format#values-in-plans) maps every field kind to its plan syntax, including references, components, rich text, assets, and blobs. [Markdown, directives, and assets](/docs/ref/plan-format#markdown-directives-and-assets) covers `@file` paths, `--files`, and refused uploads.
> - Set `publishedAt` on a `create` step to keep an original publish date. It requires `content.backdate`, cannot be in the future, and must match across all `create` steps for the same entry ([Keeping original publish dates](/docs/ref/plan-format#keeping-original-publish-dates)).
> - `--check` writes nothing and has no transaction or dry-run limit, up to `Aronia:Plans:CheckStepLimit` (50,000 by default). It exits `0` when valid or `5` on problems, and reports unchecked rules in `notChecked` ([Check a plan before applying it](/docs/ref/plan-format#check-a-plan-before-applying-it)).

A plan is a YAML or JSON document describing content steps to create, update, move, unpublish, or delete entries. For concepts and idempotency, see [Plans](/docs/topics/plans). To apply a plan, see [Import content](/docs/how-to/import-content). To write content back into a plan, see [Export content to a plan](/docs/how-to/export-content).

## Plan structure

A plan has these top-level keys:

| Key | Meaning |
| --- | --- |
| `version` | Plan format version (`1`). |
| `namespace` | A UUID, required when steps use keys. A keyed step's entry ID is the UUIDv5 of the namespace and key. |
| `changeset` | Target changeset. Takes `title` (required when the object is given), optional `description`, and optional `id` of an open changeset to write into instead of creating one. |
| `publish` | `true` to publish the changeset once every step is written and it validates. Defaults to `false`. |
| `steps` | The list of steps. |

A step takes one action (`create`, `set`, `move`, `unpublish`, `delete`) and may carry `key`, `id`, `site`, `parent`, `after`, `before`, `locale`, `fields`, `mode`, `visibility`, and `publishedAt`.

## Plan files

A plan is read as JSON when its file name ends in `.json`, and as YAML otherwise. A YAML flow collection must stay on one line, so a JSON object written over several lines goes in a `.json` file. JSON plans may include comments and trailing commas.

## Plan step actions

Each entry under `steps` declares one action:

| Action | Behavior |
| --- | --- |
| `create: <type>` | Creates or updates an entry of `<type>`. Defaults to `mode: upsert` (use `mode: create` to fail if it exists, or `mode: update` to require it to exist). |
| `set: <target>` | Updates fields on an existing entry (by `{ $key }`, `{ id }`, or a bare ID) in the given `locale`. |
| `move: <target>` | Moves a tree page under a new `parent` and/or positions it with `after` or `before`. |
| `unpublish: <target>` | Unpublishes an entry (or one `locale` variant when `locale` is set). |
| `delete: <target>` | Soft-deletes an entry in the changeset. |

A `parent` can be given as `{ $key: home }`, `{ id: "..." }`, or `{ path: "/docs" }` (pointing to an existing published page), with `{ path: "/docs", locale: "nb" }` as the per-locale form of the path parent.

A `create` step looks up a parent path in its `site`, or in the first served site you can read when `site` is omitted. A `move` step looks up the parent path in the moved page's own site, so it needs no `site`. A `move` step that names a different site is refused.

A target is an ID or a mapping with a `$key` or an `id`. A `parent` can also take `path` and `locale`, and `after` and `before` take a `$key` or an `id` only, not a path. A value of another type is refused with a JSON Pointer to it. A `locale` of `null` counts as omitted.

An unknown key on a plan, step, or target is refused before anything is written, and the error lists the valid keys. For example, `unpublish: { $key: home, locale: nb }` is refused because `locale` belongs beside `unpublish`.

## Values in plans

Each field's value in a plan matches its kind in [Field types and attributes](/docs/ref/field-types). Applying a plan resolves `$key`, `$asset`, `$blob`, and `@file` references before calling `entries.create` or `entries.update`.

| Kind | Value in a plan |
| --- | --- |
| `text`, `slug`, `enum` | `"..."` (an enum's camelCase key) |
| `number`, `boolean` | `42`, `true` |
| `decimal` | `"19.99"` |
| `date`, `time`, `instant` | `"2027-03-01"`, `"09:30:00"`, `"2027-03-01T09:30:00Z"` |
| `geo` | `{ "lat": 59.9, "lng": 10.7 }` |
| `list` | `[ ... ]` of the item's value. Items cannot be `null`. |
| `richText` | `{ "$markdown": "..." }`, `{ "$markdown": "@texts/a.md" }`, `{ "$html": "..." }`, `{ "$html": "@texts/page.html" }`, or the document itself |
| `link` | `{ "kind": "internal", "ref": { "$key": "about" }, "anchor": "team", "query": "a=1" }` or `{ "kind": "external", "href": "https://..." }` |
| `ref` | `{ "$key": "kari" }`, `{ "id": "..." }`, or the ID as a string (not `{ "$id": ... }`) |
| `refs` | `[ ... ]` of `ref` values |
| `asset` | Same as `ref`, or `{ "$asset": "@files/hero.jpg", "alt": "..." }` to create the asset inline |
| `blob` (asset entries only) | `{ "$blob": "@files/hero.jpg" }`, or `{ "sha256": "...", "name": "hero.jpg" }` (not `$asset`) |
| `object` | `{ ... }`, with its fields by key |
| `objects` | `[ { "key"?, "fields": { ... } } ]` |
| `component` | `{ "type": "quote", "key"?, "fields": { ... } }`, or `{ "type": "quote", "key"?, "ref": { "$key": "q1" } }` for a shared component |
| `components` | `[ ... ]` of `component` values |
| `json` | Any JSON, such as `{ "key": "value" }` or `[ 1, 2 ]` |

- A slug contains lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit.
- Component and plain-object item keys must be 1 to 16 characters (`a-z`, `A-Z`, `0-9`, `-`, `_`), start with a letter or digit, and be unique across every list and component in the entry's part. Omit `key` to have Aronia generate one.
- `$key` references work forward and backward within a plan.
- A `$asset`'s other properties are the asset's fields. `$key` works in a field that holds a reference, such as `{ "$asset": "@files/hero.jpg", "type": "photo", "photographer": { "$key": "kari" } }`. Text fields such as `alt` refuse `$key` both when checking and when applying. `$markdown` and `$html` work in rich-text fields, and a `$asset` inside another `$asset` is refused.
- One file has one asset entry, regardless of how many `$asset` values name it. See [Two values for one file](/docs/ref/plan-format#two-values-for-one-file).
- `@file` paths are relative to the plan's folder. `--files <dir>` changes where `$asset` and `$blob` paths are found, not where `$markdown` and `$html` paths are found.
- For a concrete example of a type, run `dotnet aronia export --type <type> --out <dir>` and inspect the generated plan.

## Lists of plain objects

An item in a list of plain objects (such as `IReadOnlyList<LinkItem>`) is written as `{ key, fields }`, like a component without a type. Put its fields under `fields`, never on the item itself. `key` is optional on new items, and Aronia generates one if omitted. Like a component's key, it must be unique within the entry's part across every list and component in that part.

```yaml
- set: { $key: home }
  fields:
    links:
      - key: docs
        fields: { label: Documentation }
      - fields: { label: Contact }      # a key is generated
```

## Keeping original publish dates

When importing content that was already published elsewhere, set `publishedAt` on its `create` step to the time it was first published:

```yaml
- create: post
  key: launch-notes
  site: main
  publishedAt: 2019-05-14T08:00:00Z
  fields:
    slug: launch-notes
    heading: Launch notes
```

The entry's first publish records that time as both `firstPublishedAt` and `publishedAt` instead of the moment the plan publishes. Listings sorted by `publishedAt` then show imported posts in their original order rather than all at the import time. Later publishes record their own `publishedAt`, while `firstPublishedAt` keeps the original time.

> **Warning: Backdating needs content.backdate, not admin's \***
>
> Backdating requires the `content.backdate` permission, which the `admin` role's `*` does not include. Add it to a role for the users or tokens that run imports (see [Security](/docs/topics/security)). The local developer has it.

- `publishedAt` cannot be later than now. To publish in the future, [schedule its changeset](/docs/topics/changesets) instead.
- Re-applying the plan remains a no-op. For an entry that was already published, `publishedAt` must match its first publish time or the step is refused. An unpublished entry accepts a new date only when the plan's own changeset created it. If it sits in the shared draft, the step is refused so it does not change outside the changeset's review. Times are kept to the microsecond.
- `publishedAt` belongs to the entry, not to one locale. Two `create` steps in one plan that give the same entry different times are refused before any write, naming both steps. Give the entry the same time on every `create` step, or omit it on the others.
- Only the first publish takes the date. Before it publishes, a preview lists the imported entry as new.
- Only the dates readers see change. The event log, change feed, and webhooks still record when the entry actually published here, so front ends and caches pick up imported content as usual.

`entries.create` in the Authoring API accepts the same `publishedAt` field, and content migration steps require the same permission. [Environment sync](/docs/topics/sync) preserves an entry's first publish date only for entries new to the target and only when the syncing actor holds `content.backdate` everywhere (a source time in the future is clamped to now).

## Markdown, directives, and assets

Rich text fields accept inline Markdown or a relative path to an adjacent Markdown file (`@texts/hello.md`). Embedded rich-text components use Markdown directives.

For content imported from another system, rich text fields also accept inline HTML or a relative path to an adjacent HTML file (`@texts/page.html` or `@texts/page.htm`). To send the literal text `@texts/page.html`, write `&#64;texts/page.html`, which HTML decodes to `@texts/page.html` (a leading backslash is stored literally). The host converts HTML on write and never stores raw HTML. Links stay external, `target="_blank"` does not set `newTab`, images are skipped, and scripts, styles, and comments produce no text. Unsupported elements and features outside a field's allow-list are unwrapped or dropped with warnings.

Internal links can target another plan entry with `aronia:$<key>` or `aronia:$<key>#<anchor>`. Links with a query string, or links to an existing entry without a plan key, use `aronia:<id>?<query>#<anchor>` because plan keys may contain `?` and key links split only on `#`. A query or anchor cannot contain `#`, whitespace, control characters, `(`, `)`, `<`, or `>`. A link that breaks that rule is left as plain text and reported as unsupported (`unsafeLink`, or `keyLink` for a key link).

```text
:::callout{tone=tip title="Good to know"}
Read [Pages and routes](aronia:$routes) for route patterns.
:::
```

Plans can reference local files relative to the plan folder and upload only blobs the host does not already hold. An asset step's blob field names its file with `{ $blob: "@files/hero.jpg" }`, which is the format `export` writes for files in `files/`. A field that takes an asset can instead create one inline with `{ $asset: "@files/hero.jpg", alt: "..." }`.

Pass `--files <dir>` to `apply` or `seed` to look up `$asset` and `$blob` paths in that folder instead of the plan's folder. Paths must be relative and stay inside the folder, with no drive letters, `..`, or symlinks pointing outside. `$markdown` and `$html` files still resolve relative to the plan's folder. The plan file cannot set this folder, so pass it on the command line.

### Two values for one file

One file maps to one asset entry, so multiple `$asset` values naming the same file write to the same entry. The last value wins:

- The first value that names the file creates the entry, using the type it specifies or the default type for the file's kind, and writes all its own fields.
- A value that updates an existing entry omits each field that a later value for the same file also sets, and uses the last value's file name. Re-applying the plan therefore changes nothing.
- A renamed field counts as the same field under both its old and new names. A localized field matches only within the same locale (a step without a locale uses the default locale).

When two `$asset` values for the same file disagree on a field, `plans.check` and `plans.apply` emit one `assetValueConflict` warning per file naming the fields and the paths of the replaced value and the last value. A field set by only one value, or a differing file name, does not trigger the warning. An unuploaded file gives no warning if the first value omits a type.

`apply` warns whenever it can compare the values. `--check` warns only when the repeated file's asset type is already resolvable (an existing entry, a named type, or an uploaded blob), so otherwise the conflict first surfaces on apply.

Once the asset entry exists, an invalid field value that a later value overrides is no longer refused on apply (`plans.check` still reports it).

### Refused file uploads

The CLI uploads a plan's referenced files before applying the plan. If the host refuses any uploads (`badUpload`, `uploadTooLarge`, or `imageTooLarge`), the CLI tries the remaining files before stopping prior to `plans.apply` with a single `usage` error using the first refusal's `reason`. The message names up to ten refused files relative to the lookup folder (the plan's folder or the `--files` folder), while `details.files` lists every refused file with its `path`, `reason`, and `message`. Nothing in the plan is applied.

Pass `--skip-refused-files` to `apply` or `seed` to skip refused files that are the sole value of an optional field, an optional field nested inside a component or plain object, or an item in a reference list. Those fields or items are omitted, with a `skippedFile` warning naming the step, JSON Pointer (such as `/steps/<index>/fields/...`, for example `/steps/0/fields/hero`), place, and file. A `set` step keeps the entry's existing value when its field is omitted. The CLI prints warnings to stderr in text output and includes them in `meta.warnings` in JSON output.

The plan is still refused (with nothing applied) for a required field, the last item of a required list, a refused file in a required list when skipping it would leave the list empty, the file of a new asset entry, a file inside rich text, a file in a field the model does not name, or a file in a value holding more than the file. `details.notSkippable` lists those locations. Only refusals of the file itself are skipped. An unreachable host, storage failure, missing permission, rate limit, or missing blob store always stops the command immediately.

Files that uploaded stay on the host, so fixing the refused files and applying again uploads only what is missing. Other errors still fail immediately.

## Check a plan before applying it

Run `dotnet aronia apply plan.yaml --check` to validate a plan without applying it. The command calls the read-only `plans.check` operation, which writes nothing, takes no locks, emits no events, and has no transaction or dry-run limit. From another tool or script, call `plans.check` with the same input.

Add `--empty` to check the plan as if there were no entries, as a seed is applied after a reset:

```sh
dotnet aronia apply seed/plan.yaml --check --empty
```

With `empty: true`, stored entries, changesets, changes, and drafts are ignored, and every key and ID must come from the plan itself. Use it for a seed plan that will run against an empty database. `aronia reset` runs this check before deleting anything and deletes nothing if the plan is invalid. `--empty` requires `--check`.

`plans.check` supports up to `Aronia:Plans:CheckStepLimit` steps (`50,000` by default) and a work budget of 1,000,000 JSON nodes plus 20 times the plan's own nodes for copied and walked values. Over the step limit or budget, it stops with `usage`/`tooComplex`, so split the plan or raise the host limit. Repeated heavy updates on a large entry can exceed the budget. If the step count is within `Aronia:Plans:DryRunStepLimit`, `dotnet aronia apply --dry-run` is an alternative for a budget-only refusal.

```sh
dotnet aronia apply seed/plan.yaml --check
```

The check catches what applying or publishing would refuse, returning the step index and a JSON Pointer to each field:

- Unknown content types, fields, or properties on a step's target. The top-level field of a nested path is checked even on stored entries (for example, `nope.deep` reports `unknownField` when `nope` is not a field).
- Wrong value shapes, patterns, formats, limits, and missing required fields. Findings that only publishing refuses (such as a missing required field) are marked `publishOnly`. They are warnings when `publish: false` (the plan stays `valid` and the CLI exits `0`) and problems when `publish: true`. `warnings` also carries advisory warnings with `publishOnly: false`, such as `assetValueConflict`, which never make the plan invalid.
- Disallowed component types or rich-text nodes, invalid Markdown, and writes to retired or renamed fields on `create`, `set`, and inside components.
- Missing or duplicate `$key` references, missing parent or neighbor keys, malformed target, `$key`, or `$asset` shapes (typed `usage` problems), `mode: update` without a key or ID, and `after` or `before` on a non-tree entry.
- Conflicting write and delete order. Writing a part after deleting or unpublishing it, or deleting or unpublishing a part after a `set` or `create` that writes fields to it, fails with `usage`/`badInput`. Unpublishing one locale leaves invariant fields and other locales writable. Deleting twice, or deleting then unpublishing, is accepted.

### Existing entries and named changesets

The check reads stored entry heads and changeset states. If an entry already exists in the target layer (or an earlier or later `create` step creates it, so `mode: update` before an `upsert` is accepted), create-only rules are skipped. Its type and site come from the stored head, existing pages may omit `site` or a required `parent`, and retired types can be upserted.

Existence and state mismatches return typed errors:

- `conflict`/`entryExists`: wrong type or `mode: create` on an existing entry.
- `not_found`/`entry`: `mode: update` on a missing entry, or writing fields, `visibility`, `after`, `before`, or `publishedAt` to a deleted entry.
- `conflict`/`entryInAnotherChangeset`: the entry exists only in another open changeset (reported as `not_found`/`entry` on `set` or `delete`).

A `create` or `update` with no fields, `visibility`, `after`, `before`, or `publishedAt` writes nothing and skips deleted, taken-down, and locale checks. Entries left in an abandoned or published changeset are treated as new for `upsert` and `create`, and missing for `update`.

For named changesets (`changeset.id`), the check reads the changeset's changes and draft part keys, ignoring entries outside the caller's sites. Deleting or unpublishing an entry created or drafted in the changeset, or writing fields to a part it deletes or unpublishes, fails with `usage`/`badInput`. Taking one locale down leaves invariant fields and other locales writable.

With `empty: true`, nothing stored is read. Existing entries, changesets, changes, and drafts are ignored, and every target, neighbor, parent, and reference must be created by the plan itself. A named changeset ID is kept for the check's rules, but its stored state is ignored.

### What `plans.check` does not verify

The result includes a `notChecked` list of things `plans.check` does not verify:

- Routes and tree placement (including allowed child types and neighbor sibling positions)
- Uniqueness against stored entries
- Plan-wide permissions (`content.write`, `content.publish`, `content.visibility`, `content.backdate`) and entry- or field-level permissions
- Stored fields the plan leaves untouched and whether a write actually changes a stored value
- Published integrity (required references staying live and visible, live children, invariant locale)
- `publishedAt` on an existing entry, blob upload status or media types, references outside the caller's grants, and whether a named changeset is still open
- Whether the actor already has as many unfinished runs as `Aronia:Plans:MaxUnfinishedRuns` allows, for a plan large enough to apply as one

Nested patch paths on stored entries whose values are not read appear in `notChecked` only when a step uses one.

With `empty: true`, `notChecked` is shorter because nothing stored is read. It still lists:

- routes and tree placement
- uniqueness between the plan's own entries
- entry and field permissions, and plan-wide permissions
- approvals
- blob uploads and media types
- unfinished runs

Stored fields, published content, references to stored entries, whether a write changes anything, `publishedAt` on existing entries, and changesets are not checked in that mode.

References to stored entries are validated for their type and site, using only entries the caller can read.

| Step kind | What the check covers |
| --- | --- |
| `create` (`upsert`, `create`, `update`) | New entries: type, site, keys, namespace, duplicate keys, placement rules, locale, `publishedAt`, `visibility`, keyed singleton keys, fields, components, rich text, Markdown, assets, and references. Existing entries: stored type and site, field updates (untouched required fields omitted), retired types, and `create`/`update` existence rules. |
| `set` | The target, its locale, its fields and references when its type is known from the plan or the stored head, the read-only rule on retired fields, required fields the step clears, and the top-level name of a nested path. A set after the same entry is deleted or unpublished is refused. |
| `move` | The target entry, that it is a tree page, that a `site` it names is the page's, and that its parent and neighbor targets exist. Tree cycles and routes are not checked. |
| `delete` | The target entry, whether the plan or named changeset created or drafts it, whether the plan already deleted it (deleting twice is accepted), and whether an earlier write in the plan or changeset draft refuses the delete. |
| `unpublish` | The target entry, its locale and variants, whether the plan or named changeset created or drafts it, and an earlier write in the plan or changeset. A later set on it is refused. |
| `publish` | Not run. Publishing's own validation (routes, uniqueness, published content staying whole, stored fields, approvals, and publish permission) is in `notChecked`. |
| Content migrations (`migrations.run`) | No plan document exists to check before the migration runs. Its generated steps pass the same rules as they apply. Apply a migration with `publish: false`, validate its changeset, and publish it. |

Local `$asset`, `$blob`, and `$markdown` files are resolved before the check. A missing file fails before anything is uploaded. `--check` does not upload files. Instead, it hashes local files and sends their SHA-256, so the host checks the plan without needing them uploaded.

`--check` conflicts with `--dry-run`, `--confirm`, `--idempotency-key`, `--no-wait`, and `--skip-refused-files`. It exits `0` when the plan is valid (even with publishing warnings) and `5` when it finds problems.

With `--json`, the result uses the `data` envelope with these fields:

- `valid`: whether the plan passed.
- `problems` and `problemCount`: up to 100 problems and the total count.
- `warnings` and `warningCount`: publishing-only findings when `publish: false` and advisory warnings.
- `notChecked`: checks skipped by `plans.check`.
- `unresolvedKeys` and `unresolvedKeyCount`: up to 100 keys no step defines and the total count (a key reported as missing is not also listed as unresolved).

The CLI text output prints each problem, publishing warning, unresolved key, and the `notChecked` list.

Path names longer than 200 characters and messages longer than 2,000 characters are truncated with `...`. An unknown field is reported once without inspecting its contents.

`plans.check` needs only the `content:read` scope. It is rate-limited like the rest of the Authoring API. MCP hosts call it through the generic operation call because plans are not curated MCP tools.

Source: https://getaronia.com/docs/ref/plan-format
