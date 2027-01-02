# Pages and entries

Find, make, move, unpublish, and delete pages and entries, and look after redirects.

> **At a glance**
>
> The panel's **Site** tab has a site's page tree, its other entries by type, its media, and its redirects.
>
> - Moves in [the page tree](/docs/editor-guide/content#the-page-tree) follow your model's parent and child rules.
> - [Entry lists](/docs/editor-guide/content#entry-lists) show the entries of one type and can be filtered.
> - The dialog to [unpublish or delete](/docs/editor-guide/content#unpublish-or-delete) says where the entry is used. Aronia refuses when published content requires it.
> - [Redirects](/docs/editor-guide/content#redirects) shows manual redirects alongside read-only redirects recorded for moved pages; [look up an address](/docs/editor-guide/content#look-up-an-address) by typing a `/` path or full URL to trace where a visitor lands.
> - When you [add a redirect](/docs/editor-guide/content#add-a-redirect), pointing it to a page keeps it working even if that page moves later.

For the admin layout and terms, see [Finding your way around](/docs/editor-guide#finding-your-way-around) and [Words in the admin](/docs/editor-guide#words-in-the-admin).

The **Site** tab in the left panel lists everything on the site: pages in a hierarchy and all other entries grouped by type.

> **Screenshot of the admin**
>
> 1. **Also on the site:** lists for non-page types, followed by Media, menus, site settings, and Redirects.
> 2. **New content:** creates a page or entry, filtered to what your content model and role allow.
> 3. **Drag handle:** reorders a page among its siblings or moves it under another parent.
> 4. **Actions:** page actions such as move, unpublish, and delete.

## The page tree

The tree displays all pages on the site, including unpublished ones. When working inside a request, it reflects the request's moves and drafts. Badges indicate unpublished edits, unpublished status, restricted visibility, read-only access, and active editors.

Click a page to open it on the stage. Levels with many pages display the first 40 plus any edited pages and the active page, ending with a row such as **All 214** that opens the level [as a list](/docs/editor-guide/content#entry-lists).

**Organize** opens the full tree on the stage with columns for languages, live status, and active editors. Use it for bulk reorganization and to find or restore deleted pages.

### Make a page

Click **New content**, or click the plus icon beside a page to create a child beneath it. Content types allowed under that parent appear first. New pages open in **Edit** mode and remain invisible to visitors until published.

### Move a page

Drag a page by its handle or select **Move to…** from its menu. With the keyboard, use `Alt+Up` and `Alt+Down` to reorder among siblings, and `Ctrl+X` / `Ctrl+V` to cut and paste. Pasting places the page as a child of the selected page if your site allows it, or as a sibling right after it; if neither is permitted, nothing moves. Which pages can be under which is set in your site's [content model](/docs/topics/content-model).

> **Warning: A published page moves on the site at once**
>
> When editing in the shared draft, moving a published page updates live URLs immediately after you confirm the affected paths. Inside a request, the move takes effect when the request publishes.

If moving requires approval, the admin offers **Move in a new request**.

A page cannot be moved under itself or any of its descendants. Inside a request, this check includes descendants created by earlier moves in the same request, preventing cycles. If someone else publishes a move that creates a cycle with your request (for example, your request moves A under B while someone publishes B under A), you must move A elsewhere in the request before publishing.

## Entry lists

Non-page content types and large tree levels open as lists on the stage, with search and filters in the panel: status, language (for localized types), **Edited by me**, and sort order. Type lists also include a **Deleted** filter, and tree levels include a type filter.

Search matches entries containing all your words in the title (in any order) or in searchable fields. Active filter counts appear beneath the list heading with **Clear filters**. Filters are stored in the URL, so links and reloads preserve them.

Rows display a scheduled [end time](/docs/editor-guide/editor#take-a-page-off-the-site-at-a-time) when one is set.

## Unpublish or delete

**Unpublish** removes an entry from the live site while keeping it as a draft. **Delete** also hides it from the tree and lists, though it can still be restored.

Before confirming either action, the admin lists known references to the entry with links and explains the impact:

- If live content requires the entry, you cannot unpublish or delete it until those references change.
- Optional references disappear from the live site.
- Inline rich-text links become plain text.

The dialog lists only references you have permission to read, so it never guarantees zero references exist elsewhere. Deleting a page with unpublished children also warns that those children will be hidden from the tree.

## Redirects

[**Redirects**](/docs/topics/redirects) (under **Also on this site**) lists both manual redirects and automatic redirects recorded when pages move. Each row displays the source path, target, status code (301, 302, 307, 308, or 410), and publish status. A 410 redirect marks an address as permanently gone and has no target.

Automatic redirects from moved pages are read-only and show their retention period. Click a manual redirect to open it in the editor, or publish it directly from its row when working in the shared draft.

### Look up an address

Use the panel's search box to filter by source path or target page. If you enter a path starting with `/` or paste a full URL, Aronia also traces that address on the live site and shows where a visitor lands:

| Result | Meaning |
| --- | --- |
| A page | A published page responds, either directly or after the listed redirects. |
| Another site | A redirect points to an external domain (not followed by Aronia). |
| A loop | Redirects cycle back to an earlier address or exceed 20 hops. |
| Gone | The page is no longer published, or a 410 redirect marks it gone. Click **Create redirect** to prefill a new redirect (hidden if a draft redirect is already pending or a manual 410 exists). |
| Nothing | No page or redirect matches. Click **Create redirect** to prefill a new redirect (unless a draft redirect is already pending). |

Each hop shows the redirect that handled it. Case-only matches are labeled accordingly and have no redirect entry when they lead straight to a page. If a chain takes two or more hops and starts with a manual redirect, Aronia suggests pointing the first redirect straight to the final page.

Draft or modified redirects appear as waiting unless a draft page still occupies that path (or, inside a request, the request does not remove that page). Waiting redirects take effect only after publishing.

### Add a redirect

1. Click **New redirect**.
2. Enter the old path. Append `/*` to match everything under a prefix.
3. Enter a destination URL or click **Choose page** (page targets follow future page moves automatically).
4. Choose a redirect status code and create it. **410 Gone** takes no destination and serves your not-found page.
5. Publish it (or publish the active request).

For path syntax and validation rules, see [Pages and routes](/docs/topics/routes).

Source: https://getaronia.com/docs/editor-guide/content
