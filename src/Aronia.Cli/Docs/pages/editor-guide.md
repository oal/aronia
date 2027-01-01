# Editor guide

How to use the editorial interface at /admin: the page tree, on-page editing, collaboration, review requests, media, People, Statistics, and System.

> **At a glance**
>
> Sign in at `/admin` to write, review, and publish content. Choose where your edits go, then open a page from the **Site** tab.
>
> - The window has three parts: find content in the panel, preview and edit it on the stage, and save or publish from the bar ([Finding your way around](/docs/editor-guide#finding-your-way-around)).
> - In [admin terminology](/docs/editor-guide#words-in-the-admin), the draft is the shared draft, a request is what the CLI and APIs call a changeset, and a checkpoint is a saved version in an entry's history.
> - Save quick edits to the shared draft, or pick a request so moves, deletions, and multi-page updates stay together ([Where your edits go](/docs/editor-guide#where-your-edits-go)).
> - On hosts with [several sites](/docs/editor-guide#several-sites), switch sites from the panel.
> - The admin ships in six languages and is tested against WCAG 2.2 AA ([Languages and accessibility](/docs/editor-guide#languages-and-accessibility)).

Open `/admin` to write, review, and publish a site's content. Sign in, choose where your edits go, and open a page from the **Site** tab.

The screenshots show demo content and are recaptured for each release. Hover over a pin to see what it marks, or expand any screenshot for a closer look.

## Words in the admin

The admin uses three terms:

| In the admin | In the CLI, API, and MCP | Meaning |
| --- | --- | --- |
| The draft | The shared draft | Unpublished edits shared by everyone working on the site. |
| A request | A changeset | A group of edits reviewed, scheduled, or published together. |
| A checkpoint | A checkpoint | A saved copy of an entry's edits in its history that you can inspect and restore. |

History records a checkpoint the first time you edit in each 10-minute window. It also saves one when you click **Save version**, request approval, or discard edits. See [Autosave and history](/docs/editor-guide/editor#autosave-and-history) and [Drafts and changesets](/docs/topics/changesets).

## Finding your way around

The admin window has three fixed regions:

- The **panel** on the left lets you pick what to work on.
- The **stage** displays the active item, such as a live site page, an entry list, or a section like People.
- The **bar** at the bottom shows where you are, where edits save, and the primary action, such as **Publish…**.

> **Screenshot of the admin**
>
> 1. **Panel.** Switches between Site, Today, and Assistant. The bottom links to Forms when `Aronia.Forms` is installed, as well as Statistics, People, System, and your settings.
> 2. **Edits go to.** Chooses whether your edits save to the shared draft or to a request.
> 3. **Site tab.** Holds the quick search box and the site's page tree.

`/admin` opens the site's home page. On your first visit, the panel opens to **Today**. After that, it remembers your last tab and whether the panel was open or collapsed. Below 1180 px width and on phones, the panel overlays the page until you select an item.

Navigation shows only sections your role can access:

- **Assistant** appears when [the assistant](/docs/editor-guide/assistant) is enabled.
- [Forms](/docs/topics/forms) appears when the forms package is installed.
- [Statistics](/docs/editor-guide/statistics) appears when the statistics module is enabled.
- [People](/docs/editor-guide/people) requires the `users.manage` or `tokens.manage` permission.
- [System](/docs/editor-guide/system) requires `webhooks.manage`, `jobs.run`, `handlers.manage`, or `audit.read`.

Press `F6` to cycle focus between the panel, stage, bottom bar, and open field drawer, or `Shift+F6` to move backward.

### Find anything

The search box at the top of the **Site** tab searches pages, entries, requests, people, and sections. Press `Ctrl+K`, or `⌘K` on macOS, from anywhere to focus it.

- Title matches rank above body matches. Press Enter to open the top result.
- Paste a path or full URL to jump straight to that page.
- When the box is empty, it lists items you opened recently.
- If no item matches every word, partial matches appear instead.

People appear in results only if you have permission to manage them.

### Today

**Today** highlights what needs your attention and what you were working on. Empty sections are hidden.

| Section | What it lists |
| --- | --- |
| **Failed unpublishes** | Pages that failed to unpublish at their scheduled end time. Shown only if you can change the end time. |
| **Sent back to you** | Work an editor returned to you, along with their review comment. |
| **Waiting for you** | Requests you can approve, excluding requests you or your agent edited or submitted for approval. |
| **With an editor** | Your own requests awaiting approval or already approved, showing who can approve them. |
| **Continue writing** | Your unpublished drafts and open requests. |
| **In progress**, **Scheduled**, **Recently published** | Active team work, upcoming scheduled publishes, and recent publishes. |

Below these sections, **Today** shows up to four [Statistics findings](/docs/editor-guide/statistics#to-do) when the module is enabled, plus a link to all requests.

## Where your edits go

**Edits go to** in the bottom bar shows where your changes save. It defaults to **Draft**. Select an open request or click **New request…** to save all edits in that browser tab, including moves and deletions, into that request. The bar shows a teal edge while you work inside a request.

Once you request approval, only entries already in the request keep saving to it. Editing any other entry saves to the shared draft. To add another entry to the request, use [Add an entry…](/docs/editor-guide/review#change-what-is-in-a-request) on the request's page.

When a request you are working in is scheduled or published, your tab returns to **Draft**. If someone else closes it, a banner above the bar notifies you and offers **Back to draft**.

## Several sites

When a host serves [multiple sites](/docs/topics/sites), the switcher in the **Site** tab lists each site by its localized label, host, or ID. If you have access to more than one site, **All sites** also appears. The admin remembers your selection per browser tab.

Each site shows its favicon from `/favicon.ico`. If that file is missing, it falls back to `/favicon.svg` or the site's initials on a colored badge.

**Today**, the requests list, and search show only the selected site. Under **All sites**, they cover every site you can read. Media, People, System, and individual request pages always span all sites. A single request can touch multiple sites, and the requests list names every site it affects.

Pages, menus, and site settings belong to one site. Under **All sites**, each site appears as a card with its root page and pending review count. The panel lists only media and cross-site types, such as authors.

When a content type is restricted to one site with `[AllowedIn]`, new entries go to that site automatically. When multiple sites are allowed, the admin uses your selected site or asks you to pick one. **Create new…** on a reference field lists only valid target types.

Entries preview at their own site's preview URL. Shared entries preview on a page that uses them. If your access grants cover only one site and not shared entries, those entries open read-only with the **Shared across sites** label.

## Your settings

Click your avatar at the bottom of the panel to open **Settings** or **Sign out**. Settings controls your language, passkeys, and connected apps. Your language applies to the admin UI, sign-in pages, and notification emails.

## The rest of the admin

| Guide | What you can do |
| --- | --- |
| [Pages and entries](/docs/editor-guide/content) | Navigate the page tree, browse entry lists, and manage redirects. |
| [The entry editor](/docs/editor-guide/editor) | Write content, save drafts, publish, and inspect version history. |
| [Editing together](/docs/editor-guide/together) | See who else is editing, claim fields, get live updates, and manage edit leases. |
| [Browse and edit on the page](/docs/editor-guide/preview) | Edit fields directly on the live site preview. |
| [Requests and review](/docs/editor-guide/review) | Request approval, compare changes, and schedule publishes. |
| [The media library](/docs/editor-guide/media) | Upload and organize images and files. |
| [People](/docs/editor-guide/people), [Statistics](/docs/editor-guide/statistics), and [System](/docs/editor-guide/system) | Manage users, review site statistics, and run system tasks. |
| [The assistant](/docs/editor-guide/assistant) | Describe a change and let the assistant draft it. |

## Languages and accessibility

The admin interface, sign-in pages, and approval pages ship in English (`en`), Norwegian Bokmål (`nb`), Danish (`da`), Swedish (`sv`), German (`de`), and French (`fr`). They are tested against WCAG 2.2 AA. Choose your language in **Settings**.

## For developers

Add the admin to an ASP.NET Core host with `cms.AddAdmin()` from `Aronia.Admin`. It uses the same [Authoring API](/docs/topics/apis) as the [CLI](/docs/ref/cli) and [MCP](/docs/topics/agents). Previews read through the Query API under a preview token. Every action runs through the same permissions, validation, and approval rules. For desktop developer tooling over the same API, see [Aronia DevTools](/docs/ref/devtools).

For the developer details behind what editors see, read these references:

- [Field types](/docs/ref/field-types) for form attributes, computed properties, and label files.
- [Live preview and click-to-edit](/docs/topics/preview) for the preview stream, stega marks, and comparison colors.
- [Authoring API](/docs/ref/authoring-api#presence-and-live-stream) for presence, the live stream, and edit leases.
- [Configuration](/docs/ref/configuration#platform-surfaces) for `Aronia:Live`, `Aronia:Leases`, and `Aronia:History`.

## In this section

- [Pages and entries](/docs/editor-guide/content): Find, make, move, unpublish, and delete pages and entries, and look after redirects.
- [The entry editor](/docs/editor-guide/editor): Edit on the page or in a form from your content model, then publish, schedule, or ask for approval. With write mode, autosave, history, live presence, field claims, and edit leases.
- [Browse and edit on the page](/docs/editor-guide/preview): Browse the site as it will be, and edit text, images, links, and lists directly on the page.
- [Requests and review](/docs/editor-guide/review): Request approval, review what a request changes, compare the pages before and after, and approve, publish, or schedule it.
- [The assistant](/docs/editor-guide/assistant): Request edits in plain language, point to elements on the page, and review the assistant's changes in a request.
- [The media library](/docs/editor-guide/media): Upload assets, manage alt text and focal points, and check where each asset is used.
- [People](/docs/editor-guide/people): Inviting teammates, roles, connected apps, recovery links, and disabling or removing accounts.
- [System](/docs/editor-guide/system): Webhooks and delivery logs, background jobs, parked event-handler failures, events, and sites.
- [Statistics](/docs/editor-guide/statistics): How to read views, searches, bot fetches, and findings to act on in the admin.
- [Editing together](/docs/editor-guide/together): Presence, field claims, live updates, and edit leases for concurrent editing by people and agents.

Source: https://getaronia.com/docs/editor-guide
