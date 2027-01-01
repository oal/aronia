# Live preview and click-to-edit

Preview links and tokens, changeset stacks, stega marks, placeholder hints, and editable attributes in Razor and JavaScript.

> **At a glance**
>
> Preview renders the live site with unpublished drafts overlaid across every query, listing, menu, and route, returning `private, no-store` so shared caches never store drafts.
>
> - A [preview link](/docs/topics/preview#preview-links-and-tokens) carries its token in the URL fragment, exchanges it for an HttpOnly cookie (1 hour default, 24 hours max), and can overlay a single changeset, up to 10 stacked changesets (over the shared draft by default), or the shared draft alone.
> - Readable text fields (no `[Format]`, not `[Unique]`, not `[Hidden]`/`[Stega(false)]`) support [click-to-edit](/docs/topics/preview#click-to-edit) automatically via invisible [stega marks](/docs/topics/preview#stega-marks), including the items of a list of such text, while images, sections, and structure with no text to mark need `Edit(...)` (Razor) or `editable(...)` (JavaScript). Always pass marked text through `stegaClean` before comparing, slicing, or using it in URLs or keys.
> - [What the markup looks like](/docs/topics/preview#what-the-markup-looks-like) lists the exact `data-aronia` value, the `Aronia-Stega` and `Aronia-Hints` headers, and the hint element for a custom front end.
> - Up to sixteen slots can preview different stacks at once using [slots](/docs/topics/preview#slots), and [side-by-side comparison](/docs/topics/preview#comparing-a-changeset) reuses the same marks and `data-aronia` attributes to outline changes.
> - Where each site is previewed, the badge and the bridge per front end, and marking fields are set up in [Set up preview and click-to-edit](/docs/how-to/set-up-preview).

Preview renders the live site with unpublished drafts overlaid: a single changeset, several changesets stacked, or the shared draft. In the admin, clicking content on the page also opens its field for editing. Preview works the same on a [Razor site](/docs/topics/razor) and on a [headless front end](/docs/topics/headless); only which layer serves the preview routes differs. To wire preview into your site, see [Set up preview and click-to-edit](/docs/how-to/set-up-preview).

## Preview links and tokens

A preview link opens the site's preview route with a preview token in the URL's fragment:

```text
https://www.example.com/__aronia/preview?path=/#token=arp_…
```

Servers never see a URL fragment. Instead, the route responds with a small bootstrap page whose script posts the token back to the server. The route checks the token with the host, sets an HttpOnly cookie that expires with the token, and redirects to `path`. Every request with that cookie reads in preview, and `/__aronia/preview/exit` clears it. Preview responses are `private, no-store`, so shared caches do not store drafts.

```mermaid
sequenceDiagram
    accTitle: How a preview link becomes a preview session
    accDescr: The person opens a preview link. The browser loads a bootstrap page, which posts the token from the URL fragment to the preview route. The route checks the token with the host, sets an HttpOnly cookie, and redirects to the page. Later requests carry the cookie and read in preview.
    autonumber
    participant Person
    participant Browser
    participant Route as Preview route
    participant Host
    Person->>Browser: Open preview link
    Browser->>Route: Load bootstrap page
    Browser->>Route: Post token from fragment
    Route->>Host: Check token
    Host-->>Route: Token valid, draft target
    Route-->>Browser: Set HttpOnly cookie, redirect
    Browser->>Route: Request page with cookie
    Route-->>Browser: Page rendered in preview
```

The token's draft target says what is overlaid on published content: a single [changeset](/docs/topics/changesets), a stack of up to 10 changesets (the lowest layer first), the shared draft, or changesets on top of the shared draft. Every query on the request reads through that overlay, including listings and menus. Pages resolve to the addresses they would get after publishing:

- Renaming a page moves its child pages with it.
- Changing a collection's mount moves the collection's entries to the new parent.
- Clearing a collection's mount removes those entries' addresses.
- Discarding a draft restores the published addresses.

The preview page tree matches the order that publishing the stack's layers in sequence would produce, including when an earlier layer unpublishes and moves a page and a later layer republishes it.

A token applies to one site, lasts 1 hour by default (at most 24 hours), and never outlives the token that created it. Only published or abandoned changesets are refused. Changesets in other states, including publishing and failed, pass the check.

The admin also creates two other kinds of token for [comparing a changeset on its pages](/docs/editor-guide/review):

- A **published-only** token (`published: true`) reads currently published content as a preview: no shared cache, with stega marks and members-only content included. It is the before side of an open changeset.
- A **version overlay** token (`versions: { changeset, side }`) reads a published changeset's entries at the versions it replaced (`before`) or published (`after`), over everything else as it is published today. Creating the token builds the overlay. After a schema plan is applied, reads fail with `previewOutdated` until a new token rebuilds the overlay.

Create a link with the CLI (or the `preview.createToken` operation, or from the admin, MCP, or an agent's result):

```sh
dotnet aronia cs preview                  # the current target; for an agent, its own changeset
dotnet aronia cs preview <changeset>…     # a stack of changesets, lowest layer first
dotnet aronia cs preview <changeset> --no-shared   # over published content only
```

Without `--no-shared`, the changesets are previewed over the shared drafts.

## The preview badge and the bridge

In preview, the page shows a badge with an Exit link, and a bridge listens to the host's preview event stream (`/__aronia/preview/stream`). When a draft in the stack changes, the page refreshes: Razor and Astro pages reload, while TanStack Start calls `router.invalidate()` to reload without a full page refresh. When the token expires, the page exits preview. If the host restarts or disconnects temporarily, the page stays visible, reconnects automatically, and refreshes to pick up any changes saved in the meantime.

Inside the admin, the badge is omitted because the admin's bar says where edits go.

What to add for each front end is in [Add the preview badge and the bridge](/docs/how-to/set-up-preview#add-the-preview-badge-and-the-bridge).

## Click to edit

In the admin's Edit mode, clicking content on the page opens its field there, and a plain text is [edited where it stands](/docs/editor-guide/preview#edit-on-the-page). While the form is open beside the page, a click goes to the field in the form. Pointing at something for the [assistant](/docs/editor-guide/assistant) uses the same addresses. Two mechanisms address the fields:

For text, the host appends invisible **stega marks** that encode the field's address. It marks readable plain-text fields (excluding `[Format]`, `[Unique]`, `[Hidden]`, and `[Stega(false)]`), each item in a list of readable text, and the first text node of each top-level rich-text block. Other fields need `data-aronia`/`editable(…)`. Clicking text finds its mark, and no template code is needed.

For structure (an image, a list, or a section with no text to mark), add a `data-aronia` attribute using `editable(...)` in JavaScript or `Edit(...)` in Razor. Clicking anywhere in the element opens the field.

The template code for marking fields, component lists, and rich text is in [Mark what an editor can click](/docs/how-to/set-up-preview#mark-what-an-editor-can-click).

### Shared components

A shared component's fields belong to its own entry, so clicking one opens that entry's form, not the page's. Its marks contain the shared entry's address, `{id}:{locale}:{path}`, with the path relative to that entry's root and the locale its document was read in. Components in the Query API include that locale as `sys.locale`, alongside `sys.ref`. A view's `edit(...)` and `editable.component(...)` in JavaScript and `Edit(...)` in a Razor component view address a shared component that way automatically, wherever it is placed.

## What the markup looks like

These are the exact attribute values, headers, and elements that a custom front end or a template that builds its own markup needs.

- **Editable attribute.** `editable(entry, "heading")` returns `{ "data-aronia": "{id}:{locale}:heading" }` in preview and nothing outside it. The general form is `data-aronia="{entryId}:{locale}:{fieldPath}"`. Razor's `Edit(p => p.Heading)` writes the same attribute and returns `null` outside preview, so Razor writes no attribute.
- **Component path.** A component's field is addressed at the component's place in the page: by the component's key in a list (`sections[k:7Hq2].headline`), and without one when the field holds a single component (`factBox.title`).
- **Shared component address.** `{id}:{locale}:{path}`, with the path relative to the shared entry's root and the locale its document was read in.
- **Stega marks.** A preview read requests marks with the `Aronia-Stega: 1` request header. A marked response includes `Aronia-Stega: on` and varies by the header. Only a preview read is marked: a stack, a published-only token, or a version overlay, never a published read without a preview token.
- **Field hints.** A preview read requests hints with the `Aronia-Hints: 1` request header. Only a preview read with a preview token can carry `sys.hints`, an object keyed `{entryId}:{path}` (a shared component uses its own entry and a path from its root), each value `{ label, placeholder, kind }` with `kind` one of `text`, `richText`, `asset`, or `components`. The response says `Aronia-Hints: on` and adds `Aronia-Hints` to `Vary`.
- **Preview slots.** Every request from a preview frame names its slot: fetches send the `aronia-preview-slot` header, full-page loads pass the `aronia_slot` query parameter, and the stream uses `?slot=`. A browser keeps at most sixteen slots' cookies.

The hint helper renders this element in preview:

```html
<span class="aronia-hint" data-aronia="{entry}:{locale}:{path}" data-aronia-hint data-kind="{kind}" role="note" aria-label="{label}: {placeholder}">{placeholder}</span>
```

The span uses the same field address as click-to-edit, so clicking it in the admin opens its field, and double-clicking a plain-text hint edits that field in place from empty. While a hint is edited in place, the overlay marks the element with `data-aronia-editing`.

## Stega marks

A front end requests marks on a preview read with the request header listed in [What the markup looks like](/docs/topics/preview#what-the-markup-looks-like), which also lists when the host does not mark a read.

Marks are for the admin's preview, so a preview opened in its own browser tab has plain text. Set `Aronia:Preview:Stega` to `false` (default `true`) to have the host ignore the header, or pass `stega: false` to an adapter whose front end cannot handle marked strings.

> **Warning: Clean marked text before comparing, cutting, or putting it in a URL**
>
> A marked string renders as it is, but a value used as a key, compared, cut to a length, or put in a URL must be cleaned first, with `stegaClean` from `@aronia-cms/preview` (also re-exported by the adapters).

```ts
import { stegaClean } from "@aronia-cms/preview";

const isHome = stegaClean(page.fields.heading) === "Home";
const description = stegaClean(post.fields.summary ?? "").slice(0, 160);
```

The client strips marks from the path it resolves, and `jsonLd` and the adapters' head helpers clean what they write. In Razor, `RichTextNode.PlainText` is already clean, for a code highlighter.

### Where marks are kept

Razor pages, and Astro pages buffered in full (without `stream`), keep marks only in their text and in `alt`, `title`, and `aria-label`, so a marked value in a class name, a URL, or the head breaks nothing. TanStack Start streams the page, so clean any value you write into an attribute or the head yourself with `stegaClean` from `@aronia-cms/preview`. Stega marks are off in Razor [page endpoints](/docs/how-to/razor-front-end#page-endpoints), as a mark in a feed or JSON would be junk.

## Slots

Two admin tabs can preview different stacks of the same site at the same time. Each tab names a slot, and every request its frame makes includes that slot: fetches send the `aronia-preview-slot` header, and full-page loads pass the `aronia_slot` query parameter. This lets each tab read with its own token.

A browser keeps at most sixteen slots' cookies. The badge and the overlay set this up automatically. See the [JavaScript packages reference](/docs/ref/js/client#slots) for the helpers if you write your own preview code.

## Comparing a changeset

The admin can show a changeset's pages before and after, side by side (see [Requests and review](/docs/editor-guide/review)). Each side is a preview frame of the site with its own token: an open changeset is compared with what is published now, and a published one with the versions it replaced. Each frame has its own slot, the tab's slot with `a` or `b` after it, so the two sides keep their own cookies.

The site's preview overlay outlines the changed parts of the selected entry wherever it appears on the page and keeps both pages scrolled to the same content. Inside formatted text, it outlines each changed block, table row, or paired list separately, highlighting the active change more strongly. A changed embedded component is outlined by its own region.

Each side outlines only the blocks it has, so a block added or removed on one side is marked as current only there. If a block is missing on a side, the overlay falls back to an outline-only border on the field. Outlines follow sticky and fixed elements as the page scrolls.

The overlay locates changed parts using the same stega marks and `data-aronia` attributes as click-to-edit, so a page that supports click-to-edit needs no extra setup. A reference shown only by a title, such as a byline, has no mark and is not outlined. To change the outline colors, set `--aronia-compare-after-color` and `--aronia-compare-before-color` in the site's CSS. Older preview packages still outline the entire field region instead of individual blocks.

How much of this an older site shows depends on its packages: see [comparing changes with older packages](/docs/how-to/upgrading#comparing-changes-with-older-packages).

Source: https://getaronia.com/docs/topics/preview
