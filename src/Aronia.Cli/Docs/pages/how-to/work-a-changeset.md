# Work a changeset

Create a changeset, make edits, preview, publish or schedule it, and abandon or trim it when it no longer fits.

> **At a glance**
>
> Use a changeset with the Aronia CLI when edits span multiple entries and must go live in one transaction. Run `dotnet aronia cs new "..." --use` to start one and route subsequent edits into it.
>
> - Run `dotnet aronia cs validate` to [validate a changeset](/docs/how-to/work-a-changeset#validate-a-changeset) before publishing, because `cs publish` stops at the first problem, while validate collects problems phase by phase.
> - [Schedule a changeset](/docs/how-to/work-a-changeset#schedule-a-changeset) to check for conflicts against earlier scheduled releases upfront; unscheduling returns it to `approved` or `open` so you can edit or fix it.
> - Unschedule before you [abandon a changeset](/docs/how-to/work-a-changeset#abandon-a-changeset): abandonment cannot be undone, leaves no checkpoint, and requires `--dry-run` plus `--confirm <token>` in scripts.
> - When you [remove an entry from a changeset](/docs/how-to/work-a-changeset#remove-an-entry-from-a-changeset) with no `parts` (or `parts` including `invariant`), an entry created inside it is deleted, and that removal is refused if other drafts in the changeset reference it (`referenced`) or pages drafted or moved under it in the changeset sit under it (`draftedChildren`).

Use a changeset when edits span multiple entries and need to be previewed together and published atomically. This guide covers creating one, making edits, previewing, publishing or scheduling it, abandoning it, removing an entry from it, and inspecting version history. The admin calls a changeset a **request**; see [Requests and review](/docs/editor-guide/review) for the same work there. For why changesets exist and how their states and approvals work, see [Drafts and changesets](/docs/topics/changesets).

## Prerequisites

You need the Aronia CLI (`dotnet aronia`). Every command is listed in the [CLI reference](/docs/ref/cli).

## Create a changeset and make edits

1. Create a changeset and switch to it:

   ```sh
   dotnet aronia cs new "Spring launch" --use
   ```
2. Make edits as usual. For example:

   ```sh
   dotnet aronia set /features heading="Everything you need"
   ```
3. Read back what you wrote:

   ```sh
   dotnet aronia get <id>
   ```

   `get` reads the current changeset for an entry it has changed or created, and the shared draft for any other. An agent with no target set reads its own changeset the same way. Pass `--shared` to read the shared draft, or `--changeset <id>` to read another changeset. `meta.changeset` in the JSON output holds the ID of the changeset that was read.

## Preview and publish a changeset

1. Preview the changeset to see the site with it applied:

   ```sh
   dotnet aronia cs preview          # generate a link showing the site with this changeset applied
   ```

   On a host serving more than one site, pass `--site <site>`. If the site has no preview address ([`Aronia:Sites:{site}:PreviewUrl`](/docs/how-to/set-up-preview)) or origin, the command prints a preview token instead of a link, unless the host renders the site itself with `AddRazorSite` alongside the CMS, in which case the preview link is on the CMS's address. For a host-per-locale site, the preview address and origin are per locale (`Aronia:Sites:{site}:Locales:{locale}:PreviewUrl` / `:Origin`, falling back to the site-level `PreviewUrl`), and the `cs preview` link uses the default locale's.
2. Open the preview link to review the site with the changeset applied.
3. Publish every change in one transaction:

   ```sh
   dotnet aronia cs publish          # publish every change in one transaction
   ```

Publishing or abandoning the current changeset also clears it as the write target. The next write goes to the shared draft, or, for an agent, to its own changeset.

If someone else published or abandoned it, a write fails with `changesetNotOpen`. Clear the target and run the write again:

```sh
dotnet aronia cs use none
```

If publishing requires approval, publishing without human approval is refused with `approvalRequired`. If the changeset was approved and then edited, or the approval was voided or the approver can no longer approve, it is refused with `approvalStale` instead. See [Drafts and changesets](/docs/topics/changesets) for the approval rules.

## Validate a changeset

> **Tip: Validate before publishing**
>
> Run `dotnet aronia cs validate` before publishing, especially when a changeset touches several entries.

```sh
dotnet aronia cs validate
```

Validation checks the same projected published state that publishing does, in phases for entries, routes, and scheduled changesets. Plain-text output prints one line per problem, naming the entry's ID (and its type when that can be resolved) or the message alone when a problem names no entry; at most the first 100 problems are listed, and when there were more, the total count is appended.

`dotnet aronia cs publish` still fails on the first problem. When a changeset has multiple entries, the error hint points you to `dotnet aronia cs validate`. See [Validation](/docs/topics/changesets#validation) for the phases, the JSON response fields, and the `pictureWithoutText` warning.

## Schedule a changeset

Schedule a changeset for a future timestamp:

```sh
dotnet aronia cs schedule --at 2027-03-01T09:00:00Z
```

Aronia validates the changeset against the projected published state at that timestamp, accounting for any earlier scheduled changesets. This surfaces conflicts when you schedule instead of when the release goes live.

To take a scheduled changeset back, unschedule it:

```sh
dotnet aronia cs unschedule
```

Unscheduling returns the changeset to `approved` if it still has a valid approval, or to `open` otherwise. A scheduled changeset that failed to publish can also be unscheduled, then fixed and rescheduled, or abandoned.

### Update a scheduled request

A scheduled changeset takes no writes. To take newer edits from the shared draft into it, run `changesets.updateScheduled`:

```sh
dotnet aronia op changesets.updateScheduled changeset=<id> --dry-run
```

It takes in the shared drafts of the changeset's entries where they differ, and schedules it again for the same time, in one transaction. The shared draft's changed fields win. `entries` limits it to some entries. By default it takes in only the parts the changeset already has, and `locales` names others. The dry run says which fields are taken in and which are replaced. Where approval is required, the changeset goes to `in_review` and keeps the time as `wantedPublishAt`. Schedule it again once it is approved.

An entry the changeset takes down is skipped with a warning, unless `locales` names it (or `locales` is omitted and `entries` names its whole entry); asking for it is refused with `badInput`. An unresolved conflict in a part being taken in is refused with `fieldConflict`.

In the admin, open the entry and choose [Update scheduled request…](/docs/editor-guide/editor#update-a-scheduled-request).

## Abandon a changeset

> **Warning: Abandoning cannot be undone**
>
> Abandoning a changeset cannot be undone and leaves no checkpoint to restore, so both users and agents must confirm it. A scheduled changeset must be unscheduled first.

In an interactive terminal, `dotnet aronia cs abandon` shows what will be removed and prompts for confirmation. In non-interactive scripts or agents, run `--dry-run` first and pass the printed token to `--confirm <token>`. Because the token is bound to the changeset's current state, any edit made in between causes confirmation to fail with `approvalStale` and requires a new dry run. Over the [Authoring API](/docs/topics/apis), calling `changesets.abandon` without a token returns `needs_confirmation`. The admin also prompts for confirmation before abandoning a changeset.

1. Run `dotnet aronia cs abandon --dry-run` to see what will be removed.
2. Run `dotnet aronia cs abandon --confirm <token>` with the token the dry run printed.

## Remove an entry from a changeset

`changesets.removeEntry` removes an entry's drafts from a changeset, and its structural changes too when no `parts` are given. Pass `move: true` to move the drafts into the shared draft instead of throwing them away. In the admin, **Remove** on the request's page keeps the edits as a draft unless you choose to throw them away. With other `parts`, only those parts are discarded.

> **Warning: Removing a new entry deletes it**
>
> If an entry was created inside the changeset and you omit `parts` (or include `invariant`), removing it deletes the entry because it exists nowhere else. Removal fails if other drafts in the changeset reference it (`referenced`) or if child pages sit under it (`draftedChildren`).

Only pages created in the changeset or moved there by environment sync can sit under an unpublished parent created in that changeset; other moves fail with `notAllowedChild` (publish the parent first, or create the child inside the changeset). Existing children can still be reordered with `after` or `before`. Removing specific non-invariant `parts` discards only those parts without triggering these checks.

Remove or reparent those dependent entries first; Aronia does not delete them automatically. To discard everything created in the changeset at once, abandon the changeset instead.

## Inspect version history and restore a version

Run `dotnet aronia history <ref>` to inspect past versions, and `dotnet aronia restore-version <ref> <version>` to bring an earlier version back as a draft (whole or per `--field`).

Drafts also capture checkpoints as you edit, protecting work in progress from accidental overwrites.

> **Note: Autosave is not a timer**
>
> When a draft already exists with pending changes, the first write in a new [`Aronia:History:AutosaveInterval`](/docs/ref/configuration#platform-surfaces) bucket (default 10 minutes) first checkpoints the draft as it last stood, unless a checkpoint already covers its last write. An interval of zero or less turns autosave off.

Checkpoints are also written on explicit saves and review requests, and on discards of parts with changed fields.

## How to check it worked

- After `dotnet aronia cs preview`, the preview link shows the site with the changeset applied (or a preview token is printed when the site has no preview address or origin, and the host does not render the site itself).
- After `dotnet aronia cs publish`, the changeset is `published` and its changes are live.
- After `dotnet aronia cs validate`, the result is `valid` or lists up to 100 problems from the first failing phase, with the total count when there were more.
- After `dotnet aronia cs unschedule`, the changeset takes edits again, in `approved` or `open`.
- `dotnet aronia history <ref>` lists the past versions of the entry.

Source: https://getaronia.com/docs/how-to/work-a-changeset
