# Drafts and changesets

Shared drafts for everyday edits, changesets for coordinated releases, and how both publish.

> **At a glance**
>
> Field writes land in a draft before going live, stored as a patch of only the fields you changed. Use the shared draft for quick single-entry edits, and a changeset to preview and publish multi-entry work as one atomic transaction.
>
> - Editing an entry in the admin shows [who is present and claims each field](/docs/editor-guide/together) as it changes; whole-part edit leases are advisory by default (set `Aronia:Leases:Blocking: true` to block concurrent editors).
> - Because drafts store [field-level patches](/docs/topics/changesets#field-level-patches), edits to different top-level fields on the same entry merge cleanly on publish, while edits to the same field pause with a conflict marker.
> - Changesets move through explicit [lifecycle states](/docs/topics/changesets#changeset-lifecycle) (`open`, `in_review`, `approved`, `scheduled`, `publishing`, `published`, `failed`, `abandoned`; `publishing` is listed by the API but never entered: a publish goes straight to `published`); any edit to an `approved` changeset drops its approval back to `in_review`.
> - Agent writes default to an [isolated changeset](/docs/topics/changesets#isolated-changesets-for-agents), and by default an agent client requires human approval with a step-up check to publish in `production` (set `Aronia:Approvals:AgentChangesets: true` to require approval even when a human publishes it).
> - Before publishing, [validation](/docs/topics/changesets#validation) checks entries, routes, and scheduled changesets in order; run `dotnet aronia cs validate` to see the problems from the first failing phase at once.

Every write in Aronia lands in a draft before going live. Aronia supports two drafting models: the **shared draft** and **changesets**. The admin calls them the **draft** and **requests**.

An entry's end time is not a changeset: it is set with the entry's published state. See [Publish until](/docs/topics/content-model#publish-until).

## The shared draft

Routine edits go to the **shared draft**: a single draft per entry part shared across the team and published whenever it is ready. It fits quick, everyday updates.

To prevent editors from overwriting each other in the admin, open forms broadcast **presence** and claim each field as it is modified. Fields claimed by someone else appear read-only with **Take over** available while other fields stay editable, and open screens refresh as saves arrive. Whole-part **edit leases** remain for structural actions, API clients, and agents, and are advisory by default (set `Aronia:Leases:Blocking: true` to enforce them). See [Editing together](/docs/editor-guide/together).

## Changesets

Coordinated work belongs in a **changeset**: a bundle of edits spanning multiple entries that you preview together and publish atomically. Changesets fit product launches, site-wide renames, and translation passes. To create, make edits in, preview, publish, or schedule one, see [Work a changeset](/docs/how-to/work-a-changeset).

### Changeset lifecycle

A changeset moves through explicit states:

```mermaid
stateDiagram-v2
    accTitle: The states of a changeset
    accDescr: A changeset is open, in review or approved while it takes edits. From any of these it can be published, scheduled or abandoned. A scheduled changeset is published when due, or fails. Unscheduling it, before or after it fails, lets it take edits again. A failed one can also be abandoned.
    state "Takes edits" as editable {
        [*] --> open
        open --> in_review: request review
        in_review --> approved: approve
        in_review --> open: reject
        approved --> in_review: edit
        approved --> open: reject
    }
    editable --> published: publish
    editable --> abandoned: abandon
    editable --> scheduled: schedule
    scheduled --> published: when due
    scheduled --> failed: can't publish
    scheduled --> editable: unschedule
    failed --> editable: unschedule
    failed --> abandoned: abandon
```

| State | Meaning |
| --- | --- |
| `open` | Accepting edits, entry additions, and structural changes (moves, unpublishes, deletes). A changeset in review or approved accepts them too. |
| `in_review` | Submitted with `dotnet aronia cs review`. A checkpoint is captured for every drafted part in the changeset, on the move from `open` to `in_review`, and an approval page link is produced. A reviewer approves it, or rejects it with a comment, which sends it back to `open`. |
| `approved` | Signed off by a reviewer after stepping up (passkey with user verification, or the identity provider's multi-factor sign-in). Any subsequent edit invalidates the approval and drops it back to `in_review` (`changeset.approvalDropped`). It can still be rejected, too. |
| `scheduled` | Queued for automatic atomic publication at `publishAt`. Scheduling needs the same permissions as publishing, including `content.delete` when the changeset deletes entries. It takes no edits, and its title and description are fixed. `dotnet aronia cs unschedule` returns it to `approved` if it still has a valid approval, or to `open` otherwise. |
| `published` | Live. A changeset can be published from `open`, `in_review`, or `approved` (only when approved if [approval is required](/docs/topics/changesets#isolated-changesets-for-agents)), or when its scheduled time arrives. |
| `failed` | A scheduled publish could not run. Its drafts are kept: unschedule it to reopen it, then fix and reschedule, or abandon it. |
| `abandoned` | Discarded via `dotnet aronia cs abandon`, from any state except `scheduled` and `published`. Confirmation is required from both users and scripts (see [Work a changeset](/docs/how-to/work-a-changeset)). |

> **Warning: Abandoning a changeset cannot be undone**
>
> Abandoning throws away its drafts and removes every entry created in it. Nothing is kept to restore.

The API also lists a `publishing` state, but no changeset is ever in it: a publish is one transaction, so a changeset goes straight to `published`.

Abandoning a changeset and removing an entry from a changeset are procedures in [Work a changeset](/docs/how-to/work-a-changeset).

### Changesets and sites

A changeset gets its sites from the entries it holds. If all of a changeset's entries belong to sites a limited grant cannot read, the changeset is hidden from that actor: operations naming it return `not_found`/`changeset`, and lists omit it before paging. A changeset stays visible when it has no entries, holds an entry in a readable site, holds a shared entry, or when the actor owns or wrote to it. Published and abandoned changesets keep the sites they had when they ended, which populate `sites` and the list's `site` filter.

To edit a changeset's title or description, you must own it or hold a grant with `content.write` in one of its sites. For a changeset holding only shared entries, a non-owner needs a grant without a site limit; an empty changeset needs only the operation's permission. Approving a changeset requires read access to every site it touches, or approval is refused before anything is recorded.

Other operations also hide changesets the caller cannot read:

- **Entry history:** Checkpoints and events from unseen changesets are omitted, and requesting an unseen checkpoint directly returns an unknown version error.
- **Sync and migrations:** `sync.sources` omits an unseen `pendingChangeset`, and `migrations.run` omits an unseen `changeset` when already applied. If an unseen sync changeset is still waiting, `sync.pull`, `sync.push`, and finishing return `conflict`/`syncChangesetWaiting`. If it has already ended, Aronia settles it as bookkeeping and continues the sync.
- **Runs and stored problems:** Stored results omit unseen changesets, and a stored problem about one (on a run or a failed changeset) keeps only its code, reason, title, and cause without the changeset's ID, title, owner, or time. A run's visibility follows its own changeset (`changeset` in its input, or the one its result names): when unseen, any stored problem keeps only code, reason, title, and cause, and the stored result keeps counts, booleans, codes, and step outcomes without the changeset or its entries' IDs and keys.

Scheduled publishes, runs, and webhooks keep the permissions they were created with. See [Grant limits](/docs/ref/permissions) and [Identity, access, and security](/docs/topics/security).

### Validation

Before publishing, Aronia validates the changeset's projected published state in three phases: entries, routes, and scheduled changesets. Each phase runs only if the previous phase passed, because an invalid entry would otherwise cause cascading errors in its routes and child pages.

`changesets.validate` returns every problem from the first failing phase instead of stopping at the first error. Its response includes `valid`, `problem` (the first problem), `contentHash`, `problems` (up to 100 items, each with `entry` or `null` and `problem`), and `problemCount` (the total). All field problems on an entry are returned together, and route problems are collected across every page and redirect.

Some checks still stop their phase at the first failure: a path that can't be planned at all, the followed-page (moved-under) reserved/taken check, the moves check after the route checks, and the scheduled-changeset phase (which reports the first scheduled changeset the change would break, as publishing does). `[PersonalData]` values are withheld from problem details for actors that don't read personal data; actors that can write but not read content have all field values withheld instead.

A warning `pictureWithoutText` names a new picture without alt text that is not marked decorative. It is a reminder and stops nothing.

Validation also evaluates `[Computed]` properties against the projected published state. If a getter throws, `changesets.validate`, review requests, approvals, scheduling, and dry runs report the same `fieldInvalid` problem as publishing, naming the entry. This check runs for every locale where the entry will be live, because publishing an entry rewrites all of its published documents.

A changeset's move can be fine when you make it and still fail later. If the changeset moves page A under page B, and someone then publishes B under A, publishing the changeset would put each page under the other. Validation and publishing refuse that with `treeCycle` and name the pages. Move one of them elsewhere in the changeset, then validate again.

#### Where problems appear

Publishing (including dry runs) still fails on the first problem. For multi-entry changesets, the error hint points to `changesets.validate`, which the `dotnet aronia cs validate` command runs.

In the admin, **Publishing blockers** on a request's page groups problems by entry and links each entry to its editor. Pages that would end up under each other are listed by title, each with a link. In the entry editor, **Check for problems** shows this entry's problems from the same check and links to the changeset when this entry has no problems but others do.

In the CLI, `dotnet aronia cs validate` prints one line per problem, naming the entry's ID (and its type when that can be resolved) or the message alone when a problem names no entry. At most the first 100 problems are listed; when there were more, the total count is appended. See [Work a changeset](/docs/how-to/work-a-changeset) for the steps.

## Field-level patches

Drafts are stored as **field-level patches**, meaning publishing applies only the fields you actually modified. If a teammate publishes a change to a different field on the same page in the meantime, both edits merge cleanly. If both edits touch the same field, publishing pauses with a conflict marker so you can keep yours, accept theirs, or write a combined value.

```mermaid
flowchart TD
    accTitle: How field-level patches merge
    accDescr: You edit one field and a teammate edits another, then both publish cleanly. If both edit the same field, publishing pauses with a conflict marker and you choose yours, theirs, or a combined value.
    A["You edit a field<br/>as a patch"] --> C{Same field<br/>edited?}
    B["Teammate edits a field<br/>and publishes"] --> C
    C -->|No| D["Publish applies<br/>only your fields"]
    D --> E["Both edits live"]
    C -->|Yes| F["Publishing pauses:<br/>conflict marker"]
    F --> G["Keep yours, accept theirs,<br/>or write a combined value"]
```

## Isolated changesets for agents

When an [AI agent](/docs/topics/agents) writes through the CLI or MCP, its changes go into an isolated changeset by default. They do not touch the shared draft or live content. You can review the diff, browse a [live preview](/docs/topics/preview), compare its pages before and after [in the admin](/docs/editor-guide/review), and choose to publish or abandon it.

When publishing requires approval, publishing or scheduling a changeset without human approval is refused with `approvalRequired`, or with `approvalStale` when an approval was given but has been dropped or voided. Request a review with `dotnet aronia cs review` and have a reviewer approve it. Publishing directly without a changeset is also refused wherever approval is required. By default, approval is required only in `production` and only when an agent client attempts to publish. Configure stricter rules under `Aronia:Approvals`:

| Setting | Effect |
| --- | --- |
| `AgentChangesets: true` | Require approval for any changeset an agent wrote to, even when a human editor publishes it. |
| `FourEyes: true` | Require a non-author approver (one approval still suffices). Anyone who wrote to the changeset (directly or through an agent) cannot approve it. |
| `Required: true` | Enforce approval globally. |
| `Sites`, `Types`, `Clients` | Enforce approval for specific sites, content types, or client kinds. |

To take newer edits into a scheduled changeset, [update the scheduled request](/docs/how-to/work-a-changeset#update-a-scheduled-request).

`changesets.get` names who can approve in `review.approvers`: at most three names, how many people there are besides you, and whether you can yourself. `entries.approvers` says the same of unpublished edits before a changeset has them. The admin shows the names where a writer asks for approval and while the request waits.

Reviewers approve changesets on the [request's page in the admin](/docs/editor-guide/review#review-a-request) after stepping up (passkey with user verification, or the identity provider's multi-factor sign-in) within `Aronia:Approvals:StepUpWindow` (10 minutes by default). Each approval is bound to the exact `contentHash` reviewed, so any subsequent edit invalidates it.

## Version history

Every publish records a new, immutable version of each modified entry part. Drafts also capture checkpoints as you edit. To inspect past versions, restore an earlier version, or see when checkpoints are captured, see [Work a changeset](/docs/how-to/work-a-changeset).

Source: https://getaronia.com/docs/topics/changesets
