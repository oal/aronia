# Browse and edit on the page

Browse the site as it will be, and edit text, images, links, and lists directly on the page.

> **At a glance**
>
> Pages open on the stage as rendered by the live site, with your unpublished edits applied, and you can edit them there.
>
> - [Open it](/docs/editor-guide/preview#open-it) by choosing a page in the panel.
> - [The modes](/docs/editor-guide/preview#the-modes) in the bar choose what a click does: Browse follows links, and Edit opens what you click.
> - [Edit on the page](/docs/editor-guide/preview#edit-on-the-page): plain text is edited where it stands, and [other fields](/docs/editor-guide/preview#other-fields) open over the page.
> - [How the page is shown](/docs/editor-guide/preview#how-the-page-is-shown) has the screen widths and the address to share.
> - It requires [live preview](/docs/editor-guide/preview#what-it-needs) on your site, which is built in for Razor sites.

Pages open on the stage as rendered by the live site, with your unpublished edits applied. You can browse the site, edit fields in place, or translate into another language without leaving the view.

> **Screenshot of the admin**
>
> 1. **The page:** the live site showing your shared draft or active request.
> 2. **Browse, Edit, Translate:** controls what clicking on the page does.
> 3. **How the page is shown:** viewport width, Reload, and Open in a new tab.
> 4. **The panel toggle:** collapses or expands the left panel so the page can fill the window.

## What it needs

On-page editing requires a site configured for [live preview](/docs/topics/preview) (built in for Razor sites). Without a preview URL or permission to create preview tokens, the stage shows the entry form instead.

## Open it

Select a page from the **Site** tab or jump to it with `Ctrl+K`. From a request page, choose **Preview** in the bar's "…" menu to open the request's first page with its changes applied.

The browser URL encodes the current page, language, and active request, so you can reload, use browser navigation, or share the link with a colleague who has admin access.

Entries without a page of their own (such as authors) open on a page that references them; if multiple pages use the entry, the admin asks you to pick one. If a page's URL depends on an empty field (such as a date), the stage prompts you to fill it in first.

## The modes

| Mode | What it does |
| --- | --- |
| **Browse** | The page behaves like the live site. Follow links to navigate between pages, or double-click text for **Edit this**. |
| **Edit** | Click any region to edit it. Types with [write mode](/docs/editor-guide/editor#write-mode) open as a document instead of the rendered page. |
| **Translate** | Opens the form with a reference language beside each field. See [Translating in the admin](/docs/how-to/translate-content#translate-in-the-admin). |

Existing entries open in **Browse** mode; new entries open in **Edit** mode. Your selected mode persists as you move between entries, and unavailable modes are hidden. While you are in **Browse** mode, colleagues can still edit the page.

On phones, the bar shows a single **Edit** toggle (tap again to return to browsing), while language and viewport width move into the "…" menu.

## How the page is shown

Click the screen icon in the bar to switch between **Desktop** (1280 px), **Tablet** (768 px), and **Phone** (390 px) viewports. The page renders at that width and scales to fit. On a screen wider than 1280 px, **Desktop** uses the full stage width instead. The same menu includes **Reload** and **Open in a new tab**.

On routes that do not correspond to an entry (such as a search page), the bar notes that there is nothing to edit there.

## Edit on the page

Switch to **Edit** mode. Double-click a heading or plain-text field (or focus it with the keyboard and press Enter) to edit inline. Press Enter to save and Escape to cancel. In multi-line text fields, press `Ctrl+Enter` to save. Changes save to the draft or request selected in **Edits go to**.

If the preview triggers a refresh while you are editing inline, the refresh waits until you finish. An in-flight refresh never overwrites your typed text or moves your cursor.

Empty fields with [placeholders](/docs/how-to/field-placeholders#show-placeholders-on-the-previewed-page) display their hint on the page when the site renders hints. Double-click a plain-text hint to type into it, or click any other hint to open its field editor. Hints are never saved as values and reappear if the field is cleared. [Review comparisons](/docs/editor-guide/review#compare-on-the-pages) hide hints.

### Other fields

Other fields mapped on the page, such as images, formatted text, links, lists, numbers, and dates, open in an overlay using the same editor as the form.

- **Desktop:** Click the field to open it beside its position on the page, or in a dialog if space is tight. Click another region to switch fields. Because clicking a link follows it, use Alt-click or `Alt+Enter` to edit a link.
- **Phone:** Tap the field to open it in a bottom drawer. Drag the handle up to expand or swipe down to close.

Inside a list, click **All of …** to view the entire list instead of one item. Closing a field keeps your edits because they autosave to the draft. **Undo changes** reverts edits made since you opened the field while preserving concurrent saves from colleagues. If a field contains an incomplete value (such as a partial number), the admin warns you before closing.

When **All fields** is open beside the page, clicking a region focuses that field in the form drawer instead. On a site with an older preview package, clicking a region also opens the form drawer.

### Content from another entry

If a region belongs to a different entry (such as an author or menu), clicking it identifies the owner entry and warns that edits affect every page using it. Click **Edit** to open that entry at the field.

### When someone else is editing

Fields claimed by another editor cannot be edited inline on the page. Open the form to see who holds the claim and click **Take over** if needed; unclaimed fields remain editable. If someone holds a whole-entry lease, a banner above the bar names them. See [Editing together](/docs/editor-guide/together).

Source: https://getaronia.com/docs/editor-guide/preview
