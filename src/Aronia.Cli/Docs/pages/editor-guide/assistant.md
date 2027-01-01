# The assistant

Request edits in plain language, point to elements on the page, and review the assistant's changes in a request.

> **At a glance**
>
> The optional built-in assistant lets editors without an MCP client draft content changes from the admin panel, using only your own permissions.
>
> - Nothing goes live automatically: on its first write it makes a request (or writes to one you pick beforehand) in [where its changes go](/docs/editor-guide/assistant#where-its-changes-go), and it can never publish, approve, or write to the draft ([what it can and can't do](/docs/editor-guide/assistant#what-it-can-and-can-t-do)).
> - Deletes, and moves that widen who can read a page, pause for your confirmation in [when it asks you first](/docs/editor-guide/assistant#when-it-asks-you-first), with a 10-minute timeout.
> - Use **Point** to [point at something on the page](/docs/editor-guide/assistant#point-at-something-on-the-page) so the assistant targets that exact field after saving your latest edits.
> - Under [privacy and limits](/docs/editor-guide/assistant#privacy-and-limits), conversations live only in your browser tab, read content goes to your host's AI provider (excluding personal-data fields by default on a best-effort basis), and only one response runs at a time.

The **assistant** is a built-in AI agent in the admin. Describe a change in plain language, let it draft the edits in a request, and then review and publish the result. (The CLI and MCP call a request a [changeset](/docs/topics/changesets).) It is designed for editors who do not connect an external AI client over [MCP](/docs/topics/agents).

The assistant is optional. Its tab appears in the panel when configured on the host and permitted by your role. On non-production hosts running a [database restored from another environment](/docs/how-to/backups#what-restored-mode-holds-back), the assistant stays hidden until the database is adopted; production hosts keep calling the provider. To enable it, see [Add the admin assistant](/docs/how-to/assistant).

## Ask for a change

Open the **Assistant** tab, or type a prompt in quick search (`Ctrl+K`, or `⌘K` on macOS) and choose **Ask assistant**. Then describe what you want:

> Make the summaries of the three newest articles shorter, at most 30 words each.

The assistant knows your current context: the open page or entry, its language, where your edits go, and today's date. Requests like "translate this page to Norwegian" work without naming the page. Each action appears inline in the conversation (for example, "Updated *Garden talk in April*") with a link to the entry. External links in answers display their hostname beside the link.

Click **Stop** to cancel a response early. The conversation stays open in the tab, and any edits already written remain in the request. The stopped turn lists the actions it finished, so review them before sending your next prompt.

You can keep working in the admin while the assistant responds. A badge on the tab signals when it finishes, needs confirmation, or fails.

> **Screenshot of the admin**
>
> 1. **Panel:** the conversation thread with its active request at the top.
> 2. **Request:** created on the first write, with **Open** to review changes.
> 3. **Log:** each action as a line (for example, "Updated *Spring opening hours* (en)") linking to the entry.
> 4. **Message box:** enter your prompt; fields selected with **Point** appear here as chips.

## Where its changes go

Nothing the assistant writes goes live until a person publishes it.

By default, the assistant creates a new request on its first write, owned by you and named after your prompt. A card at the top of the panel provides **Open** to review it, plus **Preview** when you can create preview tokens and the request's sites have a preview URL. After the first write, the assistant offers **Switch to request** so you can watch its edits on the page and in the form; the admin never switches automatically.

Before sending your first message, use **Work in** to target an existing open request instead. The assistant becomes a contributor to that request, triggering any approval rules configured for agent edits.

> **Warning: The assistant's first edit clears an existing approval**
>
> Editing an already approved request invalidates its approval.

Click **New conversation** to start fresh. If the conversation created a request that still has entries, the admin asks whether to keep or abandon it. Empty, finished, or pre-existing requests are left untouched. You [review and publish](/docs/editor-guide/review) assistant requests under the same approval rules as any other request.

## When it asks you first

Deleting an entry or moving a page into a more public section requires explicit confirmation. The assistant describes the effect and prompts you to click **Apply** or **Decline**.

> **Note: Expired confirmations change nothing**
>
> Confirmation prompts expire after 10 minutes. Clicking **Apply** after expiry does nothing; click **Decline** and ask again.

## What it can and can't do

| It can | It can't |
| --- | --- |
| Find, search, and read entries, history, and references | Publish, schedule, approve, or abandon requests |
| Read the page tree, compare entry versions, and inspect requests | Write to the shared draft or another request |
| Create and update entries and add languages | Change entry visibility directly (a confirmed move into a public section can widen access) |
| Move, delete, and restore versions (deletes and visibility-widening moves require confirmation) | Upload or view images |
| Validate requests and request approval | Manage users, webhooks, jobs, or the content model |
| Read entry and site statistics, search terms, and findings |  |
| List redirects and trace URLs |  |

The assistant inherits your permissions and never exceeds them. If you cannot edit an entry, it explains why the action was refused. If a colleague has [claimed a field](/docs/editor-guide/together), the assistant warns you only when its edit changes that field. A claim never blocks the write. If a colleague holds a lease on the entry, the assistant warns you, or refuses the write if your site is configured to block on leases. Your own open form never blocks the assistant. A successful write shows the assistant as present on the entry for a minute.

## Point at something on the page

While viewing a page on [the stage](/docs/editor-guide/preview), click **Point** and then click any field-backed region (such as a heading or image) to attach it to your prompt as a chip (for example, "*Heading* on *Spring sale*"). **Point** is disabled on regions that cannot be targeted. Add your instruction, such as "make this shorter", and send.

Unsaved inline edits on the page are saved before the prompt runs so the assistant reads your latest text. If saving fails, the prompt waits until you fix the error.

## Privacy and limits

- Conversations live only in your browser tab, never on the server, and clear when you close the tab or sign out. Signing out also redirects other admin tabs in the same browser to the sign-in page, discarding any unsaved text there.
- Your prompts and the content the assistant reads are sent to your host's AI provider. Fields marked as personal data are excluded from reads and search excerpts unless the host explicitly allows sending them.
- If a daily usage budget is configured, the panel displays your remaining balance and resets at midnight UTC.
- Only one assistant turn can run at a time. If another tab is generating a response, wait for it to finish or stop it there.

> **Warning: The personal-data exclusion is best effort**
>
> Titles and slugs can still contain personal data.

Source: https://getaronia.com/docs/editor-guide/assistant
