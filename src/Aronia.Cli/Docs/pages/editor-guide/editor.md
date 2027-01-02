# The entry editor

Edit on the page or in a form from your content model, then publish, schedule, or ask for approval. With write mode, autosave, history, live presence, field claims, and edit leases.

> **At a glance**
>
> An entry opens on its page, with [the form](/docs/editor-guide/editor#the-form) beside it when you want every field. Types marked `[WriteMode]` are edited as one document.
>
> - [The bar](/docs/editor-guide/editor#the-bar-and-its-main-action) shows one main action, the next step for the entry, and [Check for problems](/docs/editor-guide/editor#check-for-problems) finds what would stop publishing.
> - [Request approval](/docs/editor-guide/editor#request-approval) names who can approve. [Publish](/docs/editor-guide/editor#publish) and Schedule can also [take a page off the site at a time](/docs/editor-guide/editor#take-a-page-off-the-site-at-a-time), for each language.
> - When an entry is scheduled, [update the scheduled request](/docs/editor-guide/editor#update-a-scheduled-request) to take newer edits with it.
> - Type `/` in rich text to [insert headings, tables, or embedded components](/docs/editor-guide/editor#typing-and-adding-anywhere).
> - Changes [autosave](/docs/editor-guide/editor#autosave-and-history), and [editing together](/docs/editor-guide/editor#editing-with-others) shows who is here, updates open screens, and claims the field you change.

For the admin layout and terms, see [Finding your way around](/docs/editor-guide#finding-your-way-around) and [Words in the admin](/docs/editor-guide#words-in-the-admin).

Select an entry to open its page on the stage. You can edit directly on the page, in a write-mode document, or in the generated form. All three edit the same underlying draft, so you can switch freely at any time.

> **Screenshot of the admin**
>
> 1. **Edits go to:** saves changes into the *Spring issue* request rather than the shared draft.
> 2. **Browse, Edit, Translate:** controls what clicking on the page does.
> 3. **The page:** the live site rendering your current draft.
> 4. **The drawer:** fields, problems, details, and history (opened via **All fields** in the bar).
> 5. **History:** earlier versions to inspect and restore.
> 6. **The main action:** the next step available, here publishing the active request.

For on-page editing and modes, see [Browse and edit on the page](/docs/editor-guide/preview).

## The bar and its main action

The bottom bar displays the active language, save status, **All fields**, and a "…" menu with secondary actions (**Check for problems**, **Save version**, **Duplicate**, **Unpublish**, **Discard edits**, and **Delete**).

The primary button adapts to the entry's state:

- **2 to decide** jumps to concurrent edit conflicts.
- **3 to fix** jumps to validation errors.
- **Publish…** or **Request approval…** opens the publish dialog.

When no action is needed, the bar reports the entry's current status (saved, awaiting approval, approved, or scheduled).

## The form

Click **All fields** to open the form drawer beside the page. Entries without a page render their form directly on the stage.

Rich-text fields support inline components and internal links that survive page moves. The link dialog accepts an optional anchor, preserves existing query strings, and can open links in a new tab. When a heading is followed by a non-paragraph block or sits at the end of a field, the editor shows a temporary empty paragraph for typing without saving it.

While an entry is unpublished, its slug tracks the title until you edit the slug manually; once published, changing the title leaves the slug unchanged. [Slugs](/docs/topics/routes) allow lowercase letters and digits with internal `-` or `_`, and must start and end with a letter or digit. Invalid slugs (such as those with dots, uppercase letters, or leading/trailing separators) are not saved and show a localized error.

If you enter an invalid or incomplete date or time, such as 31 April, leaving the field shows an error below it and keeps your text without saving it. This applies to every date and time input, including the event log's **From** filter.

Your site may have editors of its own for some fields, such as a week of opening hours. If one can't be used, the field says "The usual editor isn't available now, so here is a simpler one. It saves as usual." You can go on working, and nothing is lost. Tell whoever runs the site if it keeps happening.

## Check for problems

Run **Check for problems** from the "…" menu or the drawer's **Problems** tab to see everything that would block publishing, even if you do not have publish rights. **Go to field** jumps to each field-level error in its language; entry-wide errors have no field link.

Inside a request, the check validates the entire request while listing this entry's problems. If only other entries have issues, it links to the request.

## Publish

1. Click **Publish…** in the bar. The dialog selects the active language if it has changes and lists the site's other languages underneath, showing who edited each one or why it is not ready (such as missing required text or unresolved conflicts). Click **Select all ready languages** to check all valid languages. Invariant fields publish with any selected language, or on their own if no language is selected.
2. Below the entry, the dialog lists your other unpublished edits followed by colleagues' edits. Check any entries that should publish together. Unpublished images or files referenced by a selected entry are included automatically.
3. Review any blockers or warnings. Entries with errors block publishing until unchecked. Missing targets and new images without alt text appear above the buttons as reminders (missing alt text never blocks publishing; add [alt text](/docs/editor-guide/media#alt-text-and-focal-points) or mark the image decorative).
4. Confirm to publish atomically. The confirmation toast names any languages that remain drafts.

Click **Schedule…** in the same dialog to move the selected languages into a scheduled request.

While working in a request, the primary action publishes the whole request instead. See [Requests and review](/docs/editor-guide/review).

### Request approval

When approval is required, the primary button reads **Request approval…**. The dialog lists up to three eligible approvers plus the count of others (or notes if none exist), and reminds you about new images without alt text.

Selected languages move into a request awaiting approval. When a [matched list](/docs/topics/content-model#matched-lists) has changes across languages, those languages enter the request together, and the dialog flags any incomplete language. You remain on the page with a status banner naming the reviewers. You can keep editing this entry inside the request, though editing an already approved request requires re-approval. Editing a different entry saves to the shared draft.

Approval does not publish. Once approved, someone with publish rights clicks **Publish…** or **Schedule…** on the request page.

If an editor sends your work back, it appears under **Sent back to you** in **Today** with their comment. Open it, make the requested updates, and click **Request approval again…** in the bar.

Click **Withdraw…** to move your edits out of the request and back to the shared draft.

### Take a page off the site at a time

You can schedule an entry or specific languages to unpublish automatically. Unpublishing removes the entry from the live site without deleting it, so you can republish it later.

- **While publishing or scheduling:** check **Unpublish automatically at a set time** in the dialog and choose a date and time.
- **For an already published entry:** select **Set end time…** in the drawer's **Details** tab or the "…" menu. **Details** also provides **Change…** and **Remove end time…**.

If publishing requires approval, changing an end time also goes through a request. Inside a request, the end time takes effect when the request publishes.

End times are rejected if other live content still requires the entry at that time, or if child pages remain live. The dialog lists what blocks it.

If an automatic unpublish fails at its scheduled time, the entry stays live and Aronia retries. It appears at the top of **Today** for users who can edit the end time, and a banner above the bar explains why. See [Publish until](/docs/topics/content-model#publish-until).

### Update a scheduled request

Scheduled requests cannot be edited directly. If you continue editing the entry in the shared draft, a banner above the bar lets you click **Update scheduled request…** to pull those newer edits into the request. The dialog previews what will be replaced. The request keeps its scheduled time; if approval is required, it must be re-approved and rescheduled.

## Write mode

Content types marked [`WriteMode`](/docs/how-to/write-mode) open as a single document in **Edit** mode, suited to articles, guides, and long-form writing. Switch to **Browse** to view the rendered page.

> **Screenshot of the admin**
>
> 1. **Title:** the first text field, rendered large with the subtitle below. Press Enter to advance to the next field.
> 2. **Chips:** grouped, built-in, computed, and retired fields below the title; each opens its own editor.
> 3. **Browse, Edit, Translate:** switch between the live page, document editor, and translation view.
> 4. **All fields:** opens the full form, problems, details, and history beside the document.

Ungrouped ordinary fields appear down the page in model order. Text fields edit inline, component lists render as blocks, and image fields display the picture. Grouped fields appear as chips under the title alongside built-in, computed, and retired fields.

Inside a write-mode document, the `/` menu can also jump to other slots. For example, if the page's component list allows a banner, typing `/ban` inserts one into the sections. Click **Back to where you were** or press Esc to return to your spot in the text.

## Typing / and adding anywhere

In any rich-text field, type `/` at the start of a line or after a space to insert paragraphs, headings, lists, quotes, code blocks, dividers, tables, or allowed inline components. Keep typing to filter, navigate with arrow keys, and press Enter or Tab. Items with Markdown shortcuts display them (`## ` for headings), and those shortcuts also work as you type.

Type `@` at the start of text or after a space, opening bracket, or quote to insert an internal link. The menu searches the current site and draft (or request), shows each entry's type and path beneath its title to distinguish duplicates, and reports loading, empty, or error states. Typing `@` inside an email address does not trigger the menu, and pressing Esc closes it while keeping your text.

Filter by typing, pick an entry with the arrow keys, and press Enter to insert the link. The link uses the entry's title in the active language (falling back to its listed title). Untitled entries appear as **Untitled** and use your typed text or the entry's path; untitled entries with neither are omitted. Inside a request, picking a **Draft only** entry adds it to the request before inserting the link.

In component or item lists, insert at any position using **Add above** or **Add below** in an item's **More** menu, or click the insertion bar that appears between items on hover.

Formatting tools appear in a bar above the footer while your cursor is inside rich text, or attached to the field inside drawers and dialogs.

## Live preview and click-to-edit

The stage renders the live site with your shared draft or active request. Typing in the form updates text on the page immediately. Other changes appear on save, when the page refreshes automatically. Click-to-edit maps rendered text back to fields. See [Live preview](/docs/topics/preview).

## Autosave and history

Edits save by themselves, field by field. The bar shows **Saved**, **Saving…**, or **Unsaved**. If your connection drops, unsaved changes remain in the browser tab and retry when you reconnect. With live updates enabled, open forms and history refresh when colleagues save; see [Editing together](/docs/editor-guide/together#live-updates) for polling behavior when live updates are disabled.

If two people edit the same field concurrently, neither edit is lost. Click **2 to decide** in the bar and choose **Keep mine**, **Use theirs**, or **Keep both**. Discarded values are preserved in history.

Deleting an item from a matched list (such as form inputs) displays an **Undo** toast that restores the item and its text across all languages in one save, keeping later edits to other items. If a language's prior version is no longer available, the item is restored empty in that language with a notice. Dismissing the toast, deleting another item, or leaving the field clears the undo option.

**History** in the drawer logs every save and publish with actor, timestamp, and changed fields. Aronia snapshots the draft on the first write in each 10-minute window (see [Configuration](/docs/ref/configuration) to change this), as well as on **Save version**, approval requests, and discards.

Select any version to preview it on the stage with differences highlighted (or as a text diff for entries without a page). **Restore** copies the full version or a single field into your draft without publishing, and **Undo** reverts the restore.

## Editing with others

While you edit an entry, the admin broadcasts your presence and claims each field you modify. Open views, including history and requests, refresh when someone saves. Viewing a page in **Browse** mode claims nothing.

Fields claimed by a colleague appear read-only with their name and **Take over**, while other fields stay editable. Actions on the whole entry, such as restoring a version, and agents hold all of its fields at once.

See [Editing together](/docs/editor-guide/together) for presence, field claims, live updates, and edit leases.

Source: https://getaronia.com/docs/editor-guide/editor
