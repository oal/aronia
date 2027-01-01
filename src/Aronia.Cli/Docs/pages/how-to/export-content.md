# Export content to a plan

Export entries to a portable plan folder, or write CMS edits back into an existing seed plan and its Markdown files.

> **At a glance**
>
> `dotnet aronia export` serializes entries into a plan folder for another environment, or updates an existing seed plan in place with `--into`.
>
> - Exporting with `--type`, `--with-refs`, or `--out` writes `plan.yaml` and `files/` with `publish: false`, so applying it opens a changeset for review. Pass `--published-at` to preserve each entry's original publish time ([Export entries to a plan](/docs/how-to/export-content#export-entries-to-a-plan)).
> - `--into seed/plan.yaml` updates a key-based plan in place without rewriting unchanged parts, keeping existing formatting and comments ([Updating an existing plan with `--into`](/docs/how-to/export-content#updating-an-existing-plan-with-into)).
> - `--into` rewrites only changed fields, preserves `$asset`, `$markdown`, and text files, and keeps existing file splits intact ([How `--into` compares and rewrites fields](/docs/how-to/export-content#how-into-compares-and-rewrites-fields)).

Use `dotnet aronia export` to write entries from a running site into a plan folder that you can apply in another environment. You can also pass `--into` to update an existing plan in place so CMS edits flow back into your seed and its Markdown files. See [Plan format](/docs/ref/plan-format) for the plan format and [Import content](/docs/how-to/import-content) to apply a plan.

## What you need

- The Aronia CLI (`dotnet aronia`), signed in to the environment you export from.
- `content.visibility` wherever you apply a plan that sets visibility, because the export writes each entry's own [visibility](/docs/topics/visibility).

## Export entries to a plan

[`dotnet aronia export`](/docs/ref/cli) writes existing content into a plan folder containing `plan.yaml` and published asset files under `files/`, including restricted assets. If a published asset has a replacement file in its shared draft, the export reads that file from the Authoring API and includes it without printing any signed URL. A failed export leaves the output folder unchanged, adding no files and modifying none.

The exported plan sets `publish: false`, so applying it opens a changeset for review:

```sh
dotnet aronia export --type post --with-refs --out export/
```

Name entries by ID, path, or URL, using the same formats `dotnet aronia get` accepts. If you name the same page more than once, or in more than one form, Aronia exports it once.

Pass `--with-refs` to include referenced entries and their parents. This flag does not include route mounts, so for a mounted collection you must also export the whole site or name the mount page and settings explicitly. Pass `--published-at` to write each published entry's earliest locale publish time into its `create` step as `publishedAt`, so the copy [keeps its dates](/docs/ref/plan-format#keeping-original-publish-dates). With `--into`, existing `publishedAt` values stay as written unless you pass `--published-at`.

Each `create` step includes the entry's [visibility](/docs/topics/visibility) when it is not public, and pages appear in tree order regardless of publish status. If an entry has no variant in the site's default locale, its `create` step uses its first available locale in site order.

With `--into`, a `create` step keeps its locale while the entry still has a variant in that locale. Otherwise, it switches to the entry's first available locale while preserving unchanged field formatting and existing `set` steps. Visibility and field values come from shared drafts, excluding changes held only in a changeset. Applying a plan with `visibility` requires `content.visibility`, and omitting `visibility` leaves current visibility unchanged.

Because a plan applies into a changeset that cannot see shared drafts, applying an export back to its source environment proposes only the shared drafts and changes nothing else.

With `--into`, rich-text internal links export as `aronia:$key` or `aronia:$key#anchor` when the target has a linkable key in the plan. A key is linkable when it contains no `#`, whitespace, control characters, `<`, `>`, `\`, `(`, `)`, `[`, `]`, backtick, or `|`. Otherwise, internal links export as `aronia:<id>`. Links with a query string or targeting an unkeyed entry export as `aronia:<id>?<query>#<anchor>`. With `--out`, rich text exports as JSON documents referencing IDs because `--out` plans have no keys or `namespace`.

## Updating an existing plan with `--into`

`dotnet aronia export --into seed/plan.yaml` updates an existing key-based plan in place without rewriting unchanged parts.

If any value in the plan has the wrong type, such as `steps` not being a list, the command returns `badPlan` with the file location without fetching or writing anything. Unknown properties are preserved automatically, and any unrecognized property on an unrewritten step produces a warning noting its location.

On a full export (no refs, `--type`, or `--site`), `--into` removes steps for deleted entries. Other unexported steps, such as entries outside your grants or entries that exist only in open changesets, stay in place with a warning naming their locations and reason. Partial `--into` exports leave unexported steps untouched without warning.

Existing steps keep their positions, including `set` steps placed before their `create` step because the host creates plan entries before running steps. The one exception is a `set` step for an image created only via `$asset` that appears before its first `$asset` step. That step moves right after the first `$asset` step. New `set` steps go right after their `create` step, new entries append at the end, and sibling `create` steps reorder to match the page tree. Visibility-only `set` steps stay without `fields`.

Rewritten steps keep `after` and `before` while sibling adjacency still holds, and they update visibility. A path-based `parent` stays while it still resolves to the same parent, or switches to a key or ID otherwise. Existing `move` steps stay while `parent` (key, ID, or path) and `after`/`before` (key or ID) still match. Otherwise, `--into` removes the `move` step with a warning and records the placement on `create`. Unexported `move` steps stay untouched.

## How `--into` compares and rewrites fields

`--into` evaluates writers in final step order across an entry's steps, and across an image's `$asset` values and `set` steps. A value's writers cover visibility, fields, and for images, `blob` with its name and focal point.

The first segment of a key identifies its field, matching `RenamedFrom` aliases, and dotted or keyed paths update nested parts. Localized fields target the step's locale, or the site's default locale when omitted. Invariant fields target the invariant part. Later whole-field writes replace earlier ones, while path writes update only their nested part.

Aronia compares values in their stored form:

- Matching values stay as written, preserving formatting, comments, and directives (`$key`, `$asset`, `$markdown`, `$blob`, `@files`). Rich text compares against the stored document, including constructs that produced warnings. Rejected text never matches.
- Missing values and `null` compare equal, and a `null` list compares as `[]`.
- Numbers compare by value, decimals compare without trailing zeros, and timestamps compare in canonical form.
- Links compare without leading `#` or `?` and with empty parts omitted. Old enum names compare as current keys, references as canonical GUIDs, blob hashes in lowercase, and text without preview marks.
- JSON fields compare exact values and rewrite in full at every depth.

### Rewriting changed fields

When a field's combined writers match the site, every writer stays as written. When they differ, `--into` rewrites only what changed:

- If the last writer sets the whole field, that writer gets the new value and earlier writers stay.
- If path writes follow the last whole value, or no writer sets the whole field, the last writer receives the whole field and path keys for that field are removed in that locale. A step never holds both a path and the whole field for the same field.
- Fields with no existing writer are added to the `create` step (for its locale and invariant part), to the last writer of that locale, or to a new `set` step after `create`. For images, they go into the last `$asset` value or a new `create` step.
- Default-valued fields are omitted unless already written in the plan. Withheld image fields keep the plan's value with a warning. Withheld fields on other entries keep the plan's value silently.
- Multi-site plans, duplicate `set` steps, and `set` steps in a different locale from `create` follow the same rule.

Top-level renamed fields (`RenamedFrom`) keep their earlier key on entries, `$asset` values, and image `set` steps whether changed or not, unless the whole key matches a computed value. Nested renamed fields inside objects, components, lists, and dotted paths rewrite to their current keys even when unchanged so the plan applies cleanly.

## Assets, rich text, and lists with `--into`

An asset's blob keeps its `$blob` path while its hash matches, and a new file writes a new `$blob` reference. Files download only when a new blob is written. Unchanged `{ sha256, name }` blobs and blobs replaced by a later `set` step leave local files untouched, and reused files never warn about unpublished or restricted assets. An explicit `{ sha256 }` without a name compares against the upload's name, and withheld blobs keep the plan's value.

Unchanged `$asset` values and matching image `set` steps stay as written. Moving or duplicating an asset reference copies its first `$asset` form, omitting localized fields if the target step uses a different locale.

Only the final visibility writer is updated, or `create` receives visibility if it is non-public and unwritten. Plans with conflicting visibility steps keep them as written. A `set` step before `create` stays before it, and `create` receives any changed value.

### Images created only with `$asset`

Images created solely via `$asset` directives follow the same writer rule across their `$asset` values and `set` steps.

A `set` step carrying `blob` writes the file bytes, name, and focal point. Otherwise, a renamed blob updates a named `$asset` value. Existing local files matching the stored hash are reused without re-downloading.

The export adds a dedicated `create` step and turns uses into `$key` references when a change cannot be expressed by existing writers, when no remaining step creates the image, or when an earlier step references the image by ID (`{ id: … }`), `$key` (`{ $key: "asset:<hash>" }`), or a rich-text Markdown link (including nested links). Untyped `$asset` values and `set` steps on `$asset`\-only assets scan internal links across the fields of every asset type, skipping fields that every type makes JSON or computes.

If you remove the last writer of an image field while another step still uses the image, `--into` moves the site's value to the last remaining writer or promotes it to `create`. Images referenced by exported entries or selected directly are also updated in their last writer, even on unexported steps. Untouched images stay as written.

Images without a default-locale variant read from their first available locale. If a host variant has no matching `create` step, `$asset`, or non-default localized field in the plan, the export warns once with the entry and locale. Top-level renamed fields keep their earlier key unless shadowed by a computed value. Nested renamed fields use their current keys.

### Rich text and list matching

Changed top-level rich text keeps its `$markdown` form (inline or in a text file) when Markdown can still represent the same document, and becomes JSON otherwise. A changed JSON document without a `$asset` directive becomes Markdown when Markdown can represent it, and stays JSON when it cannot. A JSON document containing `$asset` stays JSON, and changed nested rich text becomes JSON.

Text files are written after the plan, and only when their content changed. If two values name the same text file with different content, the command warns, keeps the file for the first value, and writes the other inline. If a value names a file already used by a nested value or an unmapped step, the command warns, leaves the file untouched, and writes the differing value inline. A text file that the plan's rules refuse on a step the export does not cover is left alone, with one warning per file noting that its links were not counted.

List items match by key first, then by equal content, then by type with the most matching fields, and finally by position. No plan item is used twice. Items matched only by position lend their `$asset` values only to references to the same asset, and lend no text file.

> **Tip: Syncing CMS edits back into your seed**
>
> Run `dotnet aronia export --into seed/plan.yaml` to write CMS edits back into a key-based seed file. Rich text updates flow back into their Markdown files, new entries receive keys, deleted entries are removed, and re-applying the seed afterward is a no-op.

## Check that it worked

- The folder holds `plan.yaml` and the exported files under `files/`, and a failed export leaves the folder unchanged.
- The exported plan has `publish: false`, so applying it opens a changeset for review instead of publishing.
- After `--into`, unchanged parts of your plan keep their formatting and comments, and re-applying the seed plan is a no-op.

Source: https://getaronia.com/docs/how-to/export-content
