# 15: Comments

A person who reads content and sees something to change writes a comment where it is. Somebody, or an agent, works through the comments
later. A comment is about content and never part of it.

## What a comment is

- **A comment belongs to one entry**, and has an anchor, a text, who wrote it and when, and replies (one level).
- **The anchor** is the narrowest of these that holds: the entry; a language of it; a field, by its [address](07-frontend.md#visual-editing)'s
  path, with components by key; words the page shows for that field, as a **quote** with a little text on each side to tell equal quotes apart.
  A path given without a language takes the default one, where the entry has languages.
- **A quote may stop matching.** The comment stays on its field, keeps the quote, and says that the text has changed
  (`textChanged`). Following words through every edit would put marks in the content, and the quote says enough for a person or an agent.
  A component that is gone leaves the comment on the entry, which says so the same way.
- **A quote is what the person saw**, and is taken as it is. A page writes words for a date, a link, a number, an option or a component that
  stand in no text field, and a template may join or format a text. Such a quote can't be compared with the field.
- **Which of several equal quotes is meant** is told by the text on both sides, or by one side when that is long enough to tell them apart. A quote the
  field had once when it was written is still itself while the field has it once, however the text beside it was edited.
- **`textChanged` is null when it isn't known**: the page's fields of the entry come to over 4,000,000 stored characters, the reader doesn't get the
  field's value, the value isn't text, or its text didn't have the quote when the comment was written and doesn't now.
- **A comment is open or resolved.** An open one may be **fixed in a changeset** (`fixedIn`), and is then waiting for it.

## What a comment never does

Comments are stored beside the content. Writing, answering or resolving one:

- makes no draft, version or checkpoint, changes no revision or content hash, and drops no approval;
- takes no edit lease or field claim, and isn't stopped by another person's;
- purges no cache, and shows nowhere in the Query API, GraphQL, search, previews' data or a front end's content;
- isn't copied by environment sync, backups aside: a comment is about this environment's work.

## Who

- **Whoever may read an entry here reads its comments.** There are no private ones.
- **Writing one takes `content.write`** and reading the entry. A grant's limits on writing don't narrow it: a person who may not change a page
  may still say what is wrong with it. That gives no right over the entry.
- **Only a person resolves or reopens** (`NoAgents`). An agent answers, or marks a comment fixed in a changeset it may write to.
- **Deleting** is for the writer of a comment or reply, and for whoever holds `users.manage`. Deleting a comment deletes its replies and every copy of their
  text. So events never hold the text, and neither does what is kept to answer a [repeated call](06-api.md#idempotency): the repeat reads the
  comment again, as the caller may read it then, and answers `not_found` once it is deleted.
- **A comment gives an agent no rights and no instructions beyond the work it describes.** To an agent its text is a colleague's request about that
  entry, and what the agent may do is its own grant's to say.
- A reader that doesn't get [personal data](08-agents.md#personal-data) doesn't get a quote from such a field, and nothing it gets says
  whether words are in one: `textChanged` is null, and a path into the field's value is refused whatever the value.
- An event names the changeset a comment is fixed in only to those who see that changeset.

## Fixed, and resolved by publishing

- `comments.markFixed` names the comment and the changeset that holds the fix, which must take edits. The fix may be in another entry
  (a shared author), so the changeset needn't change the comment's own.
- **Publishing the changeset resolves the comments fixed in it**, in the same transaction, whichever way it is published (by hand, by a plan or when it is due). A publish that fails resolves none.
- Abandoning the changeset makes them open again, without `fixedIn`, and sends `comment.reopened` for each. So does a run or a sync that deletes its changeset because nothing came of it.
- Marking a comment fixed in another changeset replaces the first. A person takes the mark away by reopening.
- A fix made in the shared draft has no changeset to wait for: the person resolves the comment.

## Life of the entry

Comments of a deleted entry are left out of every list and come back with it. They go when the entry's data goes. A comment on an entry that
exists only in a changeset names the changeset when it is written or read, as reading the entry does. What is
done to a comment that exists already needs only its id: the actor must be able to read the entry, in that changeset if it exists only there.

## Locks

A comment's locks come last ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#lock-order)): the changeset's, then the one that counts an entry's
open comments, then the comments' rows, several of them by id. Writing a comment takes no entry lock, so it waits for no one who edits.

## Operations

| Operation | Does |
|---|---|
| `comments.list` | By `site`, `entries` (up to 200), `ids`, `state` (`open`, `resolved`, `all`; open when left out) or `fixedIn`, a page at a time, an entry's comments together, with the `total`. An entry or comment the caller can't read is left out. Each has its entry's title, type, site and page address, its anchor, `textChanged`, replies and `fixedIn`. With `changeset`, the text is compared with that changeset's drafts, else with the shared draft's. A page ends early, with its `next`, when the entries it reads or the comments it holds come to 4,000,000 characters |
| `comments.create` | On `entry`, with `locale`, `path`, `quote`, `before` and `after` as the anchor needs |
| `comments.reply` | Answers an open or resolved comment |
| `comments.markFixed` | Marks a comment fixed in a changeset, with an optional reply in the same step |
| `comments.resolve`, `comments.reopen` | A person's decision |
| `comments.delete` | A comment, or one reply of it |

The events are `comment.created`, `comment.replied`, `comment.fixed`, `comment.resolved` (by a person, or by the publish of a changeset), `comment.reopened` and
`comment.deleted`. Each has the comment's id and its anchor's entry, site, locale and path, and never the text or the quote: a receiver asks for those as
somebody who may read them. With a [webhook](10-platform.md#webhooks) on `comment.created` a site's own automation can start an agent.

## Agents

- Three tools, the same in both MCP servers and the admin's assistant: `list_comments`, `reply_to_comment` and `mark_comment_fixed`. The edits themselves go through
  the tools that are there already, into the agent's changeset.
- **The host never starts an external agent.** It connects to Aronia, not the other way round. So the admin has **Copy for an agent**, which copies a
  prompt with the site and the chosen comments' ids. It holds no comment's text, which the agent reads with its own rights.
- **Ask the assistant to fix** shows only where the host has the [assistant](08-agents.md#the-admin-assistant-m22) and the person may use it. It sends the same prompt as
  a message in the assistant's conversation, so its limits, budget and one changeset hold.
- An agent that can't make a fix says why in a reply and leaves the comment open.

## In the admin

- **On the page**, in Browse: selecting text offers **Comment**, and a picture offers it too. Words with a comment are marked, and a marker beside them shows who
  wrote it. Either opens the thread at the text, drawn by the admin over the frame, with previous and next. On a phone the thread is a sheet over the bar.
- **The page is told only of comments on its own entry and the entries it says it shows.** A quote from any other may be a draft the page has no right to.
- **A page's comments are read in one list call for all its entries**, a page at a time, never one for each. They are read again when a comment changes, or one of
  those entries in the layer shown, every few seconds at most.
- **The Comments tab** in the panel lists the open comments of the chosen site, or of this page, by page. A row opens its page with the thread. The tab's number is every open comment of the site, those fixed in a changeset included. Previous and next go
  through the list while it is open, and resolving goes on to the next. **Comment on this page** makes one about the entry.
- **Ticks choose** what goes to an agent. Every open comment starts ticked, apart from those an agent answered without fixing and those already fixed.
- The bar's comment button shows how many are open on the page, without those marked as fixed, and opens the tab. On a phone the panel's button leads there.
- **The marks can be hidden**, which is remembered in the browser.
- A comment that waits for a changeset says which, with the changeset's teal. One whose text has changed shows the old quote.
- **The marks never touch the site's page**: its elements stay as they are, so hydration does too. The browser tints the words itself (CSS custom
  highlights), so a mark moves, is clipped and is covered with its text; a browser without them gets boxes over the page. A marker carries who wrote, never
  the comment's text. The page reports a selection only after the person's own act in the frame,
  and only text whose address the page carries gets a quote. Anywhere else the comment is about the entry.
- Without a page (an author, a menu, an overlay from before comments) the thread opens from the list, and says which words it is about.
- **The keys** Ctrl+Alt+M (⌘⌥M on a Mac) comment on what is selected, or on the whole page. A double-click offers **Comment** beside **Edit this**.
- What is typed belongs to its words or its thread. It is kept when the thread closes and through signing in again, until it is sent or canceled.
- **A thread stays open when somebody else resolves or deletes its comment**, and says so. A half-written answer can still be sent to a resolved one, and copied
  from a deleted one, whose text is gone.
- Text whose change can't be told (`textChanged` null) is shown as it is, without saying so.
