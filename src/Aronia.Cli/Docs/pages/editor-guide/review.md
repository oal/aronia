# Requests and review

Request approval, review what a request changes, compare the pages before and after, and approve, publish, or schedule it.

> **At a glance**
>
> A request is a set of changes that are reviewed and published together. The CLI and the APIs call it a changeset.
>
> - [Request approval](/docs/editor-guide/review#request-approval) from the entry or from the request.
> - When you [review a request](/docs/editor-guide/review#review-a-request), approval requires step-up authentication (passkey or IdP MFA) and holds for exactly the content you saw, so any later edit invalidates it.
> - [Compare on the pages](/docs/editor-guide/review#compare-on-the-pages) shows before and after with the changes outlined, for [published requests](/docs/editor-guide/review#published-requests) too.
> - [Reviewed ticks](/docs/editor-guide/review#reviewed-ticks) are personal notes stored in your browser, not approvals.
> - Comparisons need a current preview package for outlines and synced scrolling, and [do not show](/docs/editor-guide/review#what-a-comparison-doesn-t-show) everything.

A **request** groups edits so they can be reviewed, scheduled, or published together. The CLI, API, and MCP call this a [changeset](/docs/topics/changesets). For the admin layout and terminology, see [Finding your way around](/docs/editor-guide#finding-your-way-around) and [Words in the admin](/docs/editor-guide#words-in-the-admin).

## The list of requests

Open **All requests** at the bottom of **Today**, or jump to it with `Ctrl+K`.

> **Screenshot of the admin**
>
> 1. **Filters:** filter by all requests, waiting for your review (if you can approve), requests you own or edited, state, and kind (**Named**, **Agent**, **Migration**, or **Sync**).
> 2. **New request:** create a new request and start working in it.
> 3. **The list:** shows each request's state, contributors, and last updated time.

You can see a request if you have read access to at least one of its sites, or if you own or contributed to it. Empty requests and requests containing shared entries are always visible. Visiting a request you cannot access shows the standard not-found page.

If many requests fall outside your grants, **Waiting for you** or the list may show **Show more** before listing approvable requests. The admin fetches several pages automatically first.

Agent requests have no custom title, so the admin labels them by agent and owner (for example, "Claude's changes for Kari Nordmann").

## Request approval

Request approval from the entry editor ([Request approval…](/docs/editor-guide/editor#request-approval)) or from a request's page. The dialog names up to three eligible approvers plus the count of any others, or warns if no one can approve.

While awaiting review, approver names appear in **Today**, on the entry, and on the request page. You can keep editing while it waits, though editing an already approved request invalidates its approval.

Approval does not publish the request. Someone with publish rights still clicks **Publish…** or **Schedule…** afterward.

If a reviewer sends a request back, it appears under **Sent back to you** in **Today** with their comment. Open it, apply the requested changes, and request approval again.

## Review a request

**Waiting for you** in **Today** lists requests you can approve, excluding any that you or your agent edited or submitted for approval (those appear under **With an editor**). Opening a request shows its changes on the stage, while the panel lists touched entries, publishing blockers, and history.

> **Screenshot of the admin**
>
> 1. **Entries:** every touched entry, its change count, and a **Reviewed** checkbox.
> 2. **What changes:** text diffs or page comparisons, controlled from the bottom bar.
> 3. **Your decision:** approve (with an optional comment) or **Send back…**.
> 4. **More:** additional actions such as previewing, working in, or abandoning the request.

1. Read the author's note and step through the changes using the bottom bar.
2. Click **Approve…** or **Send back…** (sending back requires a comment explaining what must change).
3. Complete [step-up](/docs/topics/security#approvals-and-passkey-step-up) authentication with your passkey (user verification) or identity provider MFA if prompted. Approving requires a live, first-party browser session.

A reviewer must have read access to every site the request touches; otherwise approval is blocked and the UI names who can approve. When four-eyes approval is enabled, anyone who edited the request, including through an agent, cannot approve it.

> **Warning: Any edit after approval drops it**
>
> Approval binds to the exact content hash reviewed. If someone edits the request while you review it, you must confirm you have seen the latest changes before approving. Any edit after approval, including setting, changing, or removing an end time, returns the request to **In review** (the end-time dialog warns you beforehand).

### After an earlier review

When a request returns for a second review, the panel shows when it was last reviewed and what changed since. Switch between **Changed only** and **All**. If you were the previous reviewer, the view defaults to **Changed only**.

### How changes are shown

Each modified field displays its before and after values per language. Formatted text renders in a single column with inline word diffs, folding unchanged paragraphs into a summary line.

| Content | How changes appear |
| --- | --- |
| Formatting and line breaks | Words whose formatting changed are marked and labeled **Formatting changed**. Added, removed, or changed line breaks in code show `↵`. |
| Links | Link targets appear in parentheses after the link text: the whole address for external links, the title and path for internal ones (including query and anchor, or ID if unrouted). |
| Tables | Compared row by row and word by word in changed cells. Unchanged rows fold into a line such as "2 unchanged rows" while keeping the header visible. Wide tables scroll horizontally within their container. |
| Lists and code blocks | Short changed lists compare item by item. Multi-line code blocks stay together as a single block. |

Internal link titles and paths reflect the request's own creates and moves. Changed images and files show a thumbnail with title, file name, and size. Visibility changes and scheduled end times appear as separate items in the change list.

### What stops a request

**Publishing blockers** in the panel groups validation issues by entry (up to 100) with links to each entry, matching [`dotnet aronia cs validate`](/docs/how-to/work-a-changeset#validate-a-changeset). When blockers exist, the primary action becomes **View blockers**.

References to unpublished targets are also listed as warnings; they do not block publishing, but the reference will not render on the live site.

New images missing alt text are flagged here and in the approval and publish dialogs as a non-blocking reminder.

If someone publishes a conflicting edit to the same field while your request is open, the field enters a conflict state. Open the entry and choose which value to keep before publishing.

## Compare on the pages

Reviews can display the live site page alongside the request's version (**Live now** vs. **With this request**).

> **Screenshot of the admin**
>
> 1. **Entries:** each entry with its **Reviewed** checkbox, change count, and pages that display it.
> 2. **Text:** the selected entry's diffs in reading order, highlighting the active change.
> 3. **Page:** the rendered page with modified regions outlined.
> 4. **Reviewed, next entry:** marks the entry reviewed and advances to the next unchecked entry.

Choose a layout in the bottom bar:

- **Page:** single page view; press **F** to toggle between before and after.
- **Side by side:** both pages next to each other when screen width allows.
- **Text and page:** text diff beside the rendered page (desktop and tablet only).
- **Text:** text diff only.

Text-only edits default to **Text and page** (where width allows), new pages open in **Page**, and other changes open **Side by side**. Entries without a page open in **Text**. Your chosen layout persists as you move through the request.

**Display options** (the screen icon in the bar, or inside the "…" menu on narrow windows) switches between **Desktop** and **Phone** widths and toggles **Highlight changes** and **Sync scroll**.

Modified regions are outlined with a solid border after and a dashed border before. In formatted text, each changed block or table row is outlined individually. Synced scrolling anchors on shared content so one pane pauses while the other scrolls through new blocks. To change the outline colors, see [Live preview](/docs/topics/preview#comparing-a-changeset).

### Change by change

The bar tracks total changes (for example, **Change 2 of 5**). Step through them with the arrow buttons or press **J** (next) and **K** (previous). Keyboard shortcuts are ignored while typing or in a dialog.

Both preview panes follow the active change's language. If the request adds a brand-new translation not yet on the site, it displays as a new page and **Live now** stays blank rather than showing a different language.

### Pages that use an entry

Shared entries such as authors can appear on multiple pages. The panel lists those pages beneath the entry so you can inspect the change in context.

### Reviewed ticks

Check **Reviewed** on each entry as you inspect it. Ticks are stored locally in your browser as personal progress notes, not approvals. If an entry is edited after you tick it, that entry's tick clears while others remain. Clicking **Approve…** lists any unchecked entries.

### Published requests

**Recently published** in **Today** opens published requests, including those applied by `dotnet aronia seed` or a [content plan](/docs/topics/plans), in the same comparison view. Both sides render on the current site using **Before this request** and **Published version** snapshots, with status notes where relevant:

| Note | Meaning |
| --- | --- |
| **Updated since** | The entry was published again later; both sides still show this request's versions. |
| **Moved** | This request moved or renamed the page; both sides open at the current URL and note the old one. |
| The replaced version isn't in this database | The prior version is unavailable (for example, after a sync or restore); the before view shows the current published version. |

On published requests, checkboxes are labeled **Checked**. Abandoned requests have no page comparison.

### What a comparison doesn't show

- [Members-only content](/docs/topics/visibility) is visible on both sides, as in any preview.
- Visibility rules reflect current settings on both sides, so visibility changes appear in the change list rather than on the page.
- References rendered only as a title (such as a byline) are not outlined.

Outlines and synced scrolling require an up-to-date preview package on the site; older versions display one side at a time with a reminder to update. Sites without a preview URL fall back to text diffs. Multi-site requests open each page on its own site's preview URL. See [Live preview](/docs/topics/preview).

## Publish or schedule

The bottom bar's primary action reflects the next step you are permitted to take:

| Request state | Primary action |
| --- | --- |
| Empty | **Add entry…** |
| Awaiting approval (you can approve) | **Approve…**, with **Send back…** beside it |
| Waiting for someone else's review | None (the bar names who can approve, or shows **Publish…** if you can publish directly) |
| Has publishing blockers | **View blockers** |
| Open or approved (you can publish) | **Publish…**, with **Schedule…** beside it when approved, or **Ask for approval…** when open |
| Open (you cannot publish directly) | **Request approval…** |
| Failed scheduled publish | **Unschedule** |

Additional actions, such as scheduling before approval, live in the "…" menu.

- **Publish…** lists every change in the request and publishes them atomically.
- **Schedule…** prompts for a date, time, and time zone, warning if anything would block publishing at that time.
- **Unschedule** cancels the scheduled publish so the request can be edited again.

If a scheduled publish fails, the request keeps all of its changes. Unschedule it, fix the blockers, and reschedule.

To pull newer shared-draft edits into a scheduled request, open the entry and choose [Update scheduled request…](/docs/editor-guide/editor#update-a-scheduled-request).

## Change what is in a request

- **Add entry…** adds an entry by copying its draft, moving its draft into the request, or starting from its published version.
- **Remove** removes an entry, moving its edits to the shared draft or discarding them (**Discard edits**). The dialog notes anything that cannot transfer, such as a page tree move.
- **Remove from schedule** takes one entry out of a scheduled request and reschedules the rest for the same time (re-approval is required if approval rules apply). This option is unavailable when the request holds only that entry, when new pages in the request sit under it, or within two minutes of the scheduled time.
- **Edit title and description** and **Abandon…** live in the "…" menu. Abandoning permanently discards the request's edits.

You can rename a request if you own it or have write access to one of its sites. Renaming a request that contains only shared entries requires an unscoped write grant unless you own the request. Anyone with permission to rename requests can rename an empty request.

## When an entry is in a request

When you open an entry in the shared draft, a banner above the bar notifies you if changes to that entry, an unpublish, or a new end time are pending approval, approved, or scheduled in an open request, with a link to that request. The banner covers all unfinished requests.

Source: https://getaronia.com/docs/editor-guide/review
