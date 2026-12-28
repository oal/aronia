# 13 Admin

The goal: an editor who never opens a terminal writes, illustrates, translates, reviews and publishes a site's content
in the browser, and sees and approves the work agents did.

The admin calls the Authoring API only, holds no rules, and can do nothing the CLI and MCP can't
([ADR 0024](../adr/0024-admin-on-react-and-tanstack.md)). Every rule it seems to apply (a required field, a child type, an
approval, a lease) is the core's, and the admin shows what the core answered.

## Scope

- **Who it is for: editors, and the people who run the site's integrations.** Editors do day-to-day content work. The people who
  look after webhooks, jobs and event handlers have the System section. They are defined by permissions, not a role of their own.
  Developers keep the CLI, MCP and plans. What only developers need (schema plans beyond their approval page, tokens, runs, sync,
  GraphQL documents) stays there.
- **A complete way to edit.** An editor can do every content task by hand. Agents work in their own changesets
  ([08](08-agents.md)), and the admin is where people review, preview, approve and publish that work. A host can add
  [an assistant](#the-assistant-m22), an agent like the others. The host stores no conversation ([01](01-vision-scope.md#non-goals)).
- **One app at `/admin`**: one bundle, one sign-in, one CSP. The addresses that the CLI and MCP hand out for approvals,
  `/admin/changesets/{id}` and `/admin/schema/plans/{hash}`, keep working.
- **Devices.** Desktop first, and usable on a tablet and a phone ([On a phone](#on-a-phone)). Pages side by side and the tree's
  drag and drop are for wider windows.
- **Languages.** The admin's own text is in English and Norwegian Bokmål, and so are the model's labels where the model translates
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

Its foot, under every tab, has [Statistics](#statistics), [People](#people) and [System](#system), each only for those who have it,
and the person's menu with [Settings](#settings) and Sign out.

- **Beside the page from 1180 px, over it below that.** Over the page it is closed on every load, and the page behind it is `inert`.
  Picking something, another page showing, Escape or a press on the page closes it.
- **It stays as the person left it**, open or closed and on which tab, kept per person in the browser. The first time it is open on
  Site, or on Today when the first address is `/admin`. What is kept names no content, so signing out leaves it.
- **A tab out of sight is kept**, scrolled to where it was. It takes no focus, says nothing and reads nothing, except the number of
  reviews.
- **A page can lend a tab its content** while it shows. A review puts its entries there. The person's own choice of tab isn't forgotten,
  and the assistant is never pushed away.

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

What needs the person now, and what they were doing. The sections come in this order, and an empty one isn't drawn:

1. **Sent back to you**: their own work with the editor's comment, until they ask again. It opens in Edit.
2. **Waiting for you**: reviews this person can give, as the core says (`awaitingMyReview`), without those they asked for themselves.
3. **With an editor**: their own work that waits for someone or is approved.
4. **Carry on writing**: their own unpublished edits in the shared draft and their own open changesets, newest first.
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

- **It finds** entries in the current layer by title and full text, drafts included (`entries.search`), changesets, people for those who
  manage them, and sections. It also offers to create an entry, and to ask the assistant.
- **A path or a URL** offers the page there. The core resolves it ([06](06-api.md#the-operation-catalog)), and its refusal shows.
- **Enter waits for the answer** to what is typed, and never takes an older result.
- **Escape** clears the text. Pressed again, it gives back the panel, the tab and the focus as they were.
- **The entries opened lately** show before anything is typed. Each opens in the layer it was opened in, since an entry made in a
  changeset exists only there. They are kept per person in the browser, and signing out forgets every person's.

### On a phone

- The page comes first, with the panel closed. The panel covers the page down to the bar.
- **The bar is one line**: the page's name, the main action and a **"…"** menu, which holds everything else the page puts in the bar.
  Editing has one **Edit** button, lit while the person edits. Pressed again it goes back to browsing.
- **What is fixed at the window's foot stands on the on-screen keyboard**, and the control or the line being typed in stays in view.
- **The text's tools** come over the bar with the caret, on one row that scrolls sideways.
- Targets are 44 px, and inputs have text of at least 16 px, since iOS zooms in on smaller ones.
- **In a low window** (a phone on its side, a zoomed page) what is otherwise kept in place scrolls with the rest, so the content keeps
  room. While the keyboard is up there, the text's tools take the bar's place. The bar keeps it while something typed isn't saved or waits for a choice, to say so and to act on it.

### One person per page

A page is one person's from its first token until it is closed.

- **When they sign out, the browser's other tabs hear it** and go to the sign-in page. A tab that slept through it finds out at its next
  token: when that is another person's, the call isn't repeated.
- **The page is taken down first**, with its open forms, what was typed in them, everything it had read and what the tab keeps for the
  person (the changeset it works in, what it kept over a step-up, the assistant's conversation). Nothing asks about unsaved text,
  since nobody here can save it.
- The address then loads again for whoever is signed in. The same person signing in again goes on where they were.

### Pages that load when opened

Most pages are scripts of their own, from files named by their content. A tab opened before an upgrade asks for names the upgraded
host no longer has.

- **If the host now serves another build**, the tab reloads there by itself, once for each build, so hosts that answer with
  different builds in turn never keep it reloading.
- **In every other case** the page's place says that it couldn't load, with **Reload**, and the rest of the admin stays.
- **It never reloads by itself when that would take work with it**: while the assistant has a turn on its way or unsent text, or when
  the person has gone on to another page. Leaving a form writes what isn't saved, or asks, before the next page's script is asked for.
- A part of a page in use never reloads it. A rich-text field shows its text read-only and says to reload.

### The admin follows the chosen site

With more than one site the **site switcher** offers **All sites** and each site, named by its label in the UI language, else its
origin's host, else its id. The choice is per tab. Until the tab has chosen it is All sites for someone whose access reaches more than
one site, else the first site they read. Someone who reaches one site of several has nothing to switch.

- **A site's mark** is its favicon, read from the site's origin, else its letters on a tint picked from its id. So a site has the same
  colour everywhere. The mark is decorative, and the name is always beside it.
- **Follow the choice:** Today, the Changesets list and Find. Each keeps the site's own entries and the shared ones, which belong to every site.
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

- **The shared draft by default.** Opening an entry and typing writes its shared draft, the everyday flow
  ([03](03-content-model.md#the-shared-draft-the-everyday-flow)).
- **Working in a changeset.** The switch in the bar reads **Edits go to** and the layer's name. It picks an open changeset, or makes a new one.
  From then on every write (fields, moves, unpublish, delete, restore) goes there, the tree and the lists show the changeset's
  view, and the page shows its preview stack.
- **While the changeset waits for approval, or has it**, the switch says **With an editor** or **Approved** in place of Edits go to.
- **Agents' changesets** are opened like any other: read, previewed, edited (which makes the person an author), reviewed and published.
- **Where a direct publish needs an approval**, editing still happens in the shared draft. Publishing goes through a changeset
  ([Publishing](#publishing)).

The choice is per tab, and is forgotten when the person signs out. An entry's address carries it (`?changeset=`):

- Opening an entry while the tab works in a changeset opens it there.
- A link into a changeset makes the tab work in it.
- **Switching asks the open form first**, the same check as leaving the page. The form writes what is typed. When something still isn't
  saved, the person chooses **Keep editing**, **Copy what isn't saved** or **Discard and switch**.

**The frame says which it is**: the switch and the bar's edge have the changeset colour, and the words are the switch's description for screen
readers. A person who may only read and follows a link into a changeset can go back to the shared draft and nothing more.

**A changeset that someone else closes never moves a person who works in it, and a finished one is never taken up on load.**

- While the admin is open, a changeset that stops taking edits keeps the tab where it is. An alert over the bar names it and its state,
  with **Back to the shared draft**.
- **Scheduling or publishing the changeset one works in** goes back to the shared draft, and a line says so with a link to the changeset. An entry that was never on the
  site has nothing there to go on from, so its changeset is shown.
- When the admin starts in a changeset, or follows an address into one, it reads the changeset first, and nothing is read in it
  meanwhile. A published or abandoned one isn't taken up: the tab goes to the shared draft and a line says so once.

**An entry that exists only as a shared draft** is marked **Shared draft only** in a changeset's view, with **Add to changeset**. Choosing it
in a picker adds it first, so that a reference to it publishes with the changeset.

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
| **Browse** | The page works as on the site. Its links lead to their pages, and the admin follows to those entries. Nothing on it opens a field |
| **Edit** | Plain text is edited in place, and any other region opens its field over the page ([On the page](#on-the-page)). A `[WriteMode]` type shows its document |
| **Translate** | The form beside another language ([Locales and translation mode](#locales-and-translation-mode)), for a type with languages on a site with more than one |

An entry opens in Browse, and one just made opens in Edit. A mode that can't be had isn't offered, and with one left there is no
control. The mode is in the address and is kept from entry to entry, and each change is a step in the browser's history. A link to a
field (`?field=`) opens at the field.

**Browsing takes no lease**, so looking around the site keeps nobody out. In Browse the person holds one from the first field in the
drawer that they go into or change, until the fields are put away ([Edit leases](#edit-leases)).

**An address without an entry** (a search page, a listing) still shows. The bar says that there is nothing to edit there, and offers the way back.
`/admin/preview?site=&layer=&path=&locale=` leads to the entry at that path, in Browse, or to such a page.

### The drawer

**All fields** in the bar opens it, with four tabs: **Fields** (the form, unless it has the stage), **Problems** (what the last check found),
**Details** (facts, numbers, visibility, and where an asset is used) and **History**.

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
2. **3 things to fix**, for an edit that was refused or a problem the last check found. It goes to the first.
3. **See your request**, in a changeset the person asked approval for, unless they can publish it now. While it waits, they can when they may publish without an approval. It leads to the review.
4. **Publish…**, or **Ask for approval…** where the core says that it is needed.
5. **Nothing to publish**, as text.

Where the bar has no room for another button, a save that failed makes it **Try again**, until a save has arrived. Pressing it gives the text its caret back. A person who may neither publish nor ask has only the first three.

### Notes

A strip over the bar says what the person must know now, whatever has the stage: who else is editing, with **Take over**, and
changes that aren't saved. In a changeset that waits for approval, or has it, the strip says who asked or approved and when, and leads to the review unless the main action does. It also says what
editing does: the request goes on waiting, but an approval has to be given again. What is always so of the entry stands at the top of the form: that it can only be read and why, or that its
site has no preview.

### Write mode

A type marked **`[WriteMode]`** ([04](04-schema.md#editor-and-query-metadata)) opens in Edit as **one document** instead of its page. It is for
articles, guides and other entries that are mostly writing. The layout comes from the model alone
([ADR 0038](../adr/0038-write-mode-is-laid-out-from-the-model-alone.md)), and a new entry has its type's
[starting content](03-content-model.md#starting-content) already in place.

- **Every field without a `Group` is a place in the flow**, in the form's order. The first place, when it is a text field, is the **title**, and a
  text field right after it is the **subtitle**. Rich text is written in place, a list of components is built in place as blocks, an asset is
  the picture, and any other kind is the field's own editor with its label.
- **Every field with a `Group` is a chip** under the title, by group. The slug, computed and retired fields of no group come before them. A
  chip shows the label and a short value, and opens the field's own editor in a popover.
- **Enter** in the title or subtitle goes to the next place, and **ArrowUp** at the start of a place to the one before. Both step over pictures.
- **The `/` menu reaches the entry's other places** ([The / menu](#the--menu)). After going there, Escape or **Back to where you were** puts the caret back.
- **A list of components ends in a line.** `/` there opens the list's types. Plain text typed there becomes an item, when exactly one of the
  allowed types is a component with nothing but text.

**The caret goes where the writing goes on.** An entry opened from **Carry on writing** has it at the end of its long text, else of the last text with something in it. A page just made has it in its
first empty place. It is asked for once. **The first thing the person does ends it**: a press, a key, a scroll, going into the page or to another window. So does opening something else, or a wait of some
seconds, so nothing that loads late takes the focus or moves the page.

The document is the form laid out another way, with the same rows, writes, conflicts and leases. Browse shows the entry's page. Translate and
assets never use the document, and a region of the page can't be edited in place for these types.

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
| `date`, `time`, `instant` | Native date and time inputs; instants in the browser's time zone, stored in UTC |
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

- **Every editor is registered by key in one registry**, which the form looks up for each field: the format first, then the kind. A kind
  without an editor shows as read-only JSON. A module's own field type will get its editor the same way ([04](04-schema.md#field-types)).
- **Placeholders** ([04](04-schema.md#editor-and-query-metadata)) show in empty inputs and in rich text's empty first paragraph.
- **Insert anywhere.** A new item in a list can go above or below any other, from the item's menu. The insert point between two items is for the
  pointer only, so a list gains no tab stop per gap.
- **A value that can't be sent yet** (half a number, JSON that doesn't parse, an unsafe link) stays in the field, marked, and is sent once it is
  valid.
- **The slug follows the title at every key press**, by a copy of the core's rule. Shared cases hold the two together
  (`tests/fixtures/slugs`).
- **A text that is emptied** is stored as `null` when the field is nullable, else as an empty text.
- **References** show the title in the form's layer, so an entry that isn't published has its draft's title.

**The entry picker** searches entries of the allowed types in the current layer and shows title, type, status and locale. **Create new…** makes
an entry of a type the field takes: the title and slug first, and the parent for a page, then the entry's own form in the same dialog. Once the entry exists, the dialog closes only by **Done**. It is written where
the form's edits go, and is picked by **Done**. A create that is tried again after a lost answer doesn't make a second entry.

### Rich text

The editor is **TipTap** on ProseMirror, with its open-source extensions only. Aronia's document format is the contract
([ADR 0007](../adr/0007-portable-rich-text-ast.md)): the node and mark names match, so the editor reads and writes it with no converter.
An attribute that a node was stored without is left out again while it holds its default, so loading and saving changes nothing.

- **The field's `allow` decides** what the toolbar, the shortcuts, the menus and a paste can make. A stored document older than the
  field's restriction is reduced when it is loaded.
- **Lists pasted from Word or Google Docs** become lists, nested by their level.
- **Components** stand at the document's top level, each with its type's own form. A shared one shows its entry and opens it. A key stays
  with its component when it moves, and a copy gets a new one.
- **The limits on nodes and nesting are the core's**, and a refusal shows on the field with the text kept.
- **Pasted text that reads as Markdown** becomes formatted text, directives as components. Pasted HTML is reduced to what the field allows. Bold, italic,
  underline and strike are read from a word processor's styles.
- **A change from outside** (a colleague's save, a restore, Take theirs) changes only what differs, so the caret keeps its place. It isn't an
  undo step, and what was typed before it can't be undone after it.
- **Nothing it draws has a `style` attribute**, which the CSP blocks.
- **For a keyboard and a screen reader** the text is a named text box and the toolbar is one tab stop: Alt+F10 goes to it and Escape back.
  A component's moves and removal are announced.

**The tools** of the text with the caret stand in one strip right over the bar, wherever on the stage the text is.

- **The strip's room is always there** in Edit and Translate, for a type with rich text that the person may write, so nothing moves as the caret comes and goes. Without a caret in a text it says how to
  begin. On a phone it is there only with the tools.
- **A field in a popover beside its region** has its tools in the strip too. **The drawer, a dialog and a phone's field drawer keep them in the field**, since they cover the strip or stand apart from it.
- **Undo** is always in sight, at the end.
- **Same as on the site**, or **Changed**, is said beside the tools, compared with the published version as the person types. Nothing is said where it isn't known or there is no room: an entry never published, a
  field all languages share in a type with languages, a field over the page, a narrow window.

**Links.** Link in the toolbar, or Mod-K, opens a picker beside the words.

- **The chosen words stay marked** while it is open, and its heading names them. One box finds a page or takes an address.
- Choosing makes the link at once, on exactly those words. At a bare caret the page's title goes in.
- With the caret in a link it says where the link leads, and changes or removes it. Removing it keeps the words.
- The anchor, the title and **Open in a new tab** (`newTab`) are options. A stored query is kept, but not shown. A pasted `target="_blank"` never becomes `newTab`.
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

- **The language menu** lists the site's locales, each with its variant's status in the form's layer. A missing one offers **Add {language}…**
  (`entries.addLocale`), empty or copied from another locale. The locale is in the address.
- **A type has languages when any of its fields is localized**, as the core decides which types have variants. The manifest's
  `types[].localized` is only the default for the type's fields, so the admin doesn't go by it.
- **Translate** shows another locale's value, read-only, beside each localized field, matched by item key inside lists. **Copy** takes one over.
  Invariant fields aren't repeated. The other locale is the site's default when the form is in another one, until the person picks.
- The page on the stage follows the form's locale.

### Saving

- **Autosave.** A change is written about a second after typing stops, and at once when the person leaves the field, goes elsewhere or
  hides the tab. Each write has only the paths that changed, the draft revision the form last saw and
  an idempotency key, so a retry writes once. A save that didn't arrive is tried again every 30 seconds while the tab is visible, and when the
  connection comes back. The bar says Saving, Saved or Not saved, and a note says when there is no connection. Leaving with something unsaved asks first.
- **Concurrent changes.** Every unsent change remembers the value it was based on. Whenever the form takes a newer draft, the change is kept
  if its place still holds that value, dropped if it already holds the new one, and is otherwise a conflict. So nobody's save is overwritten unseen, and
  the form never shows an older state than it showed.
- **A value is compared by what it refers to**, never by a title a read filled in, so publishing a referenced entry is no conflict.
- **A refused change is held.** When a write is refused, the draft is read again first, and if it has moved the change is rebased as after a conflict. Otherwise the changes the refusal names
  are held in their fields with the core's reason, and the rest is sent. A refusal that names none (a closed changeset, a blocking lease, a missing permission) holds them all. The person tries a held
  change again, changes it or discards it.
- **Save a version** makes a checkpoint (`drafts.checkpoint`) with an optional note.
- **Undo** is the field's own while it has the focus. There is no undo across the form. Anything larger is History.
- **Discard** removes the draft in the current layer (`drafts.discard`), for one language or every part, after a dry run that says what is lost.
  The history keeps it.
- **A write of another kind** (a restore, a resolved marker) waits for what was typed to be written, and takes what is typed meanwhile
  with it. When the draft moves (scheduled, say), the form takes no text until the next one is there.

**Deciding between two texts.** Two texts wait for a choice when someone else saved over what the person typed, or when a publish changed a
field under the draft in a changeset (a conflict marker).

- **The bar's 2 to decide leads there**, in Edit. The field opens over the page with both texts, or in the drawer where the page doesn't
  show it.
- **Keep mine, Take theirs, or a third text and Done.** The next one opens then, and after the last the field stays open.
- **Typing never decides**, since a person may type without having seen the other text.
- Markers are resolved for each field (`drafts.resolveConflicts`).

**History** (`entries.versions` with `together`, `entries.events`) has one row for each save or publish of the entry: who made it, when, and which fields it changed. A writer sees one article with one
history, so a language's text and the shared fields are never two rows.

- **A version picked shows on the stage**, with what differs from the draft marked. Only some versions have a page: what is published now, and both sides
  of a published changeset. The others show the differences as text, and say why.
- **Bring back** takes all of it or one field into the current layer (`entries.restoreVersion`), the language's text and the shared fields in one write. Where one of them isn't known as it was then, the stage says so and shows and brings back the other alone. It asks which of them when both differ, or when the
  shared fields change other languages too, which it says. **Undo** takes that back while keeping what anyone changed in those fields since.
- **What the marks show is the restore's own dry run.** If someone saved meanwhile, nothing is written and the new differences show.
- **In a changeset** the history is asked for the entry alone, and with the changeset only when the entry exists nowhere else. Otherwise the
  changeset's filter would hide the shared versions.

People who act through the admin are named as themselves. Any other client is "through an agent".

### Validation

Draft writes accept incomplete content and return problems as warnings. Publishing refuses them ([04](04-schema.md#validation)). Each write's
problems show on their fields as they come back.

- **Check for problems** runs `changesets.validate` or `entries.validate`, reads that a writer who may not publish can run, and lists every problem of
  this entry with a link to its field, in its language's form.
- **When only other entries have problems it says so** and links to the changeset. It never says there are none while the changeset can't
  publish.
- A changeset's page lists the problems by entry, and says when the list stops at 100.
- **Pages that would be under each other** (`treeCycle`) are listed by title, with what to do: another parent for a move, a page moved out of the
  loop for a changeset.
- **Validation stops after the first phase with problems**: entries, then routes, then scheduled changesets. Entries and routes collect all of theirs.
  Scheduled changesets report the first one that the change breaks, as publishing does.

### Publishing

- **From the shared draft**, Publish… opens a dialog about the entry it was opened from, which is ticked. The person's other unpublished edits and then
  others', with their names, are listed under it, unticked. The list has the site's own edits and those of entries that belong to no site. An entry whose shared draft holds nothing, since it
  moved into a changeset, is left out. One dry run of `entries.publish` for everything ticked says what each
  entry would publish or its problems, each linked to its field.
- **A ticked entry with a problem stops the publish** until the person unticks it. The dialog never leaves one out by itself, and the
  other rows say nothing meanwhile, since a refused dry run doesn't tell.
- **What is ticked goes live in one transaction or not at all**: one `entries.publish` with the others in `with`
  ([06](06-api.md#publishing-entries-together)), and the dry run's confirm token.
- **An entry that needs another one live** names it. **Tick both** is offered only when a second dry run says that this solves it. Otherwise the row says why not.
- **A picture or file that a ticked entry needs, and that isn't live, is ticked with it** and stands under it. It follows when the entry is unticked.
  So does a published picture whose description was changed in the open form, also when the entry has no edits of its own.
  Any other entry it refers to is named, and the person ticks it. What they may not publish, or what others are editing, is named with what to do.
- **What will be missing on the site is said above the buttons**: each reference that won't be live, by field and entry. A changeset's review, its
  publish dialog and Check for problems say the same.
- **Right before anything goes out**, what is typed is saved, and it stops while something isn't. If an entry was edited, moved or
  deleted since the dry run, nothing goes out, and the dialog shows it as it is now.
- **Schedule…** and **Ask for approval…** are in the same dialog. They move what is ticked into a changeset of its own (`changesets.create`,
  `changesets.addEntry` with `move` for each), then schedule it or ask for its review. Each move names the revision that was checked. Others' edit leases are
  shown first.
- **A step that fails keeps what was made.** The dialog says where it stopped and what is in the changeset, and **Try again** goes on from
  there. When the last answer is lost, the changeset is read before anything is said about it.
  A changeset that nothing moved into, because of a lease warning or an entry saved since, is abandoned again.
- **Where the policy needs approval** for direct publishes, asking for it is the dialog's main action and the bar's button says so.
- **Afterwards** a message says what went live, or which changeset it waits in. What went live has a link to its page on the site, as the entry's "…" menu has
  while it is live. After asking for approval the entry stays open in its changeset, in Browse.
- **In a changeset**, publishing is the changeset's ([Changesets](#changesets)).
- **Unpublish, Delete, Restore and Duplicate** run their operation's dry run first. Any operation that asks for confirmation
  (`confirmationRequired`) shows what its dry run showed and confirms with its token. The admin never builds a confirmation of its own.

### Visibility (M20)

Who may read an entry ([09](09-security.md#visibility-m20)) is in the drawer's Details, for every type, assets included.

- **It shows** the entry's own visibility, what it inherits and from which page, the type's minimum, and who reads it in the end.
- **Changing it** is a dry run of `entries.setVisibility`. Narrowing applies at once. Widening asks first, naming how many pages become readable to
  whom. Without `content.visibility` it is read-only.
- **In the shared draft, a change to a live entry is on the site at once**, and the panel says so. In a changeset it is a change like a move.
- **The tree and the library** mark what is restricted. A field with `[Visibility]` says who reads it beside its label.
- **A review** shows a change of visibility as a change of its own, and highlights widening ("Makes 14 pages readable by everyone"). It also shows a move
  under a page that other readers read.
- A preview shows every visibility. Previewing as a visitor in a given group comes later.

## Edit leases

An **edit lease** on the parts a person edits tells others who is editing
([03](03-content-model.md#the-shared-draft-the-everyday-flow)).

- **What it covers:** an entry's variant and its invariant part, in one layer (the shared draft or a changeset's drafts), stored in
  `draft_leases` ([05](05-storage.md)).
- **Holding:** `drafts.lease` takes it when editing starts ([Modes](#modes)) and renews it every 30 seconds while the tab is visible. It
  lapses 2 minutes after the last renewal, and `drafts.releaseLease` gives it up. Closing one of several tabs with the same form doesn't release it.
- **Seeing:** `entries.get`, `entries.find` and the tree carry an entry's live leases, so the lists, the tree and the bar show who is editing.
- **An editor doesn't type under someone else's lease without saying so.** The form is read-only, with **Take over**. A takeover is an event
  (`draft.leaseTakenOver`), and the previous holder's form says so and turns read-only until they take it back. After either, the form reads
  the draft again.
- **Writing under someone else's lease** gives other writers, agents and the CLI included, a `leasedBy` warning naming the holder. With
  `Aronia:Leases:Blocking` it is `refused`/`draftLeased` instead, dry runs included.

Leases are advisory protection on top of patches and conflict markers, not the only one. Real-time co-editing comes later
([Later](#later)).

- **The holder** is the actor and, for an agent, its client. A person's tabs, sessions and CLI share one lease, and an agent acting for them is a
  holder of its own, so the person's open form warns it.
- **Live** means unexpired and in a layer that can still be written: the shared draft, or a changeset that is open, in review or approved.
- **Writes that meet leases** are draft saves, discards and forks into a changeset. A write to a variant meets the leases on that
  variant. A write to the invariant part meets every lease on the entry in the layer. Plans and content migrations count, since they are an actor's edits.
- **Not counted:** publishing, unpublishing, deleting, restoring and moving, checkpoints, schema actions, an entry made in the same
  operation, Aronia itself, and environment sync, which a person's open form must not make fail.
- **An agent's lease** defaults to the layer its writes go to ([06](06-api.md#concurrency-and-idempotency)). `drafts.releaseLease` never makes that changeset.
- Taking, renewing and releasing write no events.

## Preview

- **The page is the site's own**, shown through a **preview token** for the current layer's stack (`preview.createToken`) at the site's preview address
  (`sites.list`'s `preview`: `Aronia:Sites:{site}:PreviewUrl`, else the site's origin, a locale's own with a host per locale). It shows
  each write as the site's own stream says that something changed ([07](07-frontend.md#preview)).
- **Which page:** the entry's published route in the form's locale, else its place in the layer's tree. An entry without a route shows the pages that
  use it (`entries.whereUsed`).
- **The token** is renewed before it ends, and the page stays where it is. It isn't renewed while the tab is in the background.
- **Following.** A page the person goes to in the frame is resolved in the layer the frame shows, and its entry opens, in this
  layer. The open form is asked first, as for any navigation, and the frame doesn't load the page again. A page that isn't an entry's still shows ([Modes](#modes)).
- **Real widths.** The page is laid out at Desktop (1280 px), Tablet (768 px) or Phone (390 px) and scaled to fit, saying so. It is never shown at a
  width the site wasn't designed for. Where the stage is wider than 1280 px, Desktop is the stage's own width.
- **Images that aren't published** show, through a grant bound to the token ([07](07-frontend.md#images-in-a-preview)).
- **Two tabs can show two layers.** Each tab has a preview slot of its own ([07](07-frontend.md#the-admin-preview-pane)), and a duplicated tab takes a new
  one before it loads the site.
- **When the page can't be reached**, the stage says so, with **Try again** and **All fields**. When the changeset is finished, it offers the
  way back to the shared draft.
- **Trust.** The admin's CSP names every site's preview origin in `frame-src`. The frame is sandboxed and sends no referrer. The admin takes
  messages only from the frame's own window and origin, and the site's overlay only from the admin origin the CMS confirmed.
- **A front end without the overlay or `editable()` still previews.** An older overlay keeps working: the admin asks for a feature by
  name before it uses it.

### On the page

In Edit the page maps to the form without `editable()` ([07](07-frontend.md#stega)). The page never writes: every edit goes through the
editor session, so autosave, leases, conflicts, history and permissions are the form's.

- **The page follows the form.** A plain text field shows on the page as it is typed, before the save and the refresh
  ([07](07-frontend.md#editing-on-the-page)).
- **Plain text is edited in place**, with a double-click, or with Enter on the region. The admin offers only the fields the person may write. Leaving
  or Enter keeps the text, and Escape takes it back.
- **One edit on the page at a time**, begun by the person's own press. A value typed in the form since then wins over the page's. When someone else changes the
  field after the edit began, what is typed on the page is a conflict, never a write over a change the person hasn't seen.
- **The accepted risk:** a script on the site can type into the field a person is editing there, while they edit it. It writes drafts only,
  visibly, and the history can undo it.
- **A single press on any other region opens its field over the page.** On plain text it waits for a second press, which edits in place.
- **A link's region**: a plain click follows the link, and Alt-click or Alt+Enter opens its field.
- **Another entry's region** (an author's card, a menu) first says whose it is and that it shows on every page that uses it. **Edit** opens that entry at
  the field.
- **While All fields stands open beside the page**, or the site's overlay is older, a press goes to the field there instead.

The form stays the complete way to edit, and editing on the page is a convenience on top of it. The start and the end of an edit are announced.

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
  opens the whole level on the stage. While some of the level isn't read, a line says that pages further down may have edits.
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
deleted one the tree would hide.

**Lists for each type** (`entries.find`) have the title, the status in each language, who edited last and when, and who has the entry open. They sort by title or last
edit, and filter by status, language, who edited and deleted. The filters are in the address.

- **The title order follows the language's alphabet**, as `entries.find` does ([plan](../plans/sorting.md)). With a locale chosen it is that locale's rules for types with variants
  and the entry's default locale's for the others. Without one it is each entry's title in the language it is shown in. Untitled entries come last both ways.
- The tree keeps its recorded order, the library shows the newest edit first, and Find and the pickers use search rank or the last edit.
- **Singletons and menus** open their entry directly (`entries.singleton`). A singleton not made yet is made when it is opened, by a person who may.

### Redirects

The list of a type with `redirects` shows a site's redirects from `redirects.list` ([06](06-api.md#redirects)): those people made and, read-only, those that moved pages
left. What an address does, what may be made and what may be published are the core's answers. The view has no rule about redirects.

- **One search box** filters by address and target. What reads as an address is also looked up with `redirects.check`: how it ends, then each step on the way. Two redirects
  or more on the way to a page get a hint that the first could lead straight there. Where nothing answers, **Create redirect** opens the form with the address filled in,
  unless one from there waits to be published. An address that ends at a 410 (gone) isn't offered one.
- **New redirect** takes the address, where it leads (an address or a page) and the type. A 410 has no target. The locale is asked for on a site with a host per locale. A full
  URL may be pasted as the address, and the core says whether it is the site's. It is an ordinary entry, drafted where the tab's edits go.
- **A row** opens in the entry editor. In the shared draft it can be published from the list, and in a changeset it is published with the rest.
- The view is one site's, sorted by address. Under All sites it isn't offered.

## Assets

The library is **Media** under Also on the site (`/admin/assets`).

- **The library** is a grid or a list of asset entries, newest edit first. It is filtered by type, kind of file, status, who edited and deleted, and searched by title, which is an
  image's alt text. The filters are in the address. Thumbnails come through the Authoring API (`uploads.file`), for published and unpublished files alike.
- **Upload** by choosing files or dropping them in, several at once (`uploads.create`, then an asset entry for each file where the tab's edits go). The type is the first whose
  `assetKind` matches the file. The admin decides nothing about what is allowed: a refusal shows on its file with the core's reason, and the rest go on. An upload can be
  cancelled, and then no asset is made. Leaving while files upload asks first.
- **An asset type with `[AllowedIn]` needs a site**, by the rule for [new entries](#the-admin-follows-the-chosen-site). The library asks once for all the files that could go to the same sites.
  In a field, the question belongs to the value the field had when it asked. If the value changes meanwhile, whoever changed it, the waiting file is dropped, so an answer never replaces what the
  person didn't see.
- **An asset is edited** in its entry form, with the file shown large and a **focal point picker** for an image, by pointer or keys.
- **Where used** lists the entries that use it (`entries.whereUsed`), in the form's layer.
- **The picker** in a field shows thumbnails, and takes an upload. The picture's `alt` is written beside it there, with how many places it goes to,
  and is part of the form's saving. A use's own text field comes first.
- **An asset without a title goes by its file's name** everywhere.

## Changesets

**The list** (`changesets.list`) has every changeset the person can see. It is filtered by state, kind (named, agent, migration, sync), owner and author, and
by "waiting for my review", which the core computes. It follows the site switcher. The core leaves out a changeset whose entries are all in sites the person doesn't read. A link to one, or
to an unknown id, shows the ordinary not-found page.

- **An agent's changeset has no title of its own.** The admin names it from its owner and client ("Claude's changes for Kari Nordmann").
- **New changeset…** makes one with a title and a description, and the tab works in it.

**One page for one changeset**: `/admin/changesets/{id}` is [the review](#comparing-on-the-pages-m24), whatever its state. `/admin/schema/plans/{hash}` stays the approval page of
a schema plan.

**The main action** goes by the state and the person, with at most one other action beside it. The rest are in the "…" menu.

| The changeset | Main action | Beside it |
|---|---|---|
| Is empty | Add an entry… | |
| Waits for a review this person can give | Approve… | Send back… |
| Has something that stops it | See what stops it | |
| Waits for someone else's review | none: it says so | Publish…, where the person may |
| Can be published | Publish… | Schedule… when it is approved, else Ask for approval… |
| Can be published, by someone else | Ask for approval…, where the person may | |
| Is scheduled | none: it says when | Unschedule |
| Failed to publish | Unschedule | |
| Is published or abandoned | none: it says so | |

- **Approve sends the content hash the person opened.** If the changeset has changed since, the review says so, and approving waits until they say that they have looked at the latest changes. The dialog names the entries
  they haven't ticked, those unchanged since their own earlier review apart. **Send back** needs a comment, which stays over the bar while the work is written again. Approving may ask for a step-up, and comes back to the same place ([09](09-security.md#approvals)).
- **Publishing** runs `changesets.publish` as a dry run with the content hash, lists what each entry publishes, and confirms with the dry run's token and the same hash.
- **Scheduling** asks for a date, a time and a time zone, and shows the instant in the browser's zone too. The dry run says beforehand what would refuse it. A time that a clock
  change skips moves forward by the gap, and one that happens twice is the first. A time past what the person's roles from an identity provider last gives a notice, and stops nothing.
- **Adding an entry** asks how it comes in: a copy of the shared draft, the shared draft moved in, or what is published. **Removing one** keeps its edits: they go
  to the shared draft. Throwing them away is a choice of its own, never the first. The dialog says what isn't kept as it is, and when the core refuses, it lists the entries that must go first.
- **Abandon** shows its dry run first.
- **The page reads the changeset again** every 30 seconds, and when the tab comes back into view. When its content hash changes, the changes and the problems are read again too, so an
  approval that a later edit dropped shows without a reload.

**Taking one entry out of a scheduled changeset.** A scheduled changeset takes no writes, so this is three steps: `changesets.unschedule`, `changesets.removeEntry` and `changesets.schedule` with the same time.

- **The edits are kept** as when removing one, and whoever wrote them finds the entry under Carry on writing. The dialog says first where they go, and that an approval is needed again where there was one.
- When keeping them would let more people read the entry, it stops at that step, says who can read it now and afterwards, and asks. Removing one says it before the button.
- It doesn't start when the entry is the only one, when pages made in the changeset are under it, or when it is less than two minutes to the time.
- **The changeset is read again after each step and each lost answer**, and what comes next follows from what it is, never from which call was sent.
- **If anyone else has changed it, nothing more is done.** The dialog says what the changeset is now.
- While the changeset is off its schedule, the dialog closes only by a button that says so, and the review goes on saying it afterwards.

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

- **Only what changed, or everything.** Whoever gave that review starts with only what changed. Anyone else starts with everything, since they haven't read it.
  On a phone that note and its choice come first, in view without scrolling, so nothing is left out in silence.
- **What the earlier reviewer isn't known to have read** counts as new, never as unchanged.

**The bar** steps from change to change (`k` and `j`), on into the neighbouring entry, and has one control for the view: **Page**, **Side by side**, **Text and page** or **Text**.
`F` flips between before and after where one page shows. The keys do nothing while the person types or a dialog is open.

- **The first view** follows the entry. One that only changed text opens on its text, beside its page where there is room, a new entry opens on its page, and anything else opens side by side. A
  view the person chose stays.
- **Too narrow for two pages**, one shows at a time. A phone has steps and sides over the bar.
- An entry that no page shows has its text.

**On the page**

- **Before and after.** For an open changeset, before is what is published now, and after is the changeset's preview stack. For a published one both are a [version overlay](03-content-model.md#preview) on today's site: the
  entries at the versions the changeset replaced and at those it published. An abandoned changeset, and a publish without a changeset, have no pages to compare.
  A version overlay made before a schema plan was applied is made again once, unasked. Only if that one is outdated too does the side say so.
- **A side where the page doesn't exist** says so. A new entry's page is new as a whole: its text and blocks aren't marked one by one, and only the field the bar is at is outlined. A page the changeset moves opens at each side's own address. An entry published again since says so, and still shows the changeset's version. One whose
  replaced version the database doesn't have shows as published.
- **The changed fields are outlined** wherever the entry shows on the page, solid after and dashed before, the current change stronger. In rich text each changed block or table row is outlined by itself. A block that isn't found
  falls back to its field.
- **Two pages scroll together** by the content they share.
- **What the marks don't show:** visibility is today's on both sides, members-only content shows as in any preview, and a reference that shows only as a title isn't outlined.
- **Each page is compared on its own site**, at that site's preview address. A site without one says which setting is missing.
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

## People

For actors with `users.manage`: the user list (state, roles and their source, sign-in methods, last
sign-in), **Invite** (an email, roles, and the language of the invitation), set roles from the roles configuration
defines (`roles.list`; roles aren't edited here), disable, enable and delete (destructive, confirmed). Every rule (a
role needing every permission it grants, the target-permissions rule) stays the core's
([09](09-security.md#effective-rights)).

`/admin/people`. The section shows in the panel's foot and in
Find when `access.mine`'s `permissions` hold `users.manage` (`users.list` needs it, so `roles.manage`
alone sets roles through the API and the CLI, not here). The page lists `users.list` 50 at a time
with Show more. It searches with `q` (the id, email or name, case-insensitive) and filters by state. Each row has the
person (a row header), the state, the roles with where each comes from ("from configuration", "from
login.example.com"; built-in roles by their names in the UI language), how they sign in ("2 passkeys, a password and
login.example.com"), and the last sign-in or, for someone invited, until when the invitation is open. A row's menu
offers what `access.mine`'s operations allow:

- **Set roles…** (not for someone disabled): the roles `roles.list` gives, with their permissions. A role held through configuration or an
  identity provider shows checked and read-only (a disabled checkbox), with where it comes from as its accessible
  description. Saving sends only the roles stored here; an assigned role that is also held otherwise stays as it is.
- **Recovery link…** (active users): `users.recover`, by email or as a link to share (below).
- **Send the invitation again…**: `users.invite` with the email, with an idempotency key; or a link to share instead.
- **Revoke the invitation…**: `users.revokeInvitation`.
- **Disable…**: its dry run counts the sessions, tokens and app connections it would end (only the counts that aren't
  zero are named), and the real call carries the dry run's token.
- **Enable…**.
- **Delete…**: its dry run, then a danger confirmation that says what goes and that the history keeps an anonymous id.
  It carries the dry run's token.

**Invite…** asks for an email, an optional name, how the invitation reaches them (by email, the default, or a link to
share), the language (the shipped UI languages; it becomes the person's preference) and roles. Roles are offered only with `roles.manage`; the core checks each one. It sends an
idempotency key. Done messages are announced in a live region. Every refusal comes from the core and shows as it comes,
for example `ownUser` ("You can't do that to yourself") when an administrator removes their own roles.manage. The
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
`stepUp` link, returning to `/admin/people?resume=<nonce>`. There it opens the same dialog, filled in, with a notice that nothing
has been done yet: the person finishes it. A deletion's dry run can already be refused so; the dialog then still says what
goes, and Delete leads to the step-up page. The nonce works once, in this tab, for 15 minutes, and leaves the address at once.
The round trip is shared with approving and destructive jobs, which act on the way back; People doesn't. For
all three, what is kept is the person's own: it names their user, so somebody else who signs in on the tab
gets nothing (no form filled in, nothing approved or run) and it is dropped, and signing out forgets it.

`roles.manage` is never taken from the last person who can give roles back (`refused`/`lastRoleManager`, [09](09-security.md#effective-rights)).

**Grant limits** ([09](09-security.md#grant-limits-m21)). A role held with limits shows them beside it
in the list ("Author in main, under Blog"; `users.list`'s `limits`, pages by title and types by label). **Set roles…**
keeps roles everywhere as checkboxes and lists the limited grants apart: each
assigned one with Remove, those held through configuration or a provider without it, and a form to add one (a role,
then a site or every site, a page whose subtree it covers, content types, languages and own entries; every limit
optional, at least one set). **Invite…** has the same form. Saving sends `roles` and `grants`; the core decides what may
be given, and a grant wider than the caller's own comes back as its refusal in the dialog. The page to limit
to is chosen from the first three levels of the site's tree (200 pages), not a search over the whole tree; a deeper
page is limited through the API or the CLI.

## Settings

The person's own **language** ([Languages](#languages)), **passkeys** and **connections**, and
sign-out.

`/admin/settings` (General: the language, who is signed in and how, sign-out),
`/admin/settings/passkeys` and `/admin/settings/connections`. The language is a radio group:
"Browser default" (saved as null) and each shipped language by its own name. Choosing one saves it with
`users.setPreferences` and switches the page at once (the answer replaces the cached `access.mine`). For an actor
without a stored user (`preferences: null`) the group is disabled with a sentence saying why. The connections page
offers "Everyone's connections" only with `tokens.manage`.

*Removing a passkey* ends the browser sessions that were started, or last stepped up, with it, and its question says so ([09](09-security.md#identity)): that
other browsers are signed out and this one isn't, or, where this session was started with it (`current`), that it is signed out here too; the page
then goes to the sign-in. *Roles from an identity provider* (`access.mine`'s `providerRoles`): the connections page says until when they count for connections and personal
tokens. When they don't count in this session either (it was started with a passkey, say), a notice above the page says so on every page, and scrolls away with the page, with *Sign out to sign in
again* (`signInAgain`; the refusal of `access.mine` itself when the person has nothing else); for a provider that doesn't give those roles here any more it says to ask for a role given here ([09](09-security.md#mapped-roles-and-connections)).

*Sites*: `/admin/settings/sites` shows each served site from `sites.list`, read only: its id, its name (the model's
label in the UI language), its locales (the default marked), how its addresses carry the locale, its origin, its
aliases, where the admin previews it (`preview`, per locale with a host per locale, or "None: neither a preview URL nor
an origin here" with a warning naming `Aronia:Sites:{site}:PreviewUrl`) and whether search engines may index it, headed
by its name ([The admin follows the chosen site](#the-admin-follows-the-chosen-site)). A note says these come from the host's configuration in this environment, not from
content ([ADR 0029](../adr/0029-site-host-names-in-configuration.md)), and where (`Aronia:Sites:{site}`); a site
without an origin gets a warning naming the key to set. A site with a host per locale shows each locale's origin and
aliases instead (`sites.list`'s `origins` and `localeAliases`), and a warning for each locale without an origin, naming
`Aronia:Sites:{site}:Locales:{locale}:Origin`. The slug field's prefix shows the host of the form's locale's origin.

## System

A section of its own, not part of Settings (the person's own things and
the sites as configured), shown when the actor holds any of `webhooks.manage`, `jobs.run` or `handlers.manage`, with a
tab for each it holds:

- **Webhooks**: the list (kind, URL, events, enabled, failing since), creating and editing, the deliveries (status,
  attempts, the start of the response, redeliver), and "Send test" with the receiver's answer. The secret is shown
  once, when it is made, with a copy button; header values never (the API returns their names). When the address moves to another server the core
  asks for the headers again ([10](10-platform.md#webhooks)), and the form says so by the field, where "Send no headers" drops them. Webhooks from
  configuration are read only, saying so; a disabled one says why and offers to enable it again. The event picker
  comes from `events.types` (grouped: entries, changesets, schema, people; labels in en and nb); `where` and `select`
  show only when every chosen event is an entry event and are validated by `webhooks.create`'s dry run as the person
  types, as the editor validates fields ([10](10-platform.md#documents-in-deliveries-m18-b)). A webhook whose creator
  can no longer read its documents shows the warning.

`/admin/system` goes to the first tab the actor holds; the panel's System entry
shows with any of the three permissions, and a tab opened
by hand without its permission says so. Every check is the core's: the forms send what the person wrote and show what
the dry run answers.

- **Webhooks** (`/admin/system/webhooks`, `/admin/system/webhooks/{id}`): the list, then a webhook's page (its facts,
  its filters, its documents and as whom they are read, its warnings, Edit…, Send test, Delete…, Enable again, and the
  newest 50 deliveries, each with Redeliver). The form (create and edit in one dialog) runs
  `webhooks.create` or `webhooks.update` as a dry run 400 ms after each change and shows the core's refusals under the
  field their pointer names (`/where`, `/select`, `/events`, `/url`, …), or as a notice when none does; a `where` that
  isn't a JSON object, or a header line without `Name: value`, is said before asking. To place them, the core's
  refusals of a delivery's `types`, `where` and `select` carry a pointer to the field. The
  event picker groups `events.types` by first word (entries with `draft.*`, changesets, schema, people and access, the
  rest under Other), offers each prefix's `*` pattern beside the types, and keeps patterns it doesn't list (from the
  API) as checked boxes. Module event types from `events.types` appear under Other with their labels, and a stored
  webhook whose module is no longer installed keeps its type's name as a checked box. Documents, `where` and `select` show only while every chosen pattern matches entry events
  alone, as the core requires. Editing sends the lists as they are, header values only
  when written again (their names are listed), and `include: none` when documents are turned off. The secret shows
  once, after creating, in a dialog with Copy; closing it opens the new webhook's page.
- **Jobs** (`/admin/system/jobs`, `/admin/system/jobs/{name}`): the list (schedule or "When run", next run, the last
  run's state), and a job's page with its runs (state, trigger and who, input, result or error). "Run now" opens one dialog for every job: a job with an input schema gets a JSON editor
  (prefilled `{}` when input is required) checked by `jobs.run`'s dry run as the person types, with the schema below
  it; a destructive job's dialog is an alert dialog saying it removes what can't be brought back, and sends
  `allowDestructive: true`. Restored mode and a host without the scheduler (`schedulerOn`, the worker role) are notices
  from `jobs.list`'s `restored` and `schedulerOn`.
- **Step-up for a destructive run is the core's rule, not the admin's**: `jobs.run` of a destructive job from a
  session-bound token (`Actor.SessionId`: the admin's) needs a step-up within `Aronia:Approvals:StepUpWindow`, as
  approving does, and refuses with `stepUpRequired` and `stepUp` (the step-up page, returning to
  `/admin/system/jobs`). A token without a session (the CLI's, a service's, an agent's) isn't asked: it has no session
  to step up, and `allowDestructive` stays its confirmation; a session can't mint one to get past this (`tokens.create`,
  `clients.create` and `clients.rotateSecret` from a session need the step-up, returning to `/admin/settings/connections`;
  the admin makes neither today). The admin keeps what to run (job and input) in the tab's
  `sessionStorage` under a nonce, sends the person to the step-up page with `?resume=<nonce>` on the way back, and runs
  it once, if the nonce is this tab's, the same person's and under 15 minutes old; the address loses the
  nonce at once. Signing out forgets it.
- **Event handlers** (`/admin/system/handlers`): a card per handler (declared or not) with its state (up to date,
  catching up, waiting on a failing event or for another operation, no longer declared), events, kinds, lag and oldest pending event, what it does on
  failure, the event it waits on with its error and next attempt (a wait for another operation, the failure's `reason`, is
  worded as one, with a number of failures only where there were any; so are a parked event's line and Skip's dialog), and its parked events (`handlers.failures` with
  `state: parked`) each with Replay, and Replay all. Skip… runs `handlers.skip` as a dry run first, shows the event it
  moves past from the dry run's answer, and skips with that confirm token; Forget… (only for a handler no longer
  declared) runs `handlers.forget`.

## Statistics

Only on a host with the optional [statistics module](10-platform.md#statistics), which the admin sees by `statistics.findings` being among `access.mine`'s
operations. Each word and state is in the [plan](../plans/statistics.md#12-the-admin).

- **The section** (`/admin/statistics`) follows the site switcher (under All sites the person picks one first) and opens on **To do**: findings, each with a count, why it matters and an action, in three
  groups (people can't find it; AI may be out of date; popular, but not updated in a year). A finding can be dismissed, for everyone on the site; it comes back when its count has
  doubled or after 90 days. The other tabs are **Pages**, **Searches**, **Missing pages** and **Sources**, for the last 7, 28 or 90 days.
- **People and AI never share a chart or a total.** People are violet, AI grey, and both are named in words. The numbers are called searches, views and
  fetches, and nothing claims more than they show: "hasn't fetched it since it changed", not "has an old copy".
- **Elsewhere**: Today shows the first four findings, under All sites taken from each site in turn; the entry editor's Details tab has the page's numbers, with its publishes marked on the chart;
  unpublishing or deleting an entry says how much it was read and fetched in the last 28 days.
- **Actions** use what is there: Create a page is the Content section's create step with the title filled in, Create redirect an ordinary `redirect` entry in the
  layer the person works in, whose `from` is the address as a URL has it (addresses are counted decoded, so a `%`, `?` or `#` in one is encoded).
- **A redirect's form** is the model's own: its status takes 410 (gone) with no target, and its fields' labels and help
  text come from the model (the built-in `Redirect` type's are in English, translated in a site's `Labels.nb.resx` when it has one).
- **With a limited grant** a person sees the numbers of the entries they reach, and neither the tabs nor the findings about the whole site.
- **A change** is a percentage, "No change", "New" where there was nothing or almost nothing before, or "Too early to compare" where the days before weren't all
  counted.
- When nothing is collected yet, or this host doesn't count, the section says why and what to do. Every tab ends with a line saying that its numbers won't
  match another analytics tool's, with a link to how they are counted ([getaronia.com](https://getaronia.com/docs/topics/statistics)).
- **It holds no rule.** Which findings there are, their minimums and order, what a bot is and who sees what come from the core. Terms and addresses are typed by
  strangers: they are shown as text, and wrap wherever they are long.

The filter, sorting, period and opened page are in the address.

## Permissions in the admin

`access.mine` returns the actor's effective permissions, asked of the same policy that decides each call, per site and content type. The admin uses it to hide or disable what would be
refused. Field permissions come from the manifest's `requiresPermission`. It is a convenience: the core checks every call, and publish
and approval decisions still come from dry runs. The CLI and agents can use it to explain what they can't do.

- **`operations`** lists the operations the policy allows without looking at an input. An input can need more, such as a field's permission. **`permissions`** is concrete, never `*`.
- **Each site's types** have their content permissions, whether the actor may publish directly and, when not, the approval policy's reason, and the fields the actor can't change. Sites a
  limit leaves out aren't listed. `unsited` has the same for the types whose entries can stand outside any site. The top level leaves out what only a limited grant gives.
- **`limited`** lists a type's narrower grants: permissions, subtree, locales and own entries only ([09](09-security.md#grant-limits-m21)).
- **`approve`** is true for a person, never an agent, whom the policy lets approve. Approving also takes a recent step-up and, with four-eyes, somebody other than the author.

**The admin holds no rule about limits.** The core reports what the actor may change, per entry (`entries.get`'s `sys.rights` and the `rights` of each `sites.tree` item).

- **The tree** says once why part of it is read-only. A page outside the actor's limits is marked *Read-only*, can't be dragged or moved, and its menu offers only Open and Duplicate. New
  page at the top level is offered only for types the actor changes everywhere.
- **The editor** opens such an entry read-only with the reason, takes no lease, and offers no publish, unpublish, request for approval or delete. With a locale limit, the shared fields are read-only, and
  the page can't be moved.
- **Type lists** don't carry rights per entry, so an entry opened from one is judged in the editor.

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

- Every string the admin shows is in a typed TypeScript catalog: `en` defines the keys, `nb` must give every one (a
  test fails otherwise). Plurals use `Intl.PluralRules`; dates, times, numbers and lists use `Intl` in the UI language.
- The host's own pages (sign-in, invitations, recovery, step-up, consent) and its emails come in the same languages,
  from .NET resources.

### Choosing the language

The UI language is the person's preference (`users.setPreferences`, stored on the user), else the browser's
`Accept-Language` among the shipped languages, else English. Emails use the recipient's preference; an invitation
uses the language it was sent in. Content locales are separate: the form's locale is the content's.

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

**Storybook.** Every component has stories, on the fake host the tests use, in both languages and themes. They are local, not published.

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

- `packages/admin` is private, built by `Aronia.Admin`'s own build and embedded, never committed ([AGENTS.md](../../AGENTS.md)). Its files are served under `/admin/static/`, and every other `/admin/…` address is the
  router's.
- The page is configured through the `aronia-config` meta tag (the shipped languages and the assistant). Each site's preview address is `sites.list`'s. The admin's origin in a preview link is the page's
  own, which the host confirms to the site from `Aronia:Admin:Origin` or its issuer.
- Heavy parts load when first opened ([above](#pages-that-load-when-opened)), and the script that every page waits for holds none of them.
- **The tests hold three things** that a review wouldn't notice: every string is in every language, every component has stories that pass axe, and the editor session keeps its promises ([Saving](#saving)) against a
  second writer in random orders.
- What only a browser can show (focus, contrast, the preview in its frame, two people at once) is checked by `scripts/e2e-admin.sh`.

## New operations and model attributes

What the admin needed beyond the operations that were there. Each is an ordinary catalog operation, so the CLI and MCP have it too, or a model attribute.

| What | Purpose |
|---|---|
| `[Display]` (types, fields, computed values, enum members), `[Hidden]`, `[ReadOnly]`, `[MultiLine]`, `[Format]`, `.resx` labels | Labels, help, grouping and hints in the manifest ([04](04-schema.md#editor-and-query-metadata)) |
| `sites.list`, `sites.tree` | The sites, and a site's tree in a layer, drafts included |
| `redirects.list`, `redirects.check` | A site's redirects, and where an address leads ([06](06-api.md#redirects)) |
| `entries.search` | Full-text search over drafts and published content in a layer, filtered by what the actor can read |
| `entries.find` additions | Sorting, status, locale, `editedBy` and media-type filters; rows with status, locales, last edit and leases |
| `entries.duplicate`, `entries.diff`, `entries.events` | Duplicate an entry; diff two versions; an entry's events |
| `drafts.list`, `drafts.discard` | An entry's drafts across layers; discard one |
| `drafts.lease`, `drafts.releaseLease` | Edit leases ([Edit leases](#edit-leases)) |
| `changesets.addEntry` `move` | Fork the shared draft into a changeset and discard it, in one transaction |
| `changesets.list` additions | Kind, owner and author filters; `awaitingMyReview` |
| `uploads.file` | A blob's file, or a transform within the unsigned policy, for unpublished assets |
| `access.mine` | The actor's effective permissions ([Permissions in the admin](#permissions-in-the-admin)) |
| `users.setPreferences`, `users.invite` `language` | The person's language; an invitation's language |

- **`awaitingMyReview`** asks the approve gate's own rules, and leaves out changesets the caller wrote to, whether four-eyes is on or not.
- **Duplicating** copies every part as the layer has it into a new draft, validated like any new entry and never published. The copy goes right after the original. A page's slug is the first of `{slug}-copy`,
  `{slug}-copy-2`, … whose path no page holds, published or drafted. While a draft moves what the path hangs off, it is checked both as drafted and as it would publish now, so the copy and the move can publish in either order. Its `[Unique]` fields are left
  empty. A singleton isn't duplicated.
- **Discarding** writes a checkpoint of each part's draft first, because it is the one draft write that loses work. A person who discards by mistake gets it back with `entries.restoreVersion`. Agents confirm a discard, and people aren't asked
  twice. `changesets.addEntry`'s `move` writes the same checkpoint of the shared draft it moves.
- **Events** (`entries.events`): content events for anyone who reads content, the rest with `audit.read` or to the actor who did it ([09](09-security.md#audit)).
- **`uploads.file`** serves with `content:read`, sandboxed and as an attachment for active types, and a transform only within the unsigned policy.

## Later

The first cut keeps room for these; none of them is in it.

- **Admin extensions**, starting with plugin field editors. A model names an editor with `[Editor("key")]`; a module or
  the host registers its script, which the host serves under the admin's CSP (`/admin/static/ext/{name}/`, `'self'`)
  and loads into the editor registry. Built-in editors use the same registry, so a plugin is one more entry in it.
  The same mechanism can later give modules pages and navigation entries, panels in the editor and actions in Find.
  It needs a public, versioned API (`@aronia-cms/admin-extensions`: the registration, the session's typed client,
  i18n, the tokens and a few components) and one React shared through an import map, whose hash the host adds to the
  CSP; that is an ADR of its own when it is built. The assistant (M22) doesn't wait for it: its UI is the admin's own.
  Extensions are code deployed with the host, never written in the admin.
- More UI languages, cropping per preset, asset folders, and real-time co-editing on top of
  patches (a CRDT per rich-text field while a session is open; TipTap's Yjs binding is the likely path; open question 1
  in [12](12-roadmap.md#open-questions)).
