# 13 Admin

The goal: an editor who never opens a terminal writes, illustrates, translates, reviews and publishes a site's content
in the browser, and sees and approves the work agents did.

The admin calls the Authoring API only, holds no rules, and can do nothing the CLI and MCP can't
([ADR 0024](../adr/0024-admin-on-react-and-tanstack.md)). Every rule it seems to apply (a required field, a child type, an
approval, a lease) is the core's, and the admin shows what the core answered.

## Scope

- **Who it is for: editors, and the people who run the site's integrations.** Editors do content work. The people who
  look after webhooks, jobs, event handlers and the event log have the System section. They are defined by permissions, not a role of their own.
  Developers keep the CLI, MCP and plans. What only developers need (schema plans beyond their approval page, tokens, runs, sync,
  GraphQL documents) stays there.
- **A complete way to edit.** An editor can do every content task by hand. Agents work in their own changesets
  ([08](08-agents.md)), and the admin is where people review, preview, approve and publish that work. A host can add
  [an assistant](#the-assistant-m22), an agent like the others. The host stores no conversation ([01](01-vision-scope.md#non-goals)).
- **One app at `/admin`**: one bundle, one sign-in, one CSP. The addresses that the CLI and MCP hand out for approvals,
  `/admin/changesets/{id}` and `/admin/schema/plans/{hash}`, keep working.
- **Devices.** Desktop first, and usable on a tablet and a phone ([On a phone](#on-a-phone)). Pages side by side and the tree's
  drag and drop are for wider windows.
- **Languages.** The admin's own text is in English, Norwegian Bokmål, Danish, Swedish, German and French, and so are the model's labels where the model translates
  them ([Languages](#languages)).

## Structure

Every page has the same three parts ([ADR 0045](../adr/0045-one-stage-for-browsing-editing-and-reviewing.md)):

- The **panel** on the left is where a person picks.
- The **stage** shows the thing itself: the page on the real site, an entry's form, or a section such as People.
- The **bar** at the foot of the window says where the person is and where edits go, and holds the page's modes and its one main
  action.

Sections, actions and fields the person may not use are hidden or disabled, from `access.mine`
([Permissions in the admin](#permissions-in-the-admin)).

**The panel** has three tabs:

| Tab | What it holds |
|---|---|
| **Site** | [Find](#find), the site switcher, New content, the page tree and [Also on the site](#content) |
| **Today** | [What needs the person now](#today), with the number of reviews that wait for them |
| **Assistant** | [The assistant](#the-assistant-m22), only on a host that has one and for a person who may use it |

Its foot, under every tab, has [Forms](#forms), [Statistics](#statistics), [People](#people) and [System](#system), each only for those who have it,
and the person's menu with [Settings](#settings) and Sign out.

- **Beside the page from 1180 px, over it below that.** Over the page it is closed on every load, and the page behind it is `inert`.
  Picking something, another page showing, Escape or a press on the page closes it.
- **It stays as the person left it**, open or closed and on which tab, kept per person in the browser. The first time it is open on
  Site, or on Today when the first address is `/admin`. What is kept names no content, so signing out leaves it.
- **A tab out of sight is kept**, scrolled to where it was. It takes no focus, says nothing and reads nothing, except the number of
  reviews.
- **A page can lend a tab its content** while it shows: a review its entries, a list its filters. The person's own choice of tab isn't
  forgotten, and the assistant is never pushed away.

**The bar**, from the left: the button for the panel, the address as steps, the modes, the save state, the
[Edits go to](#where-edits-go) switch and the main action. There is at most one main action. The panel's button always shows how many reviews wait,
and while the panel is closed also that the assistant waits.

- **Its shape goes by the room there is, measured in the text's own size**, so larger text gets the smaller shape and parts never
  cover each other.
- **F6** goes from the panel to the page, to the bar and to the entry's open drawer, and Shift+F6 the other way. Each part gets the focus
  where it last had it.
- After a change of page the focus moves to the new page's main heading, so a screen reader hears where it is. A skip link leads to
  the page.

### Today

What needs the person now, and what they were doing. The sections come in this order, and an empty one isn't drawn. Before them all comes what [couldn't be taken off the site](#publishing).

1. **Sent back to you**: their own work with the editor's comment, until they ask again. It opens in Edit.
2. **Waiting for you**: reviews this person can give, as the core says (`awaitingMyReview`), without those they asked for themselves.
3. **With an editor**: their own work that waits, by the names of who can approve it, or is approved. It follows the editor without a reload.
4. **Carry on writing**: their own unpublished edits in the shared draft and their own open changesets, newest first. A file nobody described isn't writing.
5. **In progress**, **Scheduled** (soonest first) and **Published lately**.
6. The first findings of [Statistics](#statistics), and a link to all changesets.

- **A changeset is in one section only**, so nothing looks like two jobs.
- **An entry's row opens it in the shared draft**, and says so when that leaves the changeset the tab works in. It opens in Edit, with the caret at the
  end of the text ([Write mode](#write-mode)).
- With nothing at all it says how to begin, with New content.

`/admin` opens the site's first page that the person may read. Where there is none it is a plain welcome that says how to begin.

### Find

One box at the top of the Site tab. Ctrl-K, or Cmd-K on a Mac, focuses it from anywhere and opens the panel. Two places take the key
first: rich text, where it is the link picker, and an open dialog.

- **It finds** the current layer's entries, drafts included (`entries.search`), changesets, people for those who manage them, and
  sections, and asks the assistant. If nothing has all the words, it shows what has some. Creating comes last.
- **Titles come before texts**, whatever the type, and Enter opens the best match.
- **A path or a URL** offers the page there, as the core resolves it, or shows its refusal.
- **Enter waits for the answer** to what is typed, never an older one.
- **Escape** clears the text. Pressed again, it gives back the panel, tab and focus as they were.
- **The entries opened lately** show before anything is typed. Each opens in the layer it was opened in. They are kept per
  person in the browser. Signing out forgets everyone's.

### On a phone

- The page comes first, with the panel closed. The panel covers the page down to the bar.
- **The bar is one line**: the page's name, the main action and a **"…"** menu, which holds everything else the page puts in the bar.
  Editing has one **Edit** button, lit while the person edits. Pressed again it goes back to browsing.
- **What is fixed at the window's foot stands on the on-screen keyboard**, and the control or the line being typed in stays in view.
- **The text's tools** come over the bar with the caret, on one row that scrolls sideways.
- Targets are 44 px, and inputs have text of at least 16 px, since iOS zooms in on smaller ones.
- **In a low window** (a phone on its side) what is otherwise kept in place scrolls with the rest. While the keyboard is up there, the text's tools take the bar's place. The bar keeps it while something typed isn't saved or waits for a choice.

### One person per page

A page is one person's from its first token until it is closed.

- **When they sign out, the browser's other tabs hear it** and go to the sign-in page. A tab that slept through it finds out at its next token: when that
  is another person's, the call isn't repeated.
- **The page is taken down first**, with its open forms, what was typed in them, everything it had read and what the tab keeps for the
  person (the changeset it works in, what it kept over a step-up, the assistant's conversation). Nothing asks about unsaved text.
- The address then loads again for whoever is signed in. The same person signing in again goes on where they were.

### Pages that load when opened

Most pages are scripts of their own, from files named by their content. A tab opened before an upgrade asks for names the upgraded
host no longer has.

- **If the host now serves another build**, the tab reloads there by itself, once for each build, so hosts that answer with
  different builds in turn never keep it reloading.
- **In every other case** the page's place says that it couldn't load, with **Reload**, and the rest of the admin stays.
- **It never reloads by itself when that would take work with it**: while the assistant has a turn on its way or unsent text, or when
  the person has gone on to another page. Leaving a form writes what isn't saved, or asks, before the next page's script is asked for.
- A part of a page in use never reloads it.

### The admin follows the chosen site

With more than one site the **site switcher** offers **All sites** and each site, named by its label in the UI language, else its
origin's host, else its id. The choice is per tab, and opening a page moves it to that page's site unless All sites was
chosen. A new tab begins in the site the person used last on the device, else on All sites for someone who reaches several.

- **A site's mark** is its favicon, read from the site's origin, else its letters on a tint picked from its id. The name is always beside it.
- **Follow the choice:** Today, the Changesets list and Find, with the shared entries too. A site the person didn't choose leaves nothing out of them.
- **New content** shows for anyone who may create something somewhere. Under All sites it asks which site.
- **Across every site:** the media library, People, System and a changeset's page.
- **One site always:** the page tree, a site's own types, its settings and its menus. Under All sites, Content is **Choose a site**, with a
  card for each. The Site tab then has only the types whose entries may be shared (`access.mine`'s `unsited`) and the media.
- **With more than one site**, a changeset is shown with the sites it touches, and a shared entry is marked *Shared*.
- **Preview goes by each site's own address** ([Preview](#preview)). An entry is previewed on its own site. A shared one is previewed
  through the pages that use it on one site: the chosen one, else the first whose pages use it and that has an address. A site without a
  preview address says which setting is missing (`Aronia:Sites:{site}:PreviewUrl`).
- **Shared entries under a site limit** ([09](09-security.md#grant-limits-m21)) are read-only, and say why, as the core's `sys.rights` says.

**Where a new entry goes** is one rule for every way of making one:

- A type with `[AllowedIn]` is offered only in its sites.
- A type that may be shared is made without a site.
- A type that needs a site goes to the one possible site. When several are possible it goes to the chosen one if it is among them, else
  the admin asks. From a reference field only the open entry's own site is possible.
- It gets the locale of the place it is made from when its site has that one, else the site's default.

The core refuses the rest.

## Where edits go

- **The shared draft by default.** Opening an entry and typing writes its shared draft
  ([03](03-content-model.md#the-shared-draft-the-everyday-flow)).
- **Working in a changeset.** The switch in the bar reads **Edits go to** and the layer's name. It picks an open changeset, or makes a new one.
  Every write (fields, moves, unpublish, delete, restore) goes there, and the tree, the lists and the page show the changeset's view.
- **While it waits for approval, or has it**, the switch says **With an editor** or **Approved**.
- **Agents' changesets** are edited (which makes the person an author), reviewed and published like any other.
- **Where a direct publish needs an approval**, [publishing](#publishing) goes through a changeset.

The choice is per tab, and is forgotten when the person signs out. An entry's address carries it (`?changeset=`):

- An entry opened while the tab works in a changeset opens there, and a link into one makes the tab work in it.
- **Switching asks the open form first**, as leaving the page does.

**The frame says which it is**: the switch and the bar's edge have the changeset colour, and screen readers get the words. A person who may only
read can only go back to the shared draft.

**A changeset that someone else closes never moves a person who works in it, and a finished one is never taken up on load.**

- An alert over the bar names one that stops taking edits, and its state, with **Back to the draft**.
- **Scheduling or publishing the changeset one works in** goes back to the shared draft, and a line says so with a link to it.
- **Asking for approval keeps the person on the entry**, in the changeset, which says that it waits ([Notes](#notes)). **Take it back** moves
  its edits to the shared draft again, with the media only it uses and what else the person ticks. What changed meanwhile is shown first. An empty changeset is abandoned.
- **An entry never joins a changeset that was sent** (waiting, approved, scheduled or sent back) by being opened or typed in. The changeset is read
  before the first write: once it is sent, the text goes to the shared draft ([Saving](#saving)), and while it can't be read, nothing is written.
  Adding one takes a choice: the switch, or **Add to the request**.
- **New content goes there too**, unless its parent or original is only in the changeset. The dialog says so.
- **A never published entry opens, and is written, only in the layer that has it.** When it moves to another, the open form follows with
  what is typed, and says so.
- **In the shared draft, an entry says that changes of its, or its taking down, wait or go live later.** When the draft is newer than what is scheduled it says so too, with
  **Update what is scheduled…** (`changesets.updateScheduled`): what is taken in, what it replaces, and whether somebody must approve it again.
- The admin reads a changeset before it starts in one or follows an address into it. From a finished one the tab goes to the shared draft, and a line says so once.

**An entry that exists only as a shared draft** is marked **Only in the draft** in a changeset's view, with **Add to the request**. A picker adds
it first, so that the reference publishes too.

## The entry editor

### Layout

The entry has the **stage**: its page, on the real site, from the window's top to the bar. The form generated from the model is in a
[drawer](#the-drawer), closed at first. There is no header and no toolbar over the page. What has the stage is one of three:

- **The page** ([Preview](#preview)). An entry without a page of its own (an author, a menu) shows the page that uses it. Where several do, the
  person picks one.
- **The document**: a `[WriteMode]` type in Edit ([Write mode](#write-mode)).
- **The form**: Translate, an asset, an entry no page uses, a site without a preview address, and a person who may not run
  `preview.createToken`.

Two rules hold whatever changes:

- **The page's frame is never remounted** by another entry, mode, drawer, tab or width. That would cost a new token, a new stream and
  the scroll position.
- **There is one form and one editor session** for each entry, locale and layer. The stage, the drawer and a field over the page write
  through the same session, and there is no second way to write.

While the next entry is read, the previous one stays on the stage, marked as busy.

### Modes

| Mode | What it does |
|---|---|
| **Browse** | The page works as on the site, and the admin follows its links to their entries. A double-click on text offers **Edit this**, which opens its field in Edit |
| **Edit** | Plain text is edited in place, and any other region opens its field over the page ([On the page](#on-the-page)). A `[WriteMode]` type shows its document |
| **Translate** | The form beside another language ([Locales and translation mode](#locales-and-translation-mode)), for a type with languages on a site with more than one |

An entry opens in Browse, and one just made opens in Edit. A mode that can't be had isn't offered, and with one left there is no
control. The mode is in the address and is kept from entry to entry, and each change is a step in the browser's history. A link to a
field (`?field=`) opens at the field.

**Browsing claims nothing**, so looking around the site keeps nobody out. In every mode a field is claimed at its first change
([Field claims](#field-claims)).

**An address without an entry** (a search page, a listing) still shows. The bar says that there is nothing to edit there, and offers the way back.
`/admin/preview?site=&layer=&path=&locale=` leads to the entry at that path, in Browse, or to such a page.

### The drawer

**All fields** in the bar opens it, with four tabs: **Fields** (the form, unless it has the stage), **Problems** (what the last check found),
**Details** (facts, numbers, visibility, where an asset is used) and **History**, also in the "…" menu.

- **The form is always there**, so autosave, conflicts, leases and problems work while the drawer is closed. A problem's **Go to field** opens
  the drawer at the field.
- From 821 px it stands beside the page, which is scaled to the room that is left. Below that it lies over the page.
- **Only the person's own choice is remembered**, open or closed and which tab. What the admin opens for them isn't, and over the page it always
  starts closed.

### The bar

What the entry adds to the frame's bar: the modes, how the page is shown (its width, the pages that use the entry, Reload, Open in a new
tab), the language, who else has the entry open, the save state, **All fields**, a **"…"** menu (Check for problems, Save a version, Duplicate,
Unpublish, Discard, Delete, each only for those who may) and the main action.

The main action is the next thing to do, one at a time:

1. **2 to decide**, when two texts wait for a choice. It goes to the first ([Saving](#saving)).
2. **3 to fix**, for an edit that was refused or a problem the last check found. It goes to the first.
3. **Publish…**, or **Ask for approval…** where the core says that it is needed.
4. **Nothing to publish**, or that it waits for approval, has it or is scheduled, as text.

Where the bar has no room for another button, a failed save makes it **Try again** until one arrives. Pressing it gives the text its caret back. A person who may neither publish nor ask has only the first two.

### Notes

A strip over the bar says what the person must know now, whatever has the stage: who else is editing, with **Take over**, and
changes that aren't saved. In a changeset that waits for approval, or has it, it says who asked or approved and when, with their message, who [can approve it](09-security.md#who-can-approve), and what
editing does: the request goes on waiting, but an approval has to be given again. It leads to the review, and to taking one's own request back. What is always so of the entry stands at the top of the form: that it can only be read and why, or that its
site has no preview.

### Write mode

A type marked **`[WriteMode]`** ([04](04-schema.md#editor-and-query-metadata)) opens in Edit as **one document** instead of its page. It is for
articles, guides and other entries that are mostly writing. The layout comes from the model alone
([ADR 0038](../adr/0038-write-mode-is-laid-out-from-the-model-alone.md)), and a new entry has its type's
[starting content](03-content-model.md#starting-content) already in place.

- **Every field without a `Group` is a place in the flow**, in form order. The first place, if a text field, is the **title**, and the
  text field right after it the **subtitle**. Rich text is written in place, a component list built in place as blocks, an asset is
  the picture, and any other kind its own editor with its label.
- **Every field with a `Group` is a chip** under the title, by group. The slug, computed and retired fields of no group come before them. A
  chip shows the label and a short value, and opens its editor in a popover.
- **Enter** in title or subtitle goes to the next place, **ArrowUp** at a place's start to the one before; both step over pictures.
- **The `/` menu reaches the entry's other places** ([The / menu](#the--menu)). Escape or **Back to where you were** returns the caret.
- **A list of components ends in a line.** `/` there, or a tap on a phone, opens the list's types. Text typed there becomes an item when exactly one
  allowed type is a text-only component.

**The caret goes where writing goes on.** An entry from **Carry on writing** has it at the end of its long text, else of the last text with something in it. A new page has it in its
first empty place. Entering a text at its start puts the caret in the first paragraph under leading headings, never in heading text. It is asked for once. **The first thing the person does ends it**, and so does a wait of some
seconds, so nothing that loads late takes the focus or moves the page.

The document is the form laid out another way, with the same rows, writes, conflicts, leases. Browse shows the entry's page. Translate and
assets never use it, and a region of the page can't be edited in place for these types.

### The form

- **Labels, descriptions, groups and order** come from the manifest. A field without a label shows its key.
- `[Hidden]` fields aren't shown. `[ReadOnly]`, `[Computed]` and `[Retired]` fields are read-only with everything inside them, and so are
  fields whose `requiresPermission` the person lacks. Nothing read-only is marked as required.
- **An invariant field** says that all languages share it. A change in any language's form changes it for every one.
- **In a changeset**, the fields it changes are marked.
- **A problem with a list item itself** shows on the item, folded or open.
- **Focus moves nothing.** A message or hint that shows when a field is entered or left has its room beforehand. Otherwise what a
  person presses below moves before the press ends.
- **A key press draws only the row it changes.** An editor that reads another field's value must subscribe to it.
- A folded list item keeps what is typed in it.

### Field editors

| Kind | Editor |
|---|---|
| `text` | An input; a textarea with `[MultiLine]`, or when the value already holds a line break (an input would drop it); `[Format]` (`email`, `url`, `color`, …) picks the input type |
| `number`, `decimal` | A number input (`decimal` keeps its string) |
| `boolean` | A toggle |
| `date`, `time`, `instant` | Native date and time inputs; instants in the browser's time zone, stored in UTC. An unreadable value is said at the field |
| `slug` | Generated from the title until it is edited by hand or the entry is published; an invalid slug stays unsaved, with the reason |
| `richText` | The rich-text editor ([Rich text](#rich-text)) |
| `link` | Internal (the entry picker) or external (a URL, checked for a safe scheme) |
| `ref`, `refs` | The entry picker, limited to the field's targets; `refs` reorder |
| `asset` | The picker over the media library, or an upload in place |
| `component`, `components` | A nested form per component; add from the allowed types, reorder, collapse, remove; extract to a shared component and inline back (`components.extract`, `components.inline`) |
| `object`, `objects` | A nested form; `objects` add, reorder and remove |
| `enum` | A select, or radios for up to five members; member labels from the manifest |
| `list` | Rows (chips for short text) |
| `geo` | Latitude and longitude inputs |
| `json` | A code textarea that checks the JSON parses |
| `blob` | An upload (asset types; [Assets](#assets)) |

- **Every editor is registered by key in one registry**, looked up per field by format then kind; without one, a kind shows as read-only JSON. A module's own field type will get its editor the same way ([04](04-schema.md#field-types)).
- **Placeholders** ([04](04-schema.md#editor-and-query-metadata)) show in empty inputs and in rich text's empty first paragraph.
- **Insert anywhere.** A new item in a list can go above or below any other, from the item's menu. The insert point between two items is for the
  pointer only, so a list gains no tab stop per gap.
- **A value that can't be sent yet** (a half number, invalid JSON, an unsafe link) stays marked in the field and is sent once valid.
- **The slug follows the title at every key press**, by a copy of the core's rule. Shared cases hold the two together.
- **A text that is emptied** is stored as `null` when the field is nullable, else as an empty text.
- **References** show the title in the form's layer, so an entry that isn't published has its draft's title.

**The entry picker** searches entries of the allowed types in the current layer, with title, type, status and locale. **Create new…** makes
an entry of a type the field takes: title and slug first (and a page's parent), then its own form in the same dialog. Once it exists, only **Done** closes and picks it; it is written where
the form's edits go. A create retried after a lost answer makes no second entry.
A `[RequiresTargetLanguage]` reference gives the new entry the open entry's languages, the edited one first, the others empty, and the dialog names them. One that fails is named, and the entry still picked. Made on its own, its languages are chosen where the site has several, from its default.

### Rich text

The editor is **TipTap** on ProseMirror, with open-source extensions only. Aronia's document format is the contract
([ADR 0007](../adr/0007-portable-rich-text-ast.md)): the node and mark names match, so no converter is needed.
An attribute a node lacked is left out at its default, so loading and saving changes nothing.

- **The field's `allow` decides** what the toolbar, shortcuts, menus and paste make. A stored document older than the
  field's restriction is reduced on load.
- **A heading has an empty paragraph to write in** before a non-paragraph block or the end. Never stored; its hint is the field's placeholder, never content.
- **Lists pasted from Word or Google Docs** become nested lists by level.
- **Components** stand at the top level, each with its type's form. A shared one shows and opens its entry. A key stays
  with its component when it moves, and a copy gets a new one.
- **The limits on nodes and nesting are the core's**, and a refusal shows on the field with text kept.
- **Pasted Markdown** becomes formatted text, directives as components. Pasted HTML is reduced to what the field allows, with a word processor's bold,
  italic, underline and strike.
- **A picture pasted or dropped** isn't taken. The field leads to the entry's picture field, as **Insert** does, or inserts a component with one.
- **A change from outside** (a colleague's save, a restore, Take theirs) changes only what differs, so the caret keeps its place. It isn't an
  undo step, and what was typed before it can't be undone after it.
- **Nothing it draws has a `style` attribute**, which the CSP blocks.
- **For a keyboard and a screen reader** the text is a named text box and the toolbar one tab stop: Alt+F10 goes to it and Escape back.
  A component's moves and removal are announced.

**The tools** of the text with the caret stand in one strip right over the bar, wherever on the stage the text is.

- **The strip's room is always there** in Edit and Translate, for a type with rich text one may write, so nothing moves as the caret comes and goes. Without a caret it says how to
  begin; on a phone only with the tools.
- **A field in a popover beside its region** has its tools in the strip too. **The drawer, a dialog and a phone's field drawer keep them in the field**, since they cover the strip or stand apart from it.
- **Undo** is always in sight, at the end.
- **Same as on the site**, or **Changed**, is said beside the tools, compared with the published version as the person types. Nothing is said where it isn't known or there is no room: an entry never published, a
  field all languages share in a type with languages, a field over the page, a narrow window.

**Links.** Link in the toolbar, or Mod-K, opens a picker beside the words.

- **The chosen words stay marked** while it is open, and its heading names them. One box finds a page or takes an address.
- **What looks like a web or email address comes first**, also without `https://`. "Node.js" is a title.
- Choosing links exactly those words at once. At a bare caret the page's title goes in.
- In a link it says where that leads, and changes or removes it. Removing it keeps the words.
- The anchor, the title and **Open in a new tab** (`newTab`) are options. A stored query is kept, not shown. A pasted `target="_blank"` is never `newTab`.
- **If someone else changes the words meanwhile, it says so and links nothing.**

#### The / menu

**`/`** at the start of a line, or after a space, opens a menu of what the field allows and its component types, filtered by what is typed after
it. Escape closes it and leaves the text. In write mode it also reaches the entry's other places.

**`@`** opens the entries the field may link to.

- **It opens only on a typed change**, never when the caret moves into old text, and never inside an email address, in code or where links aren't allowed.
- Drafts the person can read are found. Each entry shows its type and address, so two with the same title are told apart.
- **Choosing replaces only `@` and what was typed after it** with an ordinary internal link, whose text is the title in the form's locale. One undo takes it
  back to what was typed.
- The person may type on while the title is read. If the text to be replaced has changed by then, nothing is inserted, and that is announced.
- An entry that exists only as a shared draft is added to the changeset first. If that is refused, no link is made.

### Locales and translation mode

- **The language menu** lists locales and their status; a missing one offers **Add {language}…**
  (`entries.addLocale`), empty or copied; the locale is in the address.
- **A matched list** ([03](03-content-model.md#components)): an empty field hints another language's text. Removal asks first when another language has text or is unreadable, and offers Undo: unsent, it goes locally; else it waits for the result and reinserts at its place with its key, fields and `restoreTexts`; later text stays. Closing the toast, a later removal or leaving ends it; an open field shares the path. A language back without text is named. The menu marks missing texts; a limited grant edits texts only.
- **A type has languages when a field is localized**, as the core's variants do; `types[].localized` is only a default.
- **Translate** shows that locale's value read-only beside each localized field, by key in lists; **Copy** takes it over. Invariant fields aren't repeated; the other defaults to the site's.
- Stage follows form's locale.

### Saving

- **Autosave.** A change is written a second after typing stops, at once on leaving the field, navigating or hiding
  the tab. While typing goes on, the first words go after half a second, then every five. Each write has its changed paths, the last revision seen
  and an idempotency key. One that didn't arrive is tried again every 30 seconds in a visible tab, and on reconnect.
  Leaving with something unsaved asks.
- **Concurrent changes.** Each unsent change remembers its base value. When the form takes a newer draft, the change is kept
  if its place still holds that value, dropped if it already holds the new one, else it is a conflict. In rich text, changes to different blocks join.
  Nobody's save is overwritten unseen.
- **A value is compared by what it refers to**, so publishing a referenced entry is no conflict.
- **A refused change is held.** The draft is read again first; if it moved, the change is rebased as after a conflict. Otherwise the changes the refusal names
  are held with the core's reason, and the rest is sent. One that names none (a blocking lease, say) holds them all; each can be
  tried again, changed or discarded.
- **A changeset that closes under a writer** (published, scheduled, discarded, sent, or the entry taken out): what isn't saved goes on in the shared draft, in the same form;
  a notice says so. The browser keeps it till then. Once published, it goes there by itself and says the entry is live, with a link.
- **Save a version** makes a checkpoint (`drafts.checkpoint`) with an optional note.
- **Undo** is the field's own while it has the focus. Anything larger is History.
- **Discard** removes the current layer's draft (`drafts.discard`), for one language or all, after a dry run; history keeps it.
- **A write of another kind** (a restore, say) waits for what was typed, and takes what is typed meanwhile
  with it. When the draft moves (scheduled, say), the form takes no text until the next one is there.

**Deciding between two texts.** Two texts wait for a choice when someone else saved over what the person typed, or a publish changed a
field under the draft in a changeset (a conflict marker).

- **The bar's 2 to decide leads there**, in Edit: over the page, or in the drawer where the page doesn't show the field.
- **Keep mine, Take theirs, Keep both (theirs, then yours) in a text, or a third text and Done.** In rich text only for blocks both changed. The next one opens then.
- **What isn't chosen is in the history first**, in its writer's name.
- **Typing never decides**, and where someone is writing their text stays, with the choice beside it.
- Markers are resolved for each field (`drafts.resolveConflicts`).

**History** (`entries.versions` with `together`, `entries.events`) has one row for each save or publish of the entry: who made it, when, and which fields it changed. A writer sees one article with one
history, so a language's text and the shared fields are never two rows.

- **A version picked shows on the stage**, with what differs from the draft marked. Only what is published now and both sides
  of a published changeset have a page. The others show the differences as text, and say why.
- **Bring back** takes all of it or one field into the current layer (`entries.restoreVersion`), the language's text and the shared fields in one write. Where one of them isn't known as it was then, the stage says so and shows and brings back the other alone. It asks which of them when both differ, or when the
  shared fields change other languages too, which it says. **Undo** takes that back while keeping what anyone changed in those fields since.
- **What the marks show is the restore's own dry run.** If someone saved meanwhile, nothing is written and the new differences show.
- **In a changeset** the history is asked for the entry alone, and with the changeset only when the entry exists nowhere else, since
  its filter hides the shared versions.
- **A changeset is named by its title**, linked for those who may read it.

People who act through the admin are named as themselves. Any other client is "through an agent".

### Validation

Draft writes accept incomplete content and return problems as warnings. Publishing refuses them ([04](04-schema.md#validation)). Each write's
problems show on their fields as they come back.

- **Check for problems** runs `changesets.validate` or `entries.validate`, reads that a writer who may not publish can run, and lists every problem of
  this entry with a link to its field, in its language's form. A problem goes when its field changes, and the core is asked again after the save.
- **When only other entries have problems it says so** and links to the changeset. It never says there are none while the changeset can't
  publish.
- A changeset's page lists the problems by entry, and says when the list stops at 100.
- **Pages that would be under each other** (`treeCycle`) are listed by title, with what to do: another parent for a move, a page moved out of the
  loop for a changeset.
- **Validation stops after the first phase with problems**: entries, then routes, then scheduled changesets. The first two list all of theirs.
  Of scheduled changesets, only the first one broken is reported.

### Publishing

- **From the shared draft**, Publish… opens a dialog about the open entry, which is ticked. The person's other unpublished edits, then
  others' with their names, are listed under it, unticked: the site's own and those without a site, but none whose shared draft moved into a changeset. One dry run of `entries.publish` for everything ticked says what each would publish, or its problems, linked.
- **A ticked entry with a problem stops the publish** until it is unticked.
- **The person chooses the languages.** Only the open one is ticked. Each says who edited it, or why it can't go. A lease only warns.
  Shared fields go with any language, and alone when only they changed.
- **A matched list's languages enter a changeset together.** The dialog names them, with what is missing in any that isn't ready. A save in any of them since the check stops the move.
- **Another tab showing a changed language** reads it again, and reloads its page once nothing is open or unsaved.
- **What is ticked goes live together or not at all** ([06](06-api.md#publishing-entries-together)).
- **An entry that needs another one live** names it. **Tick both** is offered when a second dry run says it solves this, else the row says why.
- **A picture or file a ticked entry needs is ticked with it when not live.** It follows when unticked.
  So does a published picture described anew there. Any other entry it refers to is named, with what to do.
- **What will be missing on the site is said above the buttons**: each reference that won't be live. A changeset's review and
  publish dialog and Check for problems do too, and name pictures without a description unless marked decorative.
- **Right before anything goes out**, what is typed is saved, or it stops. If something ticked changed since the
  dry run, it stops and shows it as it is now. A change in a language that stays a draft doesn't stop it.
- **Schedule…** and **Ask for approval…** move what is ticked, by language, into a changeset named after the entry, then
  schedule it or ask for its review, naming who can approve it. Others' leases and what would stop it are shown first.
  Shared fields that can't be read go along, and the dialog says so.
- **A step that fails keeps what was made**, says where it stopped, and **Try again** goes on. An empty changeset is abandoned.
- **Where the policy needs approval**, asking for it is the main action, in the dialog and the bar.
- **Afterwards** a message says what went live, or which changeset it waits in. It names the languages when some stay drafts, and links to the live page.
- **In a changeset**, [the changeset](#changesets) publishes.
- **When it is taken off the site** ([03](03-content-model.md#publish-until)) is chosen beside when it goes live, off by default, for the whole entry or
  chosen languages. Before the first publish, one scheduled changeset has both times.
  - Details say the end time, with **Change…** and **Cancel the end time…**. Where that needs approval, it goes into a changeset, and they say so. An approved changeset needs approval again.
  - A review has it as a change of its own, which can be taken out. A list has it in the row.
  - A refusal names what is in the way, with links, and what to do.
  - One that failed at its time is first in Today for those who may end it, and over the bar: why, and that it is tried again.
- **Unpublish, Delete, Restore and Duplicate** run their dry run first. Any operation that asks for confirmation
  (`confirmationRequired`) shows what its dry run showed and confirms with its token.
- **A missing target language** has a button per target and language. It adds the language in that layer, or in the shared draft when the target is only there, and offers to open it. Without the right (`sys.rights`), or the language on its site, it says why instead.

### Visibility (M20)

Who may read an entry ([09](09-security.md#visibility-m20)) is in the drawer's Details, for every type, assets included.

- **It shows** the entry's own visibility, what it inherits and from which page, the type's minimum, and who reads it in the end.
- **Changing it** is a dry run of `entries.setVisibility`. Narrowing applies at once. Widening asks first, naming how many pages become readable to
  whom. It asks again if the layer changes meanwhile. Without `content.visibility` it is read-only.
- **In the shared draft, a change to a live entry is on the site at once**, and the panel says so. In a changeset it is a change like a move.
- **The tree and the library** mark what is restricted. A field with `[Visibility]` says who reads it beside its label.
- **A review** shows a change of visibility as a change of its own, and highlights widening ("Makes 14 pages readable by everyone"). It also shows a move
  under a page that other readers read.
- A preview shows every visibility.

## Working together

### Presence

- The tree, the lists and the editor show who has an entry open in an editing form, and which agents wrote to it in the last minute. People who
  only read are not shown.
- An agent is shown as the person's name, "through an agent", the client's name and the changeset, never its conversation.
- A form reports every 15 seconds, and presence lapses after 45, so someone whose browser closed is gone within a minute.
- Presence in a changeset or a site the reader cannot see is left out.

### Edit leases

An **edit lease** ([03](03-content-model.md#the-shared-draft-the-everyday-flow)) is on one field or a whole part, in one layer. Leases are advisory.

- **A lease on the whole part** keeps everyone else out of all its fields. API clients and agents take it, and the admin does to reorder a
  component list, restore a version or discard a draft. It can't be had while others have claims, except by taking them over.
- **Writing under someone else's lease** gives a `leasedBy` warning naming the holder. With `Aronia:Leases:Blocking` it is
  `refused`/`draftLeased` instead, dry runs included.
- **The holder** is the actor and, for an agent, its client. A person's tabs, sessions and CLI share one lease, and an agent acting for them is a
  holder of its own, so the person's open form warns it.
- **Live** means unexpired and in a layer that can still be written: the shared draft, or a changeset that is open, in review or approved.
- **Writes that meet leases** are draft saves, discards and forks into a changeset, plans and content migrations too. A write to the
  invariant part meets every whole-part lease and the claims on its changed fields.
- **Not counted:** publishing, unpublishing, deleting, restoring and moving, checkpoints, schema actions, an entry made in the same
  operation, Aronia itself, and environment sync.
- **An agent's lease** defaults to the layer its writes go to ([06](06-api.md#concurrency-and-idempotency)). `drafts.releaseLease` never makes that changeset.
- Only a takeover writes an event (`draft.leaseTakenOver`).

### Field claims

- **One claim per top-level field**, since drafts merge by it. A formatted text or a component list is claimed whole. A field all
  languages share has one claim across them.
- **A claim starts at the first change in the field.** It ends when the person leaves the field and what they wrote is saved, or the form closes. It
  is renewed every 30 seconds and lapses after 2 minutes.
- **A field someone else has claimed is read-only**, with their name and **Take over**. The other fields can be edited.
- **Whoever takes over waits for the last words** there, eight seconds at most: until the other form marks its last write, or none can
  come. It learns of it from its next renewal, write or read.
- **No word is lost to a takeover.** The field the person is writing in takes text until they leave it. It is held there as not saved,
  with **Copy**, and put in the history (`drafts.checkpoint`). Only taking the claim back sends it.

### Live updates

- Open screens read again when something they show has changed. A browser has one stream, which its tabs share.
- Without it screens read again every 30 seconds, and nothing else is different.
- `Aronia:Live:Enabled` turns presence and the stream off. Field claims stay.

## Preview

- **The page is the site's own**, shown through a **preview token** for the current layer's stack (`preview.createToken`) at the site's preview address
  (`sites.list`'s `preview`: `Aronia:Sites:{site}:PreviewUrl`, else the site's origin, a locale's own with a host per locale). It shows
  each write as the site's own stream says that something changed ([07](07-frontend.md#preview)).
- **Which page:** the entry's published route in the form's locale, else its place in the layer's tree. An entry without a route shows the pages that
  use it (`entries.whereUsed`). Where the address needs fields that are empty (`sys.addressNeeds`), they are filled in there, a date with today at one press.
- **The token** is renewed before it ends, but not while the tab is in the background. The page stays where it is.
- **Following.** A page the person goes to in the frame opens its entry in the layer the frame shows, without loading again. The open form is asked first.
  A page that isn't an entry's still shows ([Modes](#modes)).
- **Real widths.** The page is laid out at Desktop (1280 px), Tablet (768 px) or Phone (390 px) and scaled to fit, saying so. Where the stage is wider than 1280 px, Desktop is the stage's own width.
- **Images that aren't published** show, through a grant bound to the token ([07](07-frontend.md#images-in-a-preview)).
- **Two tabs can show two layers.** Each tab has a preview slot of its own ([07](07-frontend.md#the-admin-preview-pane)), and a duplicated tab takes a new
  one before it loads the site.
- **When the page can't be reached**, the stage says so, with **Try again** and **All fields**. When the changeset is finished, it offers the
  way back to the shared draft.
- **Trust.** The admin's CSP names every site's preview origin in `frame-src`. The frame is sandboxed and sends no referrer. The admin takes
  messages only from the frame's own window and origin, and the site's overlay only from the admin origin the CMS confirmed.
- **A front end without the overlay or `editable()` still previews.** The admin asks an overlay for a feature by name before it uses it.

### On the page

In Edit the page maps to the form without `editable()` ([07](07-frontend.md#stega)). The page never writes: every edit goes through the
editor session, so autosave, leases, conflicts, history and permissions are the form's.

- **The page follows the form.** A plain text field shows on the page as it is typed, before the save and the refresh
  ([07](07-frontend.md#editing-on-the-page)).
- **Plain text is edited in place**, with a double-click, or with Enter on the region. The admin offers only the fields the person may write. Leaving
  or Enter keeps the text, and Escape takes it back.
- **One edit on the page at a time**, begun by the person's own press. A value typed in the form since then wins over the page's. When someone else changes the
  field after the edit began, what is typed on the page is a conflict, never a write over a change the person hasn't seen.
- **The accepted risk:** a script on the site can type into the field a person is editing there. It writes drafts only, visibly, and History can undo it.
- **A single press on any other region opens its field over the page**, with the caret where it was pressed. On plain text it waits for a second press, which edits in place. A double press selects the word.
- **A link's region**: a plain click follows the link, and Alt-click or Alt+Enter opens its field.
- **Another entry's region** (an author's card, a menu) first says whose it is and that it shows on every page that uses it. **Edit** opens that entry at
  the field.
- **While All fields stands open beside the page**, or the site's overlay is older, a press goes to the field there instead.

The start and the end of an edit are announced.

### Fields over the page

A field opens over the page with the form's own editor, beside its region.

- **Where it stands:** a popover on the first side with room that leaves the region uncovered. It follows the region as the page scrolls. With no room
  it is a dialog. Which one it is settles before anything is typed, and never changes afterwards.
- **A list item** opens all its fields, and **All of {list}** widens it to the whole list. **All fields** goes to the field in the drawer.
- **One at a time.** A press on another region switches to its field.
- **On a phone** a tap opens it as a drawer from the bottom, and nothing is edited in place. It takes the height its field needs, at most half
  of what is visible, and the page keeps the region in view above it. It stands on the keyboard. The drawer takes the focus, not its input, so
  the keyboard doesn't cover the page before the person has seen what opened. A tap beside every region leaves it open.
- **Closing keeps the changes**, which are in the draft already: Done, a press elsewhere on the page, a swipe down.
- **Undo changes** takes back what the person changed since the field opened, and keeps what someone else wrote meanwhile.
- **Escape** closes it when nothing was changed. Otherwise it asks in place of the buttons: Keep changes, Undo changes or Continue editing. An
  Escape that closes something inside it doesn't count.
- **What isn't finished** ("12x" in a number, a tag typed and not added) is no value, so it isn't saved. Every way out asks first, and so does another entry, language, layer or
  mode that would take the field away.
- **What can't be changed** is read-only, with why.
- **Accessibility.** Each is a dialog named by its field, and only the one without room is modal. On closing, the focus goes back to the page. Every
  drag has a press that does the same, and with reduced motion nothing slides.

## The assistant (M22)

The admin's side of the assistant in [08](08-agents.md#the-admin-assistant-m22). It is shown only when the host has it on and the person holds
`assistant.use`. No rule lives here: the panel shows what the turns' events say.

- **It is the panel's Assistant tab, on every page.** There is one conversation per tab of the browser. Choosing the tab puts the focus in its
  box.
- **A turn that ends out of sight** leaves a mark on the tab and on the bar's panel button, and says once whether it answered, asks something or
  didn't finish.
- **Starting.** A new conversation may choose the model, when the host names more than one, and **Work in**: a new changeset, or an open one
  the person may write to. The assistant then becomes one of its authors, so it needs the approvals agents' work needs and loses an approval it had.
  The host checks the choice before the first model call and on every write.
- **New conversation** asks whether to keep or abandon the changeset the old one made, when that is unpublished and has changes. A changeset the
  person chose is left as it is.
- **The conversation** shows the person's messages, the assistant's text (Markdown rendered as rich text, never as HTML), each tool call as a row that links
  to its entry, and a refusal in words. A confirmation is a card with what the dry run showed, and **Apply** or **Don't**. The one of a module's tool shows what the
  tool was given and what its dry run answered, and says that it may change things outside the changeset at once. Enter sends, Shift+Enter is a new
  line, and **Stop** ends a turn.
- **Its changeset** is a card at the top, with **Open** and **Preview**. After the first write the panel offers to **work in it**, so that the stage shows the
  changes. The admin never switches by itself.
- **Live changes.** A write to the entry open in the form makes the session read the draft again, as after a colleague's save. What is typed is kept.
- **Context** sent with each turn ([08](08-agents.md#context-from-the-admin)) is structured values only: the route, the open entry with its locale and
  layer, or the page whose address has none, the site, the person, the admin's language, the date and the time zone.
- **Point** chooses an element on the page. It shows as a chip that names the field and the entry, which can be removed, and goes with the next message as a
  reference only. The host reads the value with the person's rights, and withholds personal data. What is typed is saved first, and if that fails nothing
  is sent.
- **What isn't known isn't guessed.** A turn cut short names the changes it finished, and a step that was still running as not known, since it may have made
  its change. A message goes back into the box only when no tool step had started. A confirmation stays until the host's answer replaces it.
- **Kept** in the tab, per person. Signing out forgets it and ends a turn on its way ([One person per page](#one-person-per-page)). A duplicated
  tab goes on as a conversation of its own in the same changeset.
- **Budget.** The panel shows what is left today when the host has a budget, and says when it is spent.
- **Accessibility.** Streaming text isn't read out word by word. The answer is said once it is complete.

## Content

A person picks content in the panel's **Site** tab, and it opens on the stage.

- **The tree** (`sites.tree`) has the site's pages in the current layer, drafts and unpublished ones included, each with its title and marks:
  an edit in the shared draft or in the changeset, not on the site, restricted, read-only, and who has it open. Each mark has words for a screen reader.
- **The open page is marked and brought into view**, whichever way it was opened, and the pages above it open. That never happens under a
  person who is on another row, drags or has a menu open. A page the person folded stays folded, and says that the open page is under it.
- **A long level** shows its first 40 pages, those with edits and the open one, and a last row with the number of them all (`sites.tree`'s `count`). It
  opens the level [as a list](#lists). While some of it isn't read, a line says that pages further down may have edits.
- **What is read follows what is open**, never the site's size. Levels page and expand lazily ([06](06-api.md#trees)).
- **Organise** opens the same tree on the stage (`/admin/content`), with columns for languages, whether the page is on the site and who has it open. It has room for
  moves over a whole site, and holds the deleted pages.
- **Also on the site** lists the types without a tree, Media, the menus, the site's settings and Redirects, each only for a person who may read it.

**New** offers every type the person may make in the site. Under a page, by "+" or with the page on the stage, the types listed there come first: those whose
address begins at that page through the site's settings (articles under the journal), then those the tree takes.

**Moving pages**

- By drag and drop, by keys (Alt+Up and Alt+Down among its siblings, cut and paste to another place) and with **Move to…** (`entries.move` with `after` or
  `before`). The focus follows the moved page, and the move is announced.
- **A place is offered only where the manifest's `childTypes` and `parentTypes` allow it**, and never under the page itself. The core decides, and a refusal shows with its
  reason. Every page the tree shows can be named as a neighbour, published or not ([05](05-storage.md#drafted-places)).
- **In the shared draft a published page moves on the site at once.** So a dry run comes first, and the person confirms the addresses that change. Where that needs an
  approval, the refusal offers to move the page in a new changeset.
- **In a changeset** the move, and every other action in the tree, is recorded there.

**Unpublish, delete, restore and duplicate** show their dry run first: the side effects, the warnings, how much the page was read, and how many unpublished pages under a
deleted one the tree would hide. Unpublish and delete first say where the entry is used (`entries.whereUsed`), with links, and what happens there. The core leaves out uses in
places the person can't read without saying so, so the dialog never says that nothing uses the entry, only that nothing they can see does.

### Lists

A type's entries and one long level of the tree (`/admin/content?under=<page>`) are the same list on the stage (`entries.find`).

- **The filters are in the panel**, under Find in the place of the site's pages, which are one press away. They are a search in titles, status, language, who edited and the sort,
  with deleted for a type and the type for a level. They are in the address, so Back, a reload and a link keep them. How many are set is said right under the list's name, with **Clear filters**.
- **Where nothing matches**, the filters can be cleared, and the words searched for with Find.
- **Below 1180 px the list comes first**, with **Search and filter** over it and the number that are set. The panel then has **Show the list**.
- **A level's order** is the tree's. **Change the order** shows it as a tree to move pages in, and the way back keeps the filters.
- **The title order follows the language's alphabet**, as `entries.find` does ([06](06-api.md#finding-entries)).
- **Singletons and menus** open their entry directly (`entries.singleton`). A singleton not made yet is made when it is opened, by a person who may.

### Redirects

The list of a type with `redirects` shows a site's redirects from `redirects.list` ([06](06-api.md#redirects)): those people made and, read-only, those that moved pages
left. What an address does, what may be made and what may be published are the core's answers.

- **The search and filters are in the panel**, as in every [list](#lists). The search filters by address and target. What reads as an address is also looked up with `redirects.check`: how it ends, under the box, and each step on the way over the list. Two redirects
  or more on the way to a page get a hint that the first could lead straight there. Where nothing answers, **Create redirect** opens the form with the address filled in,
  unless one from there waits to be published. An address that ends at a 410 (gone) isn't offered one.
- **New redirect** takes the address, where it leads (an address or a page) and the type. A 410 has no target. The locale is asked for on a site with a host per locale. A full
  URL may be pasted as the address, and the core says whether it is the site's. It is an ordinary entry, drafted where the tab's edits go.
- **A row** opens in the entry editor. In the shared draft it can be published from the list, and in a changeset it is published with the rest.
- The view is one site's, sorted by address. Under All sites it isn't offered.

## Assets

The library is **Media** (Filer) wherever a person reads its name, at `/admin/assets`.

- **The library** is a grid or list of asset entries on the stage, newest edit first. Its search and filters are in the address, as every [list](#lists). Unpublished files have thumbnails (`uploads.file`).
- **Upload** files or drop them in, several at once (`uploads.create`, then an asset entry for each file where the tab's edits go). The type is the first whose
  `assetKind` matches. A refusal shows on its file with its reason; the rest go on. A cancelled upload makes no
  asset. Leaving meanwhile asks first.
- **An asset type with `[AllowedIn]` needs a site**, by the rule for [new entries](#the-admin-follows-the-chosen-site). The library asks once for all files that could go to the same sites.
  A waiting file in a field is dropped if the field changes, so an answer never replaces what wasn't seen.
- **An asset opens** with its file large: an image with its **focal point picker**; video or audio with the browser's player, nothing starting by itself, and **Download** if it can't. Its fields are beside it; on a phone the file comes first.
- **Where used** lists the entries using it (`entries.whereUsed`), in the form's layer.
- **The picker** in a field is the library over the editor, which stays as it was. A press chooses an asset; **Use picture** in its bar, a double press or Enter puts it in the field. A file uploaded there is
  used at once, unless another is chosen. Nothing is written after Cancel, Escape or Back. The picture's `alt` and decorative mark are written beside it, with how many places it goes to,
  and save with the form. A decorative one needs no description, is skipped by the reminder and renders `alt=""`. A use's own text field comes first.
- **A chosen asset or entry that was deleted** is said to be, in its field, with another to choose instead. One the person can't read looks the same, so the field says "deleted" only when the entry's events do.
- **An asset without a title goes by its file's name** everywhere.

## Changesets

**The list** (`changesets.list`) has every changeset the person can see. It is filtered by state, kind (named, agent, migration, sync), owner and author, and
by "waiting for my review", which the core computes. It follows the site switcher. The core leaves out a changeset whose entries are all in sites the person doesn't read. A link to one, or
to an unknown id, shows the ordinary not-found page.

- **An agent's changeset has no title of its own.** The admin names it from its owner and client ("Claude's changes for Kari Nordmann").
- **New request…** makes one with a title and a description, and the tab works in it.

**One page for one changeset**: `/admin/changesets/{id}` is [the review](#comparing-on-the-pages-m24), whatever its state. `/admin/schema/plans/{hash}` stays the approval page of
a schema plan, a [document](#documents) under System with *Approve* in the bar.

**The main action** goes by the state and the person, with at most one other action beside it. The rest are in the "…" menu.

| The changeset | Main action | Beside it |
|---|---|---|
| Is empty | Add an entry… | |
| Waits for a review this person can give | Approve… | Send back… |
| Has something that stops it | See what stops it | |
| Waits for someone else's review | none: it says who can approve it | Publish…, where the person may |
| Can be published | Publish… | Schedule… when it is approved, else Ask for approval… |
| Can be published, by someone else | Ask for approval…, where the person may | |
| Is scheduled | none: it says when | Unschedule |
| Failed to publish | Unschedule | |
| Is published or abandoned | none: it says so | |

- **Approve sends the content hash the person opened.** If it has changed since, the review and the dialog say so, and approving waits until they say in either that they have looked at what is new. The dialog names the entries
  they haven't ticked, those unchanged since their own earlier review apart. **Send back** needs a comment, which stays over the bar while the work is written again. Approving may ask for a step-up, and comes back to the same place ([09](09-security.md#approvals)).
- **Publishing** lists what each entry publishes, from a dry run, and publishes that and nothing newer.
- **Scheduling** asks for a date, a time and a time zone, and shows the instant in the browser's zone too. The dry run says what would refuse it. A time that a clock
  change skips moves forward by the gap, and one that happens twice is the first. A time past what the person's roles from an identity provider last gives a notice, and stops nothing.
- **Adding an entry** asks how it comes in: a copy of the shared draft, the shared draft moved in, or what is published. **Removing one** keeps its edits: they go
  to the shared draft, and throwing them away is a choice of its own. The dialog says what isn't kept as it is, and names the entries that must go first.
- **A matched list's languages with shared drafts enter a request together.** In a conflict the request's value wins, and the other is in History. Taking out an incomplete language moves its texts to the shared draft.
- **Abandon** shows its dry run first.
- **The page reads the changeset again** as every open screen does ([Live updates](#live-updates)), and when the tab comes back into view. When its content hash changes, the changes and the problems are read again too.

**Taking one entry out of a scheduled changeset.** A scheduled changeset takes no writes, so this is three steps: `changesets.unschedule`, `changesets.removeEntry` and `changesets.schedule` with the same time.

- **The edits are kept** as when removing one. The dialog says where they go, and that an approval is needed again where there was one.
- When keeping them would let more people read the entry, it stops at that step, says who can read it now and afterwards, and asks, again if that has changed since.
- It doesn't start for the only entry, with pages made in the changeset under it, or less than two minutes before the time.
- **The changeset is read again after each step and each lost answer**, and what comes next follows from what it is.
- **If anyone else has changed it, nothing more is done**, and the dialog says what it is now.
- While the changeset is off its schedule, the dialog closes only by a button that says so. The review says it afterwards.

### Comparing on the pages (M24)

A changeset is reviewed on the stage: the page of the selected entry, with what the changeset changes marked, or the differences as text. The author checking their own work before
publishing uses the same page. The address keeps the entry, the page and the view.
`/admin/changesets/{id}/compare` leads here.

**The panel** has the changeset's state and authors, what stops it, its entries with their changes, its history and its content hash.

- **The selected entry** lists its changes, its own page, the pages that use it one step out (`entries.whereUsed`), a link to edit it, and its conflicts.
- **Ticks** are the reviewer's own notes on where they are, kept in the browser per person and changeset. Signing out forgets them. Each is bound to what the changeset changes in the entry, so an edit clears that entry's tick
  and no other. An approval stays the only decision the host stores: a stored tick would be a second, weaker one that others could mistake for a review.
- **Reviewed, next entry** ticks the entry and goes to the next unticked one. For a published changeset the word is Checked.

**After an earlier review** the panel says who gave it and what changed since (`since` in [`changesets.diff`](06-api.md#the-operation-catalog)), and marks those changes.

- **Only what changed, or everything.** Whoever gave that review starts with only what changed; anyone else with everything, since they haven't read it.
  On a phone that note and its choice come first, without scrolling, so nothing is left out in silence.
- **What the earlier reviewer isn't known to have read** counts as new, never as unchanged.

**The bar** counts and steps through every change (`k` and `j`), pages before files. A review opens with the message in view. The view control has **Page**, **Side by side**, **Text and page** and **Text**.
`F` flips before and after where one page shows. Keys do nothing while typing or a dialog is open.

- **The first view** follows the entry. One that only changed text opens on its text, beside its page where there is room, one that isn't on the site opens on its new page alone, and anything else opens side by side. A
  view the person chose stays.
- **Too narrow for two pages**, one shows at a time. A phone has steps and sides over the bar.
- An entry that no page shows has its text.

**On the page**

- **Before and after.** For an open changeset, before is what is published now, and after is the changeset's preview stack. For a published one both are a [version overlay](03-content-model.md#preview) on today's site: the
  entries at the versions the changeset replaced and at those it published. Abandoned changesets and publishes without one have no pages to compare.
  A version overlay made before a schema plan was applied is made again once, unasked; only if that one is outdated too does the side say so.
- **The page follows the current change's locale**, else the first changed part's, else the site's default; an unpublished locale is a new page, never another language's page.
- **A side where the page doesn't exist** says so. A new entry's page is new as a whole: its text and blocks aren't marked one by one, and only the field the bar is at is outlined. A page the changeset moves opens at each side's own address. An entry published again since says so, and shows the changeset's version; one whose
  replaced version the database lacks shows as published.
- **The changed fields are outlined** wherever the entry shows, solid after and dashed before, the current change stronger. Rich text outlines each changed block or table row by itself; a block not found
  falls back to its field.
- **Two pages scroll together** by shared content.
- **What the marks don't show:** today's visibility on both sides, members-only content as in any preview, and a reference shown only as a title.
- **Each page is compared on its own site** at its preview address. A site without one names the missing setting.
- **An overlay without the `compare` feature** can't keep two frames of a tab apart ([07](07-frontend.md#comparing-two-frames-m24)), so its site is shown one side at a time.

**The text of the changes**

- **Rich text is compared in one column**, with inserted and deleted words inside the edited paragraph, table cell or list item. Blocks that don't resemble each other are shown whole, and runs of unchanged ones fold.
- **It is bounded.** Past a limit on the comparison, blocks are shown whole, so no document can hang the browser.
- **Values are shown in the model's words**: labels, enum members, titles of references, files with a thumbnail. Two references with the same title also show their address or id.

#### Where a link goes

A link's text can say anything, so whoever reviews or follows it is told where it goes. This holds in a changeset's changes, an entry's history and a conflict.

- **An external link** has its whole address after its text. **An internal one** has its entry's title and address, with its query and anchor. The address is there even when the text is the title, since two entries can share one.
  Without an address, or with one that another entry has too, the id takes its place.
- The title and address are those the changeset under review gives the entry. An entry that has no title, can't be read or couldn't be loaded says so.
- The link's title shows too, and that it opens in a new tab.
- **Characters nobody sees** are written percent-encoded. A host that isn't plain from its address (behind a user name, or in letters of another script) is named after it. Each part keeps its own text direction.
- **A changed link** names its old and its new destination, once for each link. A changed target is a change in the list like any other. A word whose formatting changed says which marks were added, removed or changed.
- **The assistant's answers** show an external link's host.
- A link whose text is its address says nothing more.

## Documents

People, Statistics, System, the person's own settings and a schema plan's approval page are plain documents on the stage, and each works the same way:

- One heading, which names the page, and one width. A section with several pages has them as tabs over the heading; with one page there are none.
- The bar's steps are the one way back, to a list as it was left. The bar has the page's main action, and no [switch](#where-edits-go): changes here are made at once. Quieter actions are on the page, what takes something away last, and it asks first.
- A list's search and filters are in the panel, as for a type's entries, and in the address.
- While a page is read, when that fails (with *Try again*, unless the answer would be the same), when there is nothing and when it isn't for the person, every page looks alike. What was just done is said under the heading, in a live region.

## People

For actors with `users.manage`: who can sign in, a page for each person, and **Invite…**. Every rule (a role needing
every permission it grants, the target-permissions rule) stays the core's ([09](09-security.md#effective-rights)). Roles
themselves aren't edited here. With `tokens.manage` the section also has **Connected apps** (`/admin/people/connections`): everyone's
connections, each with whom it acts for, and Revoke. The section shows in the panel's foot and in Find with either permission, and opens on what the person may see.
`roles.manage` alone sets roles through the API and the CLI, not here.

`/admin/people` lists `users.list` 50 at a time with Show more, `?q=` searching the id, email or name and `?state=` filtering. Each row has the
person, a link to their page, the state, the roles with where each comes from ("from configuration", "from
login.example.com"; built-in roles by their names in the UI language), how they sign in, and the last sign-in or, for someone invited, until when the invitation is open.

`/admin/people/{id}` is one person: the same facts, and what may be done. Set roles…, or for someone disabled Enable…, is in the bar.

- **Set roles…** (not for someone disabled): the roles `roles.list` gives, with their permissions. A role held through configuration or an
  identity provider shows checked and read-only (a disabled checkbox), with where it comes from as its accessible
  description. Saving sends only the roles stored here; an assigned role that is also held otherwise stays as it is.
- **Recovery link…** (active users): `users.recover`, by email or as a link to share (below).
- **Send the invitation again…**: `users.invite` with the email, or a link to share instead.
- **Revoke the invitation…**: `users.revokeInvitation`.
- **Disable…**: its dry run counts the sessions, tokens and app connections it would end (only the counts that aren't
  zero are named), and the real call carries the dry run's token.
- **Delete…**: its dry run, then a danger confirmation that says what goes and that the history keeps an anonymous id.
  It carries the dry run's token.

**Invite…** asks for an email, an optional name, how the invitation reaches them (by email, the default, or a link to
share), the language (the shipped UI languages; it becomes the person's preference) and roles. Roles are offered only with `roles.manage`; the core checks each one. Every refusal comes from the core and shows as it comes,
as `ownUser` when an administrator removes their own roles.manage. The
admin says what `ownUser` and `lastRoleManager` mean in its own words (en and nb, keyed by the reason), and
the core's English stays the API's. How someone signs in and where a provider's role comes from name the provider by
the name the core gives it (`signIn.providerNames`, `roles[].sourceName`: its configured display name, else its host).

A link to share (`delivery: "link"`, for an invitation, an invitation sent again, or a recovery link) runs the dry
run for its confirm token, then the call with it and a new idempotency key, and shows the link in the dialog, once: a
read-only field with Copy (the field selected to copy by hand without the clipboard), that it works once and until
when, and a warning that whoever opens it signs in as the person, so it goes only over a channel you trust. Closing
says what was made. When sending by email fails with `emailUnavailable` (no email sender), the admin says so in its own
words and switches the invitation to the link.

**Confirming it's you.** Inviting (again too), a recovery link, setting roles, enabling and deleting need a recent step-up in
the session, which is the core's rule ([09](09-security.md#approvals)); revoking an invitation and disabling don't. Each of
those dialogs says the person may be asked. Refused with `stepUpRequired`, the admin keeps the form as filled in (what was
typed and chosen; never a link or a confirm token) in the tab's `sessionStorage` under a nonce, and follows the problem's
`stepUp` link, returning to `/admin/people?resume=<nonce>`. From there it opens the same dialog, filled in, over the page it belongs to, with a notice that nothing
has been done yet: the person finishes it. A deletion's dry run can already be refused so; the dialog then still says what
goes, and Delete leads to the step-up page. The nonce works once, in this tab, for 15 minutes, and leaves the address at once.
Adding and removing a passkey reopen their dialog the same way. Approving a request or a schema plan and running a
destructive job act on the way back. What is kept names its user, so somebody else who signs in on the tab gets nothing, and signing out forgets it.

`roles.manage` is never taken from the last person who can give roles back (`refused`/`lastRoleManager`, [09](09-security.md#effective-rights)).

**Grant limits** ([09](09-security.md#grant-limits-m21)). A role held with limits shows them beside it
in the list ("Author in main, under Blog"; `users.list`'s `limits`, pages by title and types by label). **Set roles…**
keeps roles everywhere as checkboxes and lists the limited grants apart: each
assigned one with Remove, those held through configuration or a provider without it, and a form to add one (a role,
then a site or every site, a page whose subtree it covers, content types, languages and own entries; every limit
optional, at least one set). **Invite…** has the same form. Saving sends `roles` and `grants`; the core decides what may
be given, and a grant wider than the caller's own comes back as its refusal in the dialog. The page to limit
to is chosen from the first three levels of the site's tree, and a deeper
page is limited through the API or the CLI.

## Settings

The person's own things, reached from their picture at the panel's foot: `/admin/settings` (General: the language, who is signed in and how, sign-out),
`/admin/settings/passkeys` (Add a passkey is in the bar) and `/admin/settings/connections`. The language ([Languages](#languages)) is a radio group:
"Browser default" (saved as null) and each shipped language by its own name. Choosing one saves it with
`users.setPreferences` and switches the page at once. For an actor
without a stored user (`preferences: null`) the group is disabled with a sentence saying why.

*Removing a passkey* ends the browser sessions that were started, or last stepped up, with it, and its question says so ([09](09-security.md#identity)): that
other browsers are signed out and this one isn't, or, where this session was started with it (`current`), that it is signed out here too; the page
then goes to the sign-in. *Roles from an identity provider* (`access.mine`'s `providerRoles`): the connections page says until when they count for connections and personal
tokens. When they don't count in this session either (it was started with a passkey, say), a notice above the page says so on every page, and scrolls away with the page, with *Sign out to sign in
again* (`signInAgain`; the refusal of `access.mine` itself when the person has nothing else); for a provider that doesn't give those roles here any more it says to ask for a role given here ([09](09-security.md#mapped-roles-and-connections)).

## System

Shown when the actor holds any of `webhooks.manage`, `jobs.run`, `handlers.manage` or `audit.read`, with a tab for each it holds, and Sites. `/admin/system` goes to the
first of them. A page opened by hand without its permission says so. The forms show what the core's dry run answers. *New webhook…*, *Send test* and a job's *Run now* are in the bar.

- **Webhooks** (`/admin/system/webhooks`, `/admin/system/webhooks/{id}`): the list, then a webhook's page with its newest
  50 deliveries. The form runs
  `webhooks.create` or `webhooks.update` as a dry run after each change and shows refusals under the
  field their pointer names, else as a notice. The
  event picker groups `events.types` by first word, offers each prefix's `*` pattern beside the types, and keeps patterns it doesn't list (from the
  API) as checked boxes. Documents, `where` and `select` show only while every chosen pattern matches entry events alone. Editing sends the lists as they are, header values only
  when written again (their names are listed). The secret shows
  once, after creating, with Copy.
  When the address moves to another server the core
  asks for the headers again ([10](10-platform.md#webhooks)), said by the field, where "Send no headers" drops them. Webhooks from
  configuration are read only. A disabled one says why; one whose creator can't read its documents warns ([10](10-platform.md#documents-in-deliveries-m18-b)).
- **Jobs** (`/admin/system/jobs`, `/admin/system/jobs/{name}`): the list, and a job's page with its runs. "Run now" opens a dialog: a job with an input schema gets a JSON editor checked by `jobs.run`'s dry run as the person types, with the schema below
  it; a destructive job says it removes what can't be brought back, and sends `allowDestructive: true`. Restored mode and no scheduler are notices (`jobs.list`'s `restored` and `schedulerOn`).
- **Step-up for a destructive run is the core's rule, not the admin's** ([09](09-security.md#approvals)). A token without a session
  (CLI, service, agent) isn't asked: `allowDestructive` stays its confirmation. The admin keeps what to run (job and input) in the tab's
  `sessionStorage` under a nonce, goes to the step-up page with `?resume=<nonce>`, and runs
  it once, if the nonce is this tab's, the same person's and under 15 minutes old. Signing out forgets it.
- **Event handlers** (`/admin/system/handlers`): a card per handler with its state (up to date,
  catching up, waiting on a failing event or for another operation, no longer declared), events, kinds, lag and oldest pending event, what it does on
  failure, the event it waits on with its error and next attempt (a wait for another operation, the failure's `reason`, is
  worded as one), and its parked events (`handlers.failures` with
  `state: parked`) each with Replay, and Replay all. Skip… runs `handlers.skip` as a dry run first, shows the event it
  moves past, and skips with its confirm token; Forget… (only for a handler no longer
  declared) runs `handlers.forget`.
- **Events** (`/admin/system/events`, `audit.read`): the event log (`events.list`), newest first. Its filters (type from `events.types`, actor, client,
  entry, changeset, a day to start from) are in the panel and the address, which has that day's start as `since`. An event is a row: what, who, when, links to its entry and changeset. A press opens its
  type's name, retention and payload. A type's label is `events.types`', but a changeset's says request, also in the event picker.
- **Sites** (`/admin/system/sites`; `/admin/settings/sites` leads there) asks for no permission. It shows each served site from `sites.list`, read only: id, name (the model's
  label in the UI language), locales (the default marked), how addresses carry the locale, origin,
  aliases, where the admin previews it (`preview`, per locale with a host per locale, or "None: neither a preview URL nor
  an origin here" with a warning naming `Aronia:Sites:{site}:PreviewUrl`) and whether search engines may index it, headed
  by its name ([The admin follows the chosen site](#the-admin-follows-the-chosen-site)). A note says these come from host configuration, not content ([ADR 0029](../adr/0029-site-host-names-in-configuration.md)), and where (`Aronia:Sites:{site}`); a site
  without an origin gets a warning naming the key to set. A site with a host per locale shows each locale's origin and
  aliases instead (`sites.list`'s `origins` and `localeAliases`), and a warning for each locale without an origin, naming
  `Aronia:Sites:{site}:Locales:{locale}:Origin`. The slug field's prefix shows the form locale's origin host.

## Forms

Only with the [forms package](10-platform.md#forms).

- **The list** (`/admin/forms`) has one row per form: title, site when several, state, the unhandled count standing out, the total muted and spam only when nonzero. Deleted says Deleted only. A row opens the inbox; Edit form is its second action. Forms with unhandled items come first.
- **The inbox** (`/admin/forms/{form}`) lists a form's submissions across languages, newest first: the first summary answer in bold with the short time at right; the rest muted on one line. An unhandled one has a dot; a handled one has normal weight and says who handled it. Language shows only with several, deletion time only within three days, and no answers says "No text". The whole row opens it; its only action is the handle icon, and Delete is in the opened submission. It opens on `handled: false`; a filter shows handled or all.
- **The opened submission** heads with its first answer and short time, then previous, next, handle or unhandle, not spam and delete, every answer with its label, and small facts: state, received, language, deletion and who handled it. Handling with the unhandled filter opens the next one and offers **Undo**. Deleting runs its dry run, says how many and sends its confirm token. A colleague's change says so.
- **A failed email** has a quiet mark on its row with screen-reader text, and a notice in the opened one with a sentence for each reason (`noEmailSender`, `sendFailed`, `sendTimedOut`), what to do, and that the submission is safe.
- **Spam** has **Not spam**, which sends its email and event then.
- **Recipients** are read and changed here (`forms.getRecipients`, `forms.setRecipients`), never in the form's editor. An empty list says nobody gets an email. With recipients and `emailSender` false, a notice says nobody gets an email until the host is set up to send.
- **Access** comes from `forms.list`'s `access`: `none` closes the inbox once and says the person sees the number but not the submissions, and to ask for `forms.readSubmissions` on their role; `locales` reads the person's languages only, with no export or recipients; `whole` reads all three. Export gives the answers as CSV.
- **Answers are strangers' text**: text only, never HTML, an address never a link, long text and lines wrap, and no answer goes in the address, browser storage, a log or the assistant's context.
- **Deleting a form** with submissions says how many there are and that they stay readable here until their time is out, from `forms.list`.

## Statistics

Only on a host with the optional [statistics module](10-platform.md#statistics), which the admin sees by `statistics.findings` being among `access.mine`'s
operations.

- **The section** (`/admin/statistics`) follows the site switcher (under All sites the person picks one first) and opens
  on **To do**: findings, each with a count, why it matters and an action, in three groups (people can't find it; AI may
  be out of date; popular, not updated in a year). A finding can be dismissed for everyone on the site; it returns when its count doubles
  or after 90 days. The other tabs are **Pages**, **Searches**, **Missing pages** and **Sources**, for 7, 28 or 90 days.
- **People and AI never share a chart or a total.** People are violet, AI grey, and both are named in words. The numbers are called searches, views and
  fetches, and nothing claims more than they show: "hasn't fetched it since it changed", not "has an old copy".
- **Elsewhere**: Today shows the first four findings, under All sites from each site in turn; the editor's Details tab
  has the page's numbers, publishes marked on the chart; unpublishing or deleting says how much it was read and fetched
  in the last 28 days.
- **Actions** use what is there: Create a page is the Content section's create step with the title filled in, Create redirect an ordinary `redirect` entry in the
  layer the person works in, whose `from` is the address as a URL has it (addresses are counted decoded, so a `%`, `?` or `#` in one is encoded).
- **A redirect's form** is the model's own: status takes 410 (gone) with no target, and labels and help come from the
  model (the built-in `Redirect` type's are English, translated in a site's `Labels.nb.resx`).
- **With a limited grant** a person sees the numbers of the entries they reach, and neither the tabs nor the findings about the whole site.
- **A change** is a percentage, "No change", "New" where there was nothing or almost nothing before, or "Too early to compare" where the days before weren't all
  counted.
- When nothing is collected yet, or this host doesn't count, the section says why and what to do. Every tab ends with a line saying that its numbers won't
  match another analytics tool's, with a link to how they are counted ([getaronia.com](https://getaronia.com/docs/topics/statistics)).
- **It holds no rule.** Which findings there are, their minimums and order, what a bot is and who sees what come from the core. Strangers type the terms and addresses: they show as text.

The panel holds filters, period and sorting; the address has them and the opened page. To do is the last 28 days.

## Permissions in the admin

`access.mine` returns the actor's effective permissions, asked of the same policy that decides each call, per site and content type. The admin uses it to hide or disable what would be
refused. The core checks every call, and publish
and approval decisions still come from dry runs.

- **`operations`** lists the operations the policy allows without looking at an input. An input can need more, such as a field's permission. **`permissions`** is concrete, never `*`.
- **Each site's types** have their content permissions, whether the actor may publish directly and, when not, the approval policy's reason, and the fields the actor can't change. Sites a
  limit leaves out aren't listed. `unsited` has the same for the types whose entries can stand outside any site. The top level leaves out what only a limited grant gives.
- **`limited`** lists a type's limited grants: permissions, subtree, locales and own entries only ([09](09-security.md#grant-limits-m21)).
- **`create`** says where a limited actor may add the type (anywhere, below some pages, nowhere) in the shared drafts, or in `changeset`.
- **`approve`** is true for a person, never an agent, whom the policy lets approve. Approving also takes a recent step-up and, with four-eyes, somebody other than the author.

**The admin holds no rule about limits.** The core reports what the actor may change, per entry (`entries.get`'s `sys.rights` and the `rights` of each `sites.tree` item, with whether it may be copied).

- **The tree** says once why part of it is read-only. A page outside the actor's limits is marked *Read-only*, can't be dragged or moved, and its menu offers only Open.
- **New and Duplicate** show only where the entry can be made, and *Place under* lists only pages it may go under, their own section first.
- **The editor** opens such an entry read-only with the reason, takes no lease, and offers no publish, unpublish, request for approval or delete. With a locale limit, the shared fields are read-only, and
  the page can't be moved.
- **Type lists** carry no rights per entry: the editor judges one opened from there.

## Languages

### The model's labels

- `[Display(Name, Description, Group, Order, Placeholder)]` on types, fields, computed values and enum members gives the default labels
  (English by convention; a model written for one language may use it), and a field's `Placeholder` the hint shown while
  it is empty (*write mode*; `fields[].placeholder` in the manifest, beside `types[].writeMode` for `[WriteMode]`); a computed value takes no `Placeholder`. A
  group is named by its `Group` string, which is also its label, and groups are ordered by where their first field is. `[Hidden]`, `[ReadOnly]`, `[MultiLine]` and
  `[Format]` are hints for editing ([04](04-schema.md#editor-and-query-metadata)): `[Hidden]` and `[Display]` apply to a computed value too, while `[ReadOnly]`, `[MultiLine]`, `[Format]` and `Placeholder` are `ARN0030` on one.
- **Translations** are `.resx` files in the model project, one per language (`Labels.nb.resx`), keyed
  `{type}` and `{type}:description` for a type, `{type}.{field}`, `{type}.{field}:description` and `{type}.{field}:placeholder` for a field (a computed value's `{type}.{computed}` and `{type}.{computed}:description` use the same keys),
  `{object}.{field}` (and `:description`, `:placeholder`) for a plain object's field wherever the object is used, and
  `{type}.{field}.{field}` for one use of it (looked up first), `group:{name}` for a group (once per model, since
  groups such as "SEO" repeat across types), and `{enum}.{member}` for an enum member. Descriptions and groups are
  marked with `:`, which no key holds, so a field keyed `description` or a type keyed `group` keeps a label of its own.
- The generator reads them as additional files and writes every label into the manifest (`label`, `description`,
  `group`, `order` and the hints on types and fields, and `labels: { "{language}": { "{key}": "…" } }` at the top level),
  so the admin reads one document. A content package ships its own `Labels.{language}.resx` files ([04](04-schema.md#content-types-from-packages),
  [10](10-platform.md#writing-a-content-package)); the site's own label for a key wins, key by key and language by
  language, and two packages giving one key different text in a language is an error until the site gives its own. A key
  the model doesn't have is an error; a language that lacks a key is a warning, and the default text shows instead.
  The default texts of Aronia's own built-in types (the redirect's fields, an image's alt text) aren't required: a site
  can translate them in its file, or leave them in English. Labels change the manifest's hash and no storage (no plan
  step).

### The admin's own text

- Every string the admin shows is in every shipped language (`en`, `nb`, `da`, `sv`, `de`, `fr`). Plurals, dates, times, numbers and lists follow the UI language.
- **The admin says request (forespørsel) for a changeset and draft (utkast) for the shared draft.**
- The host's own pages (sign-in, invitations, recovery, step-up, consent) and its emails come in the same languages,
  from .NET resources.

### Choosing the language

The UI language is the person's preference (`users.setPreferences`, stored on the user), else the browser's
in order (its `Accept-Language` on the host's pages, `navigator.languages` in the admin), with `no` and `nn`
counted as `nb`, else English. Emails use
the recipient's; an invitation the language it was sent in. The form's locale is the content's.

- **Only the person sets their preference.** An agent acting for them reads it and is refused (`personRequired`) when it tries to set it. An actor without a stored user, such as a service token, has none
  (`preferences: null`) and is refused with `userRequired`.
- **An invitation's `language`** becomes the invited person's preference. Inviting again sets it again.
- **A change** writes `user.preferencesChanged` to the audit log.
- `no` and `nn` choose `nb`. In the admin, a shipped language anywhere in the browser's list comes before that. The choice also sets the page's `lang`.
- **A problem's `detail` and `hint`** come from the host in English. The admin has its own words for the reasons.
- **The host's pages** use the language of the person they know, else `Accept-Language`. The invitation page and email are in the invitation's language, a recovery email in the person's.
  A refusal is shown in the page's language, while logs and the API have English. Dates and lists are written
  the language's way.

## Look and layout

Warm and calm: few colours, quiet layouts, the content leading. The product brief is `packages/admin/PRODUCT.md`, and the design system, with its tokens and
components, is `packages/admin/DESIGN.md`.

- **The frame** is a light panel on the left and a dark bar along the foot of the window ([Structure](#structure)). The stage has no frame of its own around the page. Forms and lists stand on
  white panels with hairline borders, never cards inside cards.
- **Where edits go is a colour.** Working in a changeset gives the bar a teal edge and fills the switch. The shared draft is neutral. It is one colour for every changeset, and the
  same colour marks what the changeset changes.
- **Agents** are always named, with a spark beside the name. They get no colour of their own.
- **Attention** (a conflict to decide, a problem to fix) is amber, errors are red, and green is used sparingly. No state is told by colour alone.
- **Type** is Figtree, bundled with the admin and its licence, for everything but code. No label is set in capitals.
- **Light and dark** follow the system.
- **The host's own pages** (sign-in, invitations, consent) have the admin's tokens, font and mark, from files of their own under `/auth/assets/`, since their CSP allows no inline style.


## Accessibility

WCAG 2.2 AA, in English and Norwegian, light and dark.

- **Every action works from the keyboard**, including moves in the tree, reordering in lists and components, and the rich-text toolbar. Every drag has a press that does the same.
- **Focus is visible, never lost and never hidden** behind what stays in place. It goes into a dialog and back to what opened it. When a list item is removed it goes to the next one, else the one
  before, else the list's Add. Every Tab stop shows a ring, the preview's
  frame included.
- **Status changes are announced**: saved, a conflict, a lease taken over, a move, a finished upload. Refusals are alerts.
- **No page scrolls sideways** at 320 px, or at 400 % zoom.
- **Targets** are at least 24 px, and 44 px under a finger. A checkbox's whole label is its target.
- **Reduced motion** stops every transition and animation.
- The building blocks are React Aria Components, styled with the admin's tokens. **No inline `<style>` or `style` attribute**, which the CSP blocks.
- **Known gap:** on iOS a modal dialog's scroll lock adds a `<style>`, which the CSP blocks, so the page behind the dialog can scroll.

## Build and test

- `packages/admin` is private, built by `Aronia.Admin` and embedded, never committed ([AGENTS.md](../../AGENTS.md)); its files are under `/admin/static/`, all other `/admin/…` addresses are the router's.
- The page is configured by the `aronia-config` meta tag (shipped languages, assistant). Each site's preview address is `sites.list`'s; the admin origin in a preview link is the page's own, which the host confirms from `Aronia:Admin:Origin` or its issuer.
- Heavy parts load when first opened ([above](#pages-that-load-when-opened)); the script every page waits for holds none.

## Later

- **Admin extensions**, starting with plugin field editors. A model names an editor with `[Editor("key")]`; a module or
  the host registers its script, which the host serves under the admin's CSP (`/admin/static/ext/{name}/`, `'self'`)
  and loads into the editor registry.
  It needs a public, versioned API and one React shared with the admin, decided in an ADR of its own.
- More UI languages, cropping per preset, asset folders, and co-editing inside one formatted text (open question 1
  in [12](12-roadmap.md#open-questions)).
