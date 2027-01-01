# Editing together

Presence, field claims, live updates, and edit leases for concurrent editing by people and agents.

> **At a glance**
>
> People and agents can edit the same entry at the same time.
>
> - The [page tree, lists, and editor](/docs/editor-guide/together#presence) show who has an entry open for editing and which agents wrote to it in the last minute.
> - Open screens [refresh automatically](/docs/editor-guide/together#live-updates) over one live stream shared across browser tabs, falling back to polling when unavailable.
> - Fields you edit are [claimed for you](/docs/editor-guide/together#field-claims). Colleagues see them read-only with your name and **Take over**, while other fields remain editable.
> - [Whole-part edit leases](/docs/editor-guide/together#edit-leases) cover structural actions, API clients, and agents, and are advisory unless `Aronia:Leases:Blocking` is `true`.
> - [Settings](/docs/editor-guide/together#for-developers) for presence, live updates, field claims, and edit leases are in Configuration.

Presence, field claims, and edit leases keep work apart when more than one person, or a person and an agent, edits an entry. None of them merges concurrent edits inside a single formatted text field: a formatted text field is claimed as one field.

## Presence

The page tree, entry lists, and editor show who currently has an entry open for editing, and any agents that wrote to it in the last minute. Read-only viewers are not shown. Avatars display the editor's name.

- **Agents:** Shown as the user they act for, labeled "through an agent", along with the client name and request. Agent conversations are never exposed. See [Agents](/docs/topics/agents).
- **Visibility:** Presence in a request or site you cannot access is hidden.
- **Clearing:** A closed tab clears within a minute.

## Live updates

Open admin screens refresh automatically when their data changes, covering entries, entry history, Today, requests and reviews, approvals, and the events list.

You are only told about changes to content you may see.

If the connection drops, entry, review, Today, and approval screens poll every 30 seconds, while lists and the event log refresh when the window regains focus. The admin reconnects by itself and shows what it missed.

## Field claims

A field claim is an edit lease on a single top-level field. Because drafts merge at the top-level field level ([drafts and changesets](/docs/topics/changesets#field-level-patches)), a formatted text field or component list is claimed as one unit. An invariant field shared across languages has one claim across all of them.

- A claim starts on the first keystroke or edit, not when focusing or clicking into a field. Browsing claims nothing.
- It ends when you leave the field and your save completes, or when the form closes. Active claims renew while you edit and expire after 2 minutes.
- Fields claimed by someone else appear read-only with their name and a **Take over** button, while other fields on the entry stay editable.
- When the same picture's alt text is shown in more than one field, its rows share one claim and one lease: **Take over** or **Take back** in one row applies to every row showing that picture. While a field is open over the page, only that surface holds the picture's claim, not the form underneath.
- Taking over waits up to 8 seconds for the other editor's pending changes to save. Their form switches to read-only with a **Take back** button.
- Takeovers never lose unsaved text. The displaced editor can keep typing until leaving the field, after which the form holds the text with a **Copy unsaved changes** button and saves a checkpoint in entry history. Only taking the claim back submits those changes.

Actions that affect the whole part, such as reordering a component list, restoring a version, or discarding a draft, require a whole-part lease. They wait for active field claims in that part to finish unless you take them over, and the admin names who holds them.

## Edit leases

Some actions need the whole entry for a moment: reordering components, restoring a version, and discarding a draft. Agents and tools that write to an entry from outside the admin take the whole entry too. They then hold an edit lease, which covers every field at once. Nobody can take one while others are editing fields of the entry, unless they take over.

- Your browser tabs count as one editor. An agent acting for you counts as another, separate from your own open form.
- If you write to an entry someone else holds, you get a warning that names them. Your site can be set to refuse the write instead.
- Publishing isn't stopped by a lease, but the publish dialog names anyone who is still editing.

## For developers

Presence, live updates, and leases are set with `Aronia:Live` and `Aronia:Leases` (see [Configuration](/docs/ref/configuration#platform-surfaces)). [Authoring API](/docs/ref/authoring-api#presence-and-live-stream) has the live stream's events and the lease operations.

Source: https://getaronia.com/docs/editor-guide/together
