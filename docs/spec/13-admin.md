# 13 Admin

The goal: an editor who never opens a terminal writes, illustrates, translates, reviews and publishes a site's content
in the browser, and sees and approves the work agents did.

The admin is a surface, not a second system. It calls the Authoring API only, holds no rules, and can do nothing the
CLI and MCP can't ([ADR 0024](../adr/0024-admin-on-react-and-tanstack.md)). Every rule it seems to apply (a required
field, a child type, an approval, a lease) is the core's, and the admin shows what the core answered.

## Scope

- **Who it is for: editors, and the people who run the site's integrations.** Editors do day-to-day content work.
  Since M18, the people who look after what the site is connected to and its maintenance (webhooks, jobs, event
  handlers) have the System section; they are defined by permissions, not a role of their own. Developers keep the
  CLI, MCP and plans; views only developers need (schema plans beyond their approval page, tokens, runs, sync, GraphQL
  documents) stay there.
- **A complete editing surface.** An editor can do every content task by hand. Agents work in their own changesets
  ([08](08-agents.md)), and the admin is where people review, preview, approve and publish that work. Since M22 a host
  can add an assistant to the admin ([The assistant](#the-assistant-m22)), an agent like the others: it works in a
  changeset, and the person reviews and publishes. The host stores no conversation ([01](01-vision-scope.md#non-goals)).
- **One app at `/admin`.** The admin grows out of the review UI (`packages/admin`, served by `Aronia.Admin`'s
  `AddAdmin()`): one bundle, one sign-in, one CSP. The review and approval pages become the review part of the
  admin's Changesets section, at the same URLs, so approval links the CLI and MCP hand out keep working.
- **Devices.** Desktop first and usable on a tablet. On a phone: the home page, reviewing and approving, and small text
  edits; the side-by-side preview and the tree's drag-and-drop are desktop and tablet features.
- **Languages.** The admin's own text ships in English and Norwegian Bokmål from the first cut, and so do the model's
  labels where the model translates them ([Languages](#languages)).

## Structure

Every page has the same three parts ([ADR 0045](../adr/0045-one-stage-for-browsing-editing-and-reviewing.md);
[the plan](../plans/admin-redesign.md) has the steps still to come). The **panel** on the left is where a person picks. The
**stage** shows the page itself. The **bar** at the foot of the window says where they are and where edits go
([Where edits go](#where-edits-go)), and has room for the page's modes and main action. The sections:

| Section | What it holds |
|---|---|
| **Home** | Changesets waiting for my review, my changesets, scheduled publishes, entries I edited recently, agents' open changesets; recently published changesets, each with Compare (M24-C); the first four findings of [Statistics](#statistics) |
| **Content** | The site's page tree, a list per entry type, singletons and menus ([Content](#content)) |
| **Assets** | The media library ([Assets](#assets)) |
| **Changesets** | Every changeset the actor can see; creating, working in, scheduling, publishing; the review pages ([Changesets](#changesets)) |
| **Statistics** | What people and AI find and read, as things to do; only on a host with the module ([Statistics](#statistics)) |
| **People** | Users, invitations and roles, for administrators ([People](#people)) |
| **Settings** | The person's own language, passkeys and connections, and the sites as configured ([Settings](#settings)) |
| **System** | Webhooks, jobs and event handlers, for whoever holds their permissions ([System](#system), M18-C) |

Sections, actions and fields the actor may not use are hidden or disabled, from `access.mine`
([Permissions in the admin](#permissions-in-the-admin)). Signing in lands on Home; `/admin/changesets/{id}` and
`/admin/schema/plans/{hash}` stay the approval pages.

**Global search** (Ctrl/Cmd-K) searches entries in the current layer (titles and full text, drafts included,
`entries.search`), takes a path or URL (which names an entry wherever an operation takes one), and jumps to sections.

*As built (M14-B)*: the Search button in the panel's Site tab (its shortcut shown, except on a phone) or Ctrl/Cmd-K anywhere
(except where something below takes the key first: in rich text it is the link picker) opens a command palette (`components/CommandPalette.tsx`): a combobox over a listbox in groups (WAI-ARIA; the arrows move
the active option through `aria-activedescendant`, Enter takes it, Escape closes; a live region says how many entries
matched). Typing searches `entries.search` in the tab's layer (eight results, after 200 ms), each with its type's
label, status and address. Text that is a path (`/about`) or an `http(s)` URL offers only **Open the page at …**:
`entries.get` with `{site}:{path}` (the tab's site) or the URL, which the core resolves through published routes
([06](06-api.md#the-operation-catalog)), then the entry's form; the core's refusal shows in the palette. With nothing
typed it lists the entries opened last in this browser (eight, kept in `localStorage`, written by the editor), and,
filtered by what is typed, **New {type}** for each type the person may create that needs no parent (not components,
assets or singletons; the Content section's create step) and **Go to {section}**.

*As built (M14-B2)*: the recent entries are kept per signed-in user (`aronia:recent:{user id}`, `model/recent.ts`) and
signing out forgets every user's in that browser, so the next person on a shared machine never sees them. Each
remembers the layer it was opened in and opens there again ("in a changeset" beside it; an entry created in a
changeset exists only there). The shortcut is Cmd-K on a Mac and Ctrl-K elsewhere, never both (the other is left to
the page). The palette has a visible close button (a phone has no Escape key).

*As built (M11-B)*: the shell (`components/Shell.tsx`) has a skip link. The site switcher lists `sites.list` (named by its origin's host, else its id),
keeps the choice per tab (`sessionStorage`) and is hidden when the host serves one site; nothing reads the chosen site
yet (Home's panels aren't per site; Content will be). Each page sets the document title ("Changesets · Aronia").
**Home** (`pages/Home.tsx`) has five panels, each with up to five rows, a count and a link to the filtered list:
waiting for my review (`changesets.list` with `awaitingMyReview`, hidden when `access.mine` says the actor can't
approve), my changesets (`owner=me`, open, in review or approved), scheduled publishes (`state=scheduled`), recently
edited (`entries.find` with `editedBy=me`, `sort=-updatedAt`, six rows: the title, the type's label from the manifest's
labels in the UI language, else its `[Display]` label, else its key, the status and the last edit's relative time; an
entry not yet published shows as "Draft") and agents' open changesets (`kind=agent`, `state=open`). Each says what
it would hold when it is empty.

*As built (M11-C)*: after a route change (not on the first page) focus moves to the new page's main heading (`h1`,
given `tabindex="-1"`), once the router has settled on the page; a page whose heading hasn't rendered within half a
second gets focus on `main` instead.
Scheduled publishes on Home come from `changesets.list` with `sort=publishAt`, soonest first, as the host orders them.

*As built (the redesign's A1)*: `components/Shell.tsx` draws the three parts around every page except the full-screen
preview and the compare route.

- **The panel** (`components/FramePanel.tsx`, an `aside` named "Panel", 340 px) has the tabs **Site**, **Today** and
  **Assistant** (WAI-ARIA tabs: one tab stop, the arrow keys, Home and End). Site holds Search and
  the site itself: the switcher (`components/SiteSwitcher.tsx`, hidden with one site), New page, the page tree and what else the site has
  ([Content](#content)), then a link to Changesets. Today says what Home
  shows and links to it. Assistant holds [the assistant](#the-assistant-m22), and isn't there on a host without one or for someone who
  may not use it. The foot, under every tab, has Statistics, People and System, each only for those who have it, and the person's
  menu (`components/PersonMenu.tsx`: their initials; name, email, Settings and Sign out inside).
- **A tab is kept.** It is drawn when it is first shown. After that it stays, `hidden` while another tab shows or the panel is
  closed, and comes back scrolled to where it was. Out of sight it takes no focus and announces nothing. In a window 560 px high or
  lower (zoomed, or a phone on its side) the tab and the panel's foot scroll as one under the tabs.
- **A page's own content in the panel.** `<PanelSlot place="site">` and `<PanelSlot place="today">` (`components/frame.tsx`) draw a page's
  content at the top of that tab while the page shows. No page does yet.
- **Open or closed.** From 1180 px the panel stands beside the page. It is open the first time, and after that as the person left it,
  open or closed and on which tab, kept per person in the browser (`aronia:panel:{user id}`, `model/panel.ts`; a browser that
  refuses storage opens it each time). It names no content, so signing out leaves it. Narrower than that it lies over the
  page: closed on every load, with the page behind it `inert`. A link picked in it, another page showing, Escape or a press
  on the page closes it. Escape and the close button give the focus back to the bar's button, and so does a window made narrower
  while the focus is in the panel. At 820 px and below it covers the page down to the bar.
- **The bar** (`components/Bar.tsx`, 60 px and the phone's safe area) starts with the button that opens and closes the panel
  (`aria-expanded`). Then come the **address as steps** (a `nav` named "Breadcrumb", the last step `aria-current="page"`: the section by
  default; a page names its own with `useBreadcrumbs`) and, at the end, the working-in switch. A page draws its modes and its one
  main action in the bar with `<BarSlot place="modes">` and `<BarSlot place="action">` (`components/frame.tsx`), and its save
  state beside the working-in switch with `<BarSlot place="state">`. No page does yet: the entry editor keeps its own header rows.
- **On a phone** the steps shorten to a back arrow and the page's name. The switch, with the layer's name alone, stands under
  them, after the save state's icon, and the main action is at the end. A page's modes are a row of their own over that. They are
  so up to 1023 px, too.
- **Keys.** F6 goes from the panel to the page to the bar and Shift+F6 the other way, past a closed panel; each part gets the
  focus where it last had it. The skip link and the focus on a new page's heading are as before.

### One person per page

A page is one person's from its first token until it is closed. When they sign out, the browser's other tabs hear it (a
`BroadcastChannel`, once the host has ended the session) and go to the sign-in page. A tab that slept through it finds out at its
next token: when that is another person's, the call isn't repeated. Either way the page is taken down first, with its open forms, what
was typed in them and everything it had read, and with what the tab keeps for the person (the changeset it works in, what it kept over
a step-up, the assistant's conversations); nothing asks about unsaved text, since nobody here can save it. The address then loads again for
whoever is signed in. The same person signing in again goes on where they were. *As built*: `Session` in `src/session.ts`
(`followSignOut`, the environment's `drop` in `main.tsx`), `session.test.ts`.

### Pages that load when opened

Most pages are scripts of their own, loaded when first opened (`lazyPage` in `src/lazyPage.ts`, for every such route in `router.tsx`),
from files named by their content. A tab opened before an upgrade asks for names the upgraded host no longer has. So when a page's
script doesn't load, the tab reads the address asked for again, and **if the host now serves another build** (the admin's page, whose main
script has another name than the tab's) it reloads there by itself. It does so once for each build, so hosts that answer with different builds in turn never
keep it reloading. In every other case the page's place says that it couldn't load, with **Reload** and a link to Home (`components/PageError.tsx`), and the
rest of the admin stays: the host doesn't answer or is starting, the build is the same, or the reload didn't help.

The tab never reloads by itself when that would take work with it. Leaving a form writes what isn't saved, or asks, before the next page's script is asked for. The
full-screen preview hands an unsaved edit to the editor only once the editor's script is there, and asks about it otherwise. The tab doesn't
reload by itself while the assistant has a turn on its way or unsent text in its box (`holdReload`), nor when the person has gone on to
another page meanwhile. A part of a page in use never reloads it: the rich-text editor's field shows its text read-only and says to reload.

### The admin follows the chosen site

With more than one site the **site switcher** offers **All sites**
and each site, named by its label in the UI language (`sites.list`'s `labels`, then `label`, the model's `[Display]`),
else its origin's host, else its id. The choice stays per tab (`sessionStorage`, `*` for All sites). Until the tab has
chosen, it is All sites for someone whose access reaches more than one site (`access.mine`'s `sites`), else the first
site they read. Someone whose grants reach one site of several gets only that one from `sites.list` (`limited`): there is nothing to switch, and
their lists follow it.

Each site has a **mark** (`components/SiteMark.tsx`), in the switcher (its button and the open list), on Content's site
cards and in the changeset site chips: the site's favicon, else its letters on its tint. All sites has a neutral mark.

- **The favicon** loads in the browser straight from the site's origin as `sites.list` gives it (a host per locale: the
  site's origin, else its first locale's that has one): `<origin>/favicon.ico`, then `<origin>/favicon.svg`. It is
  looked for off the page and swapped in only once it has loaded, in the same box, so nothing moves and a failure
  leaves no broken image. What an origin gave, a favicon or nothing, is kept per origin for the page's life
  (`model/favicons.ts`), so the switcher, the chips and the cards look once between them. The admin's CSP lists the
  sites' origins in `img-src` for it ([09](09-security.md#web-hardening)). It is decorative (`alt=""`, hidden from
  assistive technology): the site's name is always beside it.
- **The letters** (`model/siteMark.ts`): the first letter of the name the switcher shows (`siteLabel`), or of its first
  two words when it has more than one ("City Museum" → CM), upper-cased. The tint is one of eight (`--site-1-…` to
  `--site-8-…`, light and dark), picked from the site's id (FNV-1a), so a site has the same colour in every tab and on
  every machine; never teal or magenta, which are changesets' and agents'. Each tint keeps AA contrast on cards, in
  lists and in the switcher (`test/tokens.test.ts`).

- **Follow it:** Home's panels (the changeset panels through `changesets.list`'s `site`, changesets that touch the site;
  Recently edited keeps the site's entries and the shared ones, which belong to every site), the Changesets list (its
  `site`, said in the lede) and the palette's search (`entries.search`'s `site`: the site's entries and the shared ones).
- **Across every site:** the media library, People, System and a changeset's page.
- **One site always:** Content's page tree, a site's own types (pages, types with `[AllowedIn]`), its settings and its
  menus. Under All sites, Content shows no tree: its landing page is **Choose a site**
  (`pages/content/SitesOverview.tsx`, `sites-overview`), a card per site the person reads in `sites.list`'s order with
  its mark, its name and host, its locales, its root page (`sites.tree` with `depth: 0, limit: 1`, else *No root page yet*) and
  how many changesets touching it wait for review (`changesets.list` with `site`, `state: in_review` and `limit: 21`, so
  20 or fewer as counted, then "20+"); no counts of pages or entries. **Open** on a card chooses the site in the
  switcher for the whole admin, and its page tree takes the card's place, with focus on its heading. The panel keeps
  **Sites** (the overview) and only the types whose entries may be shared, as the core says: those in `access.mine`'s
  `unsited` (not a page, a singleton or a redirect, and without `[AllowedIn]`, `ContentTypeSchema.MayBelongToNoSite`),
  entries and assets; where the rest was it says *Pages, menus and site settings show once you open a site*. Their lists
  show every site's entries and the shared ones. A link to another type's list under All sites goes to the overview
  (replacing the URL with `/admin/content`); an entry's editor opens as always, from the entry's own site. Content waits
  for the choice to be known (the site switcher's, else access.mine's sites) before it reads a site's tree or a list,
  and the switcher offers All sites only to someone who reads more than one site.
- **Where things are:** with more than one site, the Changesets list, Home's changeset rows and a changeset's page name
  the sites it touches (`changesets.list`'s and `changesets.get`'s `sites`, `components/ChangesetSites.tsx`: a chip per
  site with its mark, "Touches …" for screen readers). The palette marks a shared entry *Shared*, and under All sites names each
  result's site; Recently edited marks shared entries (and each entry's site under All sites).
- **Preview goes by each site's address** (`sites.list`'s `preview`, a locale's own with a host per locale; [Preview](#preview)).
  The editor previews an entry of a site on its own site. A shared entry (an author) previews through the pages that use
  it on one site: the chosen one when its pages there use it, else (All sites, or no page there) the first site in
  `sites.list`'s order whose pages use it and that has a preview address; the pane lists only that site's pages. A page
  whose site has no preview address says so in the form (`editor-no-preview`, naming `Aronia:Sites:{site}:PreviewUrl`)
  instead of offering Preview; the full screen says the same for such a site (`fs-no-preview`). A changeset's page and
  the assistant's changeset card offer Preview when a site the changeset touches has a preview address, and open it on
  the first of its entries on such a site; when none has, they say so in Preview's place (`changeset-no-preview`).
  Settings → Sites shows each site's preview address, or why there is none. The editor's frame keeps one
  `PreviewChannel` for its life and gives it each frame's origin (`attach(frame, origin)`), so a pane that moves to an
  entry of another site (another origin) keeps working: messages go to, and are taken only from, the frame's own origin.
- **Types by site:** a type with `[AllowedIn]` (the manifest's `allowedSites`, `TypeDef.sites`) is offered only in
  its sites: the panel's lists, New page and New child page in the tree, and the palette's New … . One rule chooses
  where a new entry is offered, which site is sent and its locale (`creationTarget` in `model/create.ts`). A type
  that may be shared is always created without a site, in the place's or the open form's locale, else the default
  locale of the place's site (the palette's locale is the default of the site last chosen). A type that needs a site (a
  page, a singleton, a redirect, or one with `[AllowedIn]`) is offered only where it has a possible site. From a type
  list or the palette under All sites, the possible sites are those the type allows that `sites.list` has; with a site
  chosen in the switcher, the palette offers only types allowed there. From a reference field on an entry of a site,
  only that entry's site is possible, for every type that needs a site: the type is not offered when it isn't allowed
  there, or once the site list has loaded without that site, and while the list loads the entry's site is kept. One
  possible site is used. When several are possible, the switcher's site is used if it is one of them, else the create
  step asks for the site in a site field (`picker.create.site`). A required reference in a shared entry offers only
  types that may be shared. A localized entry in a site keeps the place's locale when it is created in the place's
  site and that site has it: a type list, the page tree, statistics and the palette bring their own locale, and under
  All sites there is no place site, so the created site's default locale is used. A reference field keeps the open
  form's locale when the created site has it. Otherwise the created site's default locale is used. The core refuses
  the rest as before.
- **Shared entries under a site limit** ([09](09-security.md#grant-limits-m21)): a grant limited to a site never
  changes an entry of no site. The core says so in `entries.get`'s `sys.rights` (empty lists for such an actor), and the
  editor opens the entry read-only with **Shared across sites** and the reason (`editor-shared-read-only`) instead of
  the general notice about grant limits; the admin holds no rule of its own here.

Stories: the site mark (one letter and two, every tint, a favicon loaded, loading and failing), the switcher (All
sites, a site chosen, one site in access, the marks with a favicon and two letters), Home, the Changesets list and the palette under
All sites and with a site chosen, Content under All sites (the overview with two sites, a site with a changeset waiting
for review and one without a root page; the Site tab; the frame on desktop and phone) and with a site chosen, a
changeset's page touching two sites and one touching only a site without a preview address, the editor on a shared author for a site-limited person and on a page of a site without a preview
address, the full screen on such a site and Settings → Sites (`libraryHost({ twoSites: true })`; the events site has no
preview address). Tests: `test/multi-site.test.tsx` (and `test/content.test.tsx` for types by site). The browser proof is
`multisiteFlow` in `scripts/admin-shots.mjs`, run by `e2e-admin.sh` (`E2E_ONLY=multisite`) on the sample's two sites,
Example and Docs, each previewing at its own address: Content under All sites (the cards, the panel's lists, a site's own type
sent to the overview) and Open, the switcher, each site's tree, lists and palette types,
the shared author marked *Shared*, each site's page in the editor's pane, the Changesets list by site, and a guide
published in Docs; screenshots in `artifacts/admin-shots/multisite/`.

## Where edits go

- **The shared draft by default.** Opening an entry and typing writes its shared draft, the everyday flow
  ([03](03-content-model.md#the-shared-draft-the-everyday-flow)).
- **Working in a changeset.** The working-in switch picks an open changeset the actor can write to, or creates one.
  While it is on, every write (fields, moves, unpublish, delete, restore) goes to that changeset, the tree and lists
  show the changeset's view, the preview shows its stack, and a banner says so. It is the same idea as a preview stack.
  The choice is kept per tab, forgotten on sign-out, and never brings a tab back into a published or abandoned
  changeset.
- **Agents' changesets** are opened like any changeset: read, previewed, edited (which makes the person an author),
  reviewed and published.
- Where the environment's policy needs approval for direct publishes, the shared draft is still where editing happens;
  publishing goes through a changeset ([Publishing](#publishing)).

*As built (M12-B)*: the **working-in switch** is in the header beside the site switcher (`components/WorkingIn.tsx`),
shown to an actor who may run `entries.update` and `changesets.list`. Its menu offers the shared draft, the current
changeset and the open changesets `changesets.list` returns (agents' among them, by their title or the agent's name), and
**New changeset…** (`changesets.create` with a title and description), which switches to it. The choice is per tab
(`sessionStorage`, `aronia:working-in`, read and written inside `try`), and the editor's address carries it
(`?changeset=`): opening an entry while the tab works in a changeset opens it there, a link into a changeset (a
review's) makes the tab work in it, and switching in the header moves the open form. A banner on every page names the
changeset (a link to it) with **Back to the shared draft**; when the changeset no longer takes edits (not open, in
review or approved) it says so. Home's recent entries are read in the changeset's view. Which changesets the actor can
write to stays the core's: a write the core refuses is held in the form as any refusal is.

*M12-B2*: switching layers (the bar's menu, the note's **Back to the shared draft**, a new changeset) asks the open
form first, the same check as leaving the page (`editor/leave.tsx`): the form writes what is typed, waits for the
answer, and when anything is still held or in a conflict, a dialog lists it with **Keep editing**, **Copy what isn't
saved** (to the clipboard, else into a text box to copy from) and **Discard and switch**; a line says when the copied
Markdown drops a link's `newTab`; nothing unmounts before the answer (the working-in context runs the open forms' guards before it changes). Following a link into a changeset
(`?changeset=`) doesn't ask: the editor follows its address. The banner reads the changeset again every 30 seconds and
when the tab becomes visible; once it no longer takes edits (or a write was refused with `changesetNotOpen`), the banner
turns into an alert naming its state, with **Back to the shared draft** as the primary action.

*As built (M15-A)*: in a changeset's view, an entry never published that the changeset holds no draft of is read from
its shared draft (the core marks its summary `layer: "shared"`, [06](06-api.md#finding-entries)): the type lists, the
library, the tree and the pickers show its title and file with a **Shared draft only** chip and offer **Add to
changeset** (`changesets.addEntry` from its shared draft; in the tree, a row menu item; in a picker, choosing it adds it
first, so a reference to it publishes with the changeset). Entries once published still show the published version
there. `components/sharedDraft.tsx` holds the chip and the action; after any change to a changeset or to what is
published, `components/refresh.ts` reads again every query that shows it (the changeset's page, the lists, Home's
cards, the banner, the content lists, the library, pickers and the open editor).

*As built (M16-B)*: the banner is gone; the frame says where edits go. The switch reads **Edits go to** and the layer's
name ("Shared draft", or the changeset's title, an agent's with the spark), filled in the changeset colour while the tab
works in a changeset, and `.app` carries `data-layer="changeset"` or `"shared"`, which gives the bar
its 3 px edge. The banner's words stay for screen readers as the switch's description (`aria-describedby`: "Edits go to
the changeset …", or what the shared draft means). The banner's actions moved: **Back to the shared draft** is the
menu's *Shared draft* (the same guarded switch, so the open form is asked first), and the menu gained **Open {title}**,
the changeset's page. A changeset that no longer takes edits marks the switch (`data-closed`, the alert icon, the
attention colours) and adds a line right over the bar (`WorkingInClosed`, `role="alert"`, `data-testid="working-closed"`)
naming the changeset (a link) and its state, with **Back to the shared draft** as its primary action; it is read again
every 30 seconds and when the tab comes back, as before. The switch keeps `data-testid="working-in"` and adds
`data-layer`, `data-changeset` and `data-closed` for the tests and scripts.

Since M16-C (the M16-B review's carry-overs): a changeset that no longer takes edits gives `.app` `data-layer="closed"`,
whose bar has a 3 px edge in the attention colour. Someone who may only read (without
`entries.update` or `changesets.list`) who opens a `?changeset=` link sees a reduced switch (`data-reduced`): its name
and description, and a menu holding only *Shared draft*, with no list of changesets read. Below 820 px "Edits go to"
is hidden visually and stays in the switch's accessible name.

The rule for a changeset that closes: **never switch silently while the person works; on load a finished changeset
isn't restored.** While the admin is open, a changeset that stops taking edits under the person keeps the tab where it
is, with the alert and **Back to the shared draft** (above). When the admin starts in a changeset (the tab's choice,
restored after a reload or a new sign-in) or follows a `?changeset=` address, it reads that changeset first
(`useWorkingIn().checking`, one fresh read through the switch's own query). Meanwhile no page reads in it: the editor
opens no entry, Home's recent entries, the tree, the type lists, the keyed entries and the library wait (what the
person starts in that moment, such as the palette or a create, isn't held back: the core refuses writes to a finished
changeset), and the switch
treats its state as unknown (never closed), so the alert never shows on the way out. A finished one (`published` or
`abandoned`; in review, approved, scheduled and failed aren't finished and stay) isn't taken up: the tab goes back to
the shared draft and a line over the bar says so once (`WorkingInLeft`: a `role="status"` live region that is always in the
page, `data-testid="working-left-region"`, filled with the notice, `data-testid="working-left"`: the changeset, a link,
"has been published" or "has been abandoned", that the tab is back in the shared draft, and **Close notice**), until the
person closes it or switches. The address's id may be in any form the core accepts (capitals, say); the check never
compares it with the answer's. Signing out forgets this tab's changeset with the palette's recent entries (the choice
is per tab, so other open tabs keep theirs until they load again), and the next sign-in starts in the shared draft.
When the preview is refused for the form's changeset (`preview.createToken` answers `changesetNotOpen` for a published
or abandoned changeset), the pane says the changeset is closed and offers **Back to the shared draft** (the guarded
switch, after which the focus goes to the page's main area), and the frame shows the closed alert, instead of the
refusal's plain words.

## The entry editor

### Layout

The **Canvas** layout ([Look and layout](#look-and-layout), M16): on a wide screen (1180 px and up) the site's
**preview** ([Preview](#preview)) is the main area and the form generated from the model is an **inspector** column
on the right (380 to 460 px, by the room the panel leaves). Below that width the form is
a centred column and the preview opens as a wide sheet over it (Preview in the header); on a phone the sheet takes the
screen. An entry without a route (an author, a menu) previews through the pages that use it, or, when none does, its
form takes the page's width. Translation mode needs two columns of form: it uses the narrow arrangement (the form
centred, the preview as a sheet) at any width. Clicking a region in the preview focuses its field; focusing a field
outlines its regions in the preview. Navigating inside the preview to another entry's page opens that entry's form
beside it (the preview stays on the page, without loading it again).

The editor's header is two rows above both. The first holds the entry's title, the save state and the actions: History
and Publish (or Ask for approval), with Save version, Duplicate, Unpublish, Discard and Delete in its "…" menu. The
second, quieter row says where edits go (the changeset or the shared draft), the type, the locale switcher with each
variant's status (draft, published, changed, scheduled, deleted), Translate, who else has it open
([Edit leases](#edit-leases)), and at its end how many problems the last check found, which leads to them.

*As built (M16-C)*: `editor/EntryEditor.tsx` picks the arrangement with `editorArrangement` (`editor/preview/layout.tsx`:
`canvas` from 1180 px, `CANVAS_QUERY`, unless translating; `narrow` below it or when translating; `plain` when there is
nothing to preview: no preview URL, no site, no `preview.createToken`, or an entry without a route that no page uses),
written on the editor as `data-layout`. **Canvas**: the width is the window's, so opening or closing the panel never changes the arrangement; the header
(`editor/EditorHeader.tsx`, presentational) spans the width; under it the preview canvas fills the rest of the window
down to the bar on the left and the inspector (`.editor-inspector`, `clamp(380px, 42%, 460px)`, its own scroll, first in the DOM so Tab reaches the form
before the frame) sits on the right. The inspector's tabs are **Fields**, **Problems** (with the last check's count)
and **Details** (the entry panel, and where used for an asset): WAI-ARIA tabs (`TabBar`, a roving tabindex, arrows,
Home, End), opening on Fields for every form, with every panel kept mounted and `hidden`, so the
form's state, the problems found and the rich-text editors survive a switch. **Check for problems** is in the "…" menu
and on the Problems tab; it opens that tab, and **Go to field** (or a region clicked in the preview) goes back to
Fields. A problem with a list item itself (a component of a type its list doesn't take) is on the item's card, collapsed or
open, in write mode too and above the item's fields in full screen; Go to field focuses the card's toggle, which it
describes. **Narrow**: the form is a centred column (780 px, 1080 px in translation mode, where each field shows the
other locale beside it), and the header's **Preview** (`aria-haspopup="dialog"`, `aria-expanded`) opens the preview as
a **modal sheet** from the right, `min(1120px, 100vw)` wide (since M16-D; its scrim covers the panel and the bar too) and the whole screen at 820 px and below. It is a
`role="dialog"` with `aria-modal`, named by the pane's "Preview" heading: opening it moves focus to its **Close the
preview** button, everything outside it is made `inert` (the siblings of each of its ancestors), Escape, Close or the
scrim close it and focus goes back to Preview; a region clicked in it closes it and focuses the field. The pane is made
the first time the sheet opens and then kept (hidden while closed), so reopening shows the page it showed without a
new token or stream. **The header**: row one is the title (the page's `h1`), the save state, Preview (narrow only),
History, the primary action (Publish…, Ask for approval…, or the changeset's Publish…) and the "…" menu (Check for
problems, Save a version, Duplicate, then apart Unpublish (a published entry), Discard and Delete), each shown only when
the actor may run it; row two is where edits go (the changeset's token in its colour, a link to it, an agent's with its
spark, or a neutral *Shared draft*), the type, the locale switcher, Translate, who else has the entry open (avatars, an
agent as its spark) and, at its end, the amber "{n} problems to fix", which opens the Problems tab. **The form** takes
M16's look: flat sections, hairline fields with 6 px radii, a red asterisk after the label of a required field and
a small grey globe after an invariant one's (both explained by a one-line legend above the form, and said in the field's
description for screen readers; in a locale other than the site's first, a writable invariant field's globe has
"Shared by all languages" beside it), help text, the
slug in a box with the page's place before it (host and parent
path, hidden from screen readers), the conflict and conflict-marker boxes in amber with the two values side by side
(stacked in a column under 560 px: the inspector), and leases as neutral notes (an agent's by its spark and name, no
tinted box). In a changeset, top fields the changeset changes are marked "Changed in {changeset}" in its colour, from
`entries.diff` (published to the changeset's draft, read again with each revision; nothing for an entry never
published). Left out: a lease line beside each field (leases are per variant, so there is no field-level presence to
show) and the prototype's "1 thing to decide before review" wording (the count is the last check's problems).

*As built (M16-D)*: the narrow sheet is `min(1120px, 100vw)` with its scrim above the panel and the bar (at 1024 px nothing of
them shows), and `useSheet` leaves `aria-live` regions out of what it makes inert, so the save state and other
announcements still speak while it is open. Widening past 1180 px with focus in the sheet moves focus to the Fields tab
(the sheet and its Close button go). The preview's layer badge keeps its width and only the path ellipsizes. The slug's
prefix is left out when the entry has no URL yet, and when room is short the host gives way before the parent path. On
a phone Translate shares the meta row as its globe alone (its name stays for screen readers), so the header is three
lines. **An asset's form** never takes Canvas: it stays in the centred column at every width, so the focal point picker
is as large as the column allows (its own preview is the image), and the pages that use it open from Preview as the
sheet.

*As built (the frame outlives the form)*: `EntryEditor.tsx` splits the editor in two. `EditorLayout`, not keyed by the
entry, renders the `.editor` element (`data-layout`, `data-sheet`, `editor-translating`), an empty slot for the header
(`.editor-slot`, `display: contents`), the `.editor-inspector`, the preview canvas with its pane, the sheet's scrim and
the announcer, and owns the sheet (open, made, `useSheet`, focus back to Preview) and the folded rail. The form
(`Editor`, keyed by entry, locale, layer and reload) renders its header and inspector into those slots with
`createPortal` and tells the frame its arrangement, translation mode and what the pane previews (`setChrome`; while the
pages that use an entry without a route are read it says nothing, so the frame keeps its arrangement and the preview).
So switching entries never moves or remounts the iframe. The arrangement can change under an open form (those pages or
the sites read, the window resized), so the form is one element in all of them, never one per arrangement: the field
`?field=` focused, and the caret, stay while its panel is the one shown (a narrow window opens on the tab the side column
had). While the next entry is read the previous form stays on screen
(its header, the frame and the preview), the inspector `aria-busy` with *Loading…* in place of its tabs and panels, and
its leave check stands down (the address already moved on; the router asked it before). Focus that was in the old form
goes to the new form's title when it replaces it; focus in the preview's frame stays there (the shell doesn't move it
to the new page's heading either).

### Write mode

A type marked **`[WriteMode]`** ([04](04-schema.md#editor-and-query-metadata)) opens as **one document** instead of a form beside the
preview: for articles, guides and other entries that are mostly writing. The layout comes from the model alone, with no
main field and no per-field roles. A new entry opens with its type's starting content ([03](03-content-model.md#starting-content))
already in its places, read from the entry like any other value; the admin holds no rule of its own about it:

- **Every field without a `Group` is a place in the flow**, in the form's order (`[Display(Order)]`, then declaration
  order; hidden fields left out). The first place, when it is a text field, is the **title** (large); a text field
  right after it is the **subtitle** (lede style). Rich text is written in place; a list of components is built in place as blocks; a single
  component is a block, or a line that adds one; an asset is the picture (its name and facts under it, so a narrow
  window holds both), or a line that adds one; any other kind is the
  field's own editor with its label. Places after the first long one (rich text or a component list) carry a quiet label.
- **Every field with a `Group` is a chip** under the title and subtitle, by group in group order (Details, then SEO, …),
  with the slug, computed and retired fields that belong to no group before them. A computed field's `[Display]` group and
  order place its chip too, its label is translated like a field's, and a `[Hidden]` one is left out. A chip shows the label and a short value
  ("Add Author" while empty, marked when the field has a problem) and opens the field's own editor in a popover over the
  document; Escape, Done or a click outside closes it.
- **Enter** in the title or subtitle goes to the next place; **ArrowUp** at the start of a place goes back to the one before.
  Both step over a picture, which is chosen rather than written (it stays a Tab away).
- **The `/` menu reaches other places** ([Rich text](#rich-text)): after the field's own items comes **"Elsewhere in this
  {type}"**: each other component list's allowed types, an empty single component, picture places and grouped references
  (which open their chip), each saying where it lands. Choosing one goes there (a new item at the end of that list, the
  caret in its first text field) and shows **Back to where you were (Esc)**, which puts the caret back where it was.
- **A component list place** shows its items as blocks with insert points between them, and ends in a line, **"Add to
  {label}"**: `/` there opens the list's types (then elsewhere); plain text typed there makes an item of the list's
  **text-like type** when it allows exactly one (a component type whose only visible field is rich text or multi-line
  text), the text moved into it.

The header has a switch, **Write / Canvas**, remembered per person and type in the browser; Write is the default. Canvas is
the ordinary layout. On a wide screen the document is the main area and the side beside it holds **Preview**, **Problems**
and **Details** as tabs; the header's Preview opens and closes the side. Below the canvas width the document is a centred
column and Preview opens the sheet as in the narrow layout. Translation mode, which needs two columns of form, and an
asset's form never use write mode. Write mode is the form laid out another way: the same rows, rules and writes (conflicts,
leases, read-only fields, "Changed in", the preview's links both ways, Go to field, which opens a chip when the field is in one).

*As built*: `model/writeMode.ts` is the layout (`writeLayout`: places with their role, chips by group; `opensInWriteMode`).
`editorArrangement` gains `write`; `EditorLayout` keeps a side slot (`.editor-side`, `data-side` `closed`, `preview` or
`panel`) before the canvas, and the canvas is the side's Preview panel, so switching never remounts the frame. The form
renders `editor/write/WriteDocument.tsx` in place of the sections: each place is a `FieldRow` with an `appearance`
(`title`, `lede`, `place`, `block`, `chip`; editors may style by it and hold no rule because of it); the chips are a
group (`About this {type}`) of buttons with `aria-expanded` and `aria-controls` on a `role="dialog"` popover placed by
`fieldPlacement`'s `placeOn`. "Elsewhere" is a context (`editor/elsewhere.ts`) the document provides and the `/` menu and
the list line read; going there records where focus was, and Escape (while no menu, chip or dialog is open) or the Back
pill returns to it. The menu reads the form's values when it opens, and each action checks again before writing (a
single component that was filled in since is never replaced). The list line (`ListLine.tsx`) is a combobox over the same menu. The choice is
`aronia:arrangement:{user}:{type}` in `localStorage`. Strings are `write.*`. Tests: `test/write-mode.test.tsx`; the
browser's is `writemodeFlow` (`E2E_ONLY=writemode`), and the demonstration's `write` scene.

### The form

Each field shows its label and description from the manifest, falling back to the field's key
([Languages](#languages)). Fields are ordered by `[Display(Order)]`, then declaration order, and grouped by
`[Display(Group)]` into sections, ordered by where each group's first field is. `[Hidden]` fields aren't shown; `[ReadOnly]`,
`[Computed]` and `[Retired]` fields are shown read-only, and so are fields whose `requiresPermission` the actor lacks, each with
everything inside it; nothing that is read-only is marked as required.
A computed value is an ordinary row here with its own `[Display]` label, description, group and order, its
`{type}.{computed}` translation, and `[Hidden]` leaves it out as for a field; every API still returns its value.
Required fields and constraints are marked from the manifest; they are hints, and the core decides.

Invariant fields carry a mark saying they are shared by every locale (the globe above), and editing one in any locale's
form changes the invariant part.

*As built (#741)*: in a locale other than the site's first, a writable shared field shows "Shared by all languages"
beside the globe in the field's head, always, so focusing the field moves nothing and one click opens its control. The
full sentence ("a change here changes every language") is the globe's title and the field's description for screen
readers. The words take what is left of the head's one line: where they don't fit, and in write mode's empty
picture place, whose own name is centred beside its marks, the globe is shown alone. In the single-field
surface, which has no label before the globe, another language than the default shows the whole sentence beside it,
and the default one "Shared by all languages". `firstClickFlow` in `scripts/admin-shots.mjs` clicks once with a real
mouse at the centre and bottom edge of controls in shared fields.

*As built (typing with many fields)*: a field's row (`FieldRow`) and a list's item (`ListItem`) are memoised, so a key
press renders only the row it changes and what depends on it (the heading, slug, counts, state, preview and warnings),
never the form around it. A row compares its own value (by identity: the edit buffer shares every branch it didn't
change), its place, and the form's shared state (`sameFormShared`: model and UI language, read-only, read-only fields,
translation, changed fields, on-page field, problems, conflicts, refused changes, markers, sys and rights). A row that
doesn't render keeps its context, which is equivalent because that comparison said so. An editor that reads a value other
than its own field must subscribe to it (`useFormValueAt`), since another field's change won't render its row. A list
item's body stays mounted and hidden while it is folded, so half-typed text, uploads and nested fold state survive; the
memoised rows keep a folded item cheap while typing, and reveal from the preview, Problems or the field path still opens
it. A save's answer replaces the draft's values, so all rows render once after an answered save, not on each key press.
Tests: `test/editor-render.test.tsx` counts editor and item renders and holds the shared state, list operations and
folded items.

### Field editors

| Kind | Editor |
|---|---|
| `text` | An input; a textarea with `[MultiLine]`, or when the value already holds a line break (an input would drop it); `[Format]` (`email`, `url`, `color`, …) picks the input type |
| `number`, `decimal` | A number input (`decimal` keeps its string) |
| `boolean` | A toggle |
| `date`, `time`, `instant` | Native date and time inputs; instants in the browser's time zone, stored in UTC |
| `slug` | Generated from the title until edited by hand, editable; a valid slug is lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit, and an invalid one stays unsaved with the reason in the admin's language |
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

**Placeholders**: a field's `[Display(Placeholder)]` ([04](04-schema.md#editor-and-query-metadata)) shows in its empty input,
textarea, number input or rich text's empty first paragraph, translated through the model's label files like its description.

**Insert anywhere**: in a list of components or of objects, a new item can be added before or after any other one, not
only at the end. Each item's **More** menu has **Add above** and **Add below** (with the types to choose from when the list
allows several); with a pointer, an insert point shows between two items on hover. The insert point is for the pointer
only (hidden from screen readers and out of the tab order), so a list gains no tab stop per gap. The write is the
`insert` op with `after` the item before, or `before` the first.

Every editor, built in or later a plugin's, is registered by key in one registry
(`{ kind, format?, component }`), which the form looks up per field. A module's custom field type (not built yet) will get its
editor the same way ([04](04-schema.md#field-types)); until it has one, the field shows as read-only JSON.

**The entry picker** searches entries of the allowed types in the current layer (`entries.search`, `entries.find`),
shows title, type, status and locale, and offers **Create new** for the types the reference may point at: the new
entry's form opens in a dialog, writes where the edit goes (the shared draft or the working changeset), and is picked
when the dialog closes.

### Rich text

The editor is **TipTap** on ProseMirror, with its open-source extensions only. Aronia's document format stays the
contract ([ADR 0007](../adr/0007-portable-rich-text-ast.md)): the node and mark names already match, so the editor reads
and writes it with no converter, and `@aronia-cms/richtext`'s types check what it produces.

- The toolbar and keyboard shortcuts offer only what the field's `allow` (nodes and marks) permits.
- **Components** are TipTap nodes at the top level of the document. Each renders its component type's form, built by the
  same field editors; shared components show their entry and open it.
- Internal links are found in the link picker, with an optional anchor; a query is kept but not shown (as in the `Link` field's
  editor). External links are checked with `isSafeHref`.
- Pasted Markdown is read with `fromMarkdown`, directives included. Pasted HTML is reduced to the allowed nodes and
  marks.
- The node limit and nesting depth stay the core's; the editor shows the problem when a write is refused.

- **The `/` menu** (in every layout): `/` at the start of a line or after a space opens a menu of what the field allows
  (paragraph, headings, lists, quote, code, divider, table) and its component types, filtered by what is typed after the
  `/`; the arrows choose, Enter or Tab inserts, Escape closes and leaves the text. Items with a Markdown shortcut say it
  (`## and a space`), and a hint under the field while it has focus names the shortcuts the field allows (it is the
  text's description for screen readers too). The hint's room is there all along and only its text shows and hides, so
  focusing the field or leaving it moves nothing below (#757), and a click there puts the caret at the end of the text. In write mode the menu also
  offers other places ([Write mode](#write-mode)).
- **The `@` menu**: `@` at the start of a text block or after a space, an opening bracket or a quote (across formatted
  runs too; never inside an email address) opens a menu of the entries the field may link to: the link picker's types
  with an address, in the field's site and layer, searched as the person types (spaces included) with the picker's own
  operation and including drafts they can read. It opens only on a typed change: moving the caret into old text,
  pasting or an external change never opens it, so Enter in old text makes a new line. Each entry shows its title and,
  under it, its type and address, so two with the same title are told apart. An entry without a title is labelled
  Untitled; the word is never stored as text. Choosing replaces only `@` and its query with an ordinary internal link
  mark, keeping the marks at `@` (bold stays bold), whose text is the entry's title in the form's locale (falling back
  to the title listed), else the typed query, else the entry's address; an untitled entry with neither is not offered.
  The title is read when choosing, never by filtering the search by locale, so untranslated entries are still found;
  if that read takes longer than about 1.5 seconds the listed title is used. The choice waits as one pending choice:
  the menu shows a waiting line, text typed beside it stays (the range's end is mapped with association -1), the
  person's caret stays where they leave it, and before inserting the range must still hold exactly the `@query` it
  was chosen with (an outside value, a restore or a deletion inserts nothing and is announced). Escape, the field
  turning read-only, focus leaving the text, or another choice cancels it. The caret ends after the link, typing on
  isn't linked, and one undo takes it back to what was typed; the insertion transaction doesn't reopen the menu (a
  title such as "Dinner @ Oslo"). In a changeset an entry that exists only as a shared draft is marked **Shared
  draft only** and added to the changeset first (as the picker does), with a refusal shown; adding has no timeout and
  without it no link is inserted. A refusal belongs to its `@` and query: a new query or a new `@` clears it, and
  Enter or Tab never choose from a list that isn't shown. Loading, no match and failure are shown and announced;
  Enter is swallowed while searching. Escape closes the menu and leaves the text; after no match, writing on dismisses
  the menu for that `@` for good and leaves the text plain. The menu also closes when focus leaves the text or the
  field turns read-only, and insertion checks `isEditable`. It opens nowhere links aren't allowed: a field whose
  `allow` has no `link` mark, code blocks, inline code and read-only fields. The hint under the field mentions `@`
  where links are allowed.

*As built (the `/` menu and the `@` menu)*: `@tiptap/suggestion` (MIT, pinned at the other TipTap packages' version)
drives `editor/slash.tsx`'s `SlashMenu`, a fixed `role="listbox"` the editable points at with `aria-controls` and
`aria-activedescendant` (`aria-expanded` is not allowed on a `textbox`), announced through the form's announcer; the
items are `richtext/slashItems.tsx`'s, from the same allowed set as the toolbar. Its position is set through CSSOM (the
CSP). The `@` menu is a second `Suggestion` over the same listbox: `richtext/entryLinks.ts` holds its search,
prefixes, constants and link attributes, and `richtext/entryLinkMenu.tsx`'s `useEntryLinkMenu` holds its menu state and
the pending choice (entry, exact source text, mapped range, refusal, title-read abort). It debounces typing (250 ms),
aborts an older query's request, drops a late answer, uses `entries.search` with a query (else `entries.find` for the
latest), limited to the linkable types, the form's site and its layer, with no locale filter. A shared-draft-only entry
is added through `useAddToChangeset` before insertion; a failure shows in the menu and is announced. Its loading,
no-match and error lines have `role="status"`/`role="alert"` and are announced too. In a field over the full-screen
preview, the surface reads the menu marker in the capture phase so one Escape closes only the menu, for both `/` and
`@`. Tests: `test/richtext-editor.test.tsx` ("the / menu", "the @ menu"), `test/entry-links.test.ts`,
`test/write-mode.test.tsx` and `test/field-surface.test.tsx`.

*As built (M13-A)*: rich-text editing is TipTap 3.35.0 (`@tiptap/core`, `react`, `pm`, `extensions` and one package
per node and mark, all MIT, pinned exactly; no Pro extensions) in `packages/admin/src/editor/richtext/`, loaded as its
own chunk the first time a form shows a rich-text field (`lazy.tsx`; until then the field shows its text read-only).
Decisions the bullets above leave open:

- **The schema is the format** (`schema.ts`): the extensions renamed to the format's node and mark names, with exactly
  its attributes, and built per field from its `allow`, so the toolbar, shortcuts, input rules and pasted HTML can't
  make anything else. A stored document older than the field's restriction is reduced on load (`convert.ts`'s
  `reduce`). Nothing is converted: a node remembers which attributes it was stored with (`storedAttrs`) and an
  attribute it didn't have is left out again while it holds its default. The round-trip test
  (`test/richtext-roundtrip.test.ts`) loads every valid document under `tests/fixtures/richtext` (and every Markdown
  fixture's expected document) into an editor and back: all come back equal, except that ProseMirror puts a text
  node's marks in the schema's order (`markdown/nested-marks.json` and `valid/all-nodes.json`, named in the test; the
  format gives mark order no meaning).
- **Components** are atom nodes at the document's top level whose node view (`ComponentView.tsx`) renders the type's
  form with the entry form's field editors in a nested form context: a field at `body[k:KEY].text` reads and writes the
  node's `fields`, one editor step. The view keeps the fields it last wrote in local state, because TipTap draws a
  node view's new node a microtask later and a controlled input drawn with the old value meanwhile loses its caret.
  They are inserted from the toolbar's **Insert** menu (no "/" menu: one way in, reachable from the toolbar's keyboard
  path), moved with the drag handle (ProseMirror's own drag, so it is one step) or **Move up**/**Move down** and
  Alt+Arrow keys, and removed from their header. A key stays with its component through moves; a pasted or duplicated
  component that brings a key the document already has gets a new one, and pasted types the field doesn't allow go.
  A shared component shows its entry's title, read-only, with a link that opens it.
- **Links**: the toolbar's Link and Mod-K open the link picker (`LinkPicker.tsx`) beside the words. They stay marked in the
  text while it is open (`chosenWords.ts`: a decoration, so no `style` attribute), and its heading says which words it
  links. One box finds a page or takes an address. Choosing a page (the types with an address, Create new included) or
  an address (`isSafeHref` first) makes the link at once: exactly the marked words, or the page's title at a bare caret.
  With the caret in a link the picker takes the whole link, says where it leads, and changes or removes it. Removing it keeps the
  words. **Options** holds **Open in a new tab** (`newTab: true`, stored only when true), the anchor and the title; an
  existing query is kept, not shown. However it closes, the text has its caret or selection back. A link chosen with the
  space after it is that link, and only spaces are no words: the title goes in after them. Enter pressed while it searches
  takes the first page found when the answer comes, unless the box has changed since. The words follow
  another person's change that arrives meanwhile. If it changed the words, a link on them, or the caret's place, the picker says so and
  links nothing. It closes when the field turns read-only, as the `/` menu does. On a phone it is a sheet from the bottom, above the
  keyboard, no higher than leaves the words in view over it. A field's drawer is lifted over the sheet. Nothing is added under the toolbar while the caret is in a link: a line there moved
  the text under the mouse. Copying and pasting links in the editor keeps their anchor, query and `newTab` (`data-aronia-anchor`/
  `data-aronia-query`, and the editor's own `data-aronia-new-tab` marker); pasted HTML keeps `newTab` only from that
  marker, never from a foreign `target="_blank"` (the admin's own external links carry `target` in reviews, read-only
  fields and assistant answers). The schema has no free `target`. The review diff marks a link that opens in a new
  tab.
- **Paste**: plain text that reads as Markdown (a block marker at a line's start, emphasis, code or a link, decided in
  linear time) and comes without structured HTML goes through `fromMarkdown`, and directives become components (their
  attributes as fields over the type's defaults, the directive's content into the type's first rich-text field); the
  result is reduced to the field's `allow`. HTML is reduced by the schema; other text becomes paragraphs. A pasted `style`
  is renamed to `data-rt-style` before the HTML is parsed (the CSP reports it otherwise), and the marks read their bold, italic,
  underline and strike from it, so a word processor's `<b style="font-weight:normal">` isn't bold. A paste that
  starts and ends with paragraphs joins the text around the cursor; anything else goes in as whole blocks.
- **Saving** is the field set whole through the edit buffer, debounced as any field, and flushed when focus leaves the
  field (the toolbar, the link picker and a component's form count as inside). A value from outside (Take theirs, a
  restore, another person's save taken in) changes the text in one step between the first and the last difference (`takeIn.ts`),
  so the caret, the link picker's words and a pending `@` link keep their place outside it. Words between two changes lie inside that step, and
  count as changed. It isn't an undo step, and what was typed before it can't be undone after it. The editor's own value coming
  back (normalised, or with a link's title read) is compared by identity and leaves the text and the cursor alone.
  Refusals (the node limit, nesting, allowed nodes) show on the field with the text held, as any field's. Undo is
  TipTap's (`UndoRedo`). Conflicts and diffs render both sides as rich text; translation mode shows the other locale's
  text read-only beside the editor, with Copy.
- **Under the CSP**: the editor is made with `injectCSS: false`; ProseMirror's base CSS and the editor's styles are in
  `styles.css`; no extension renders a `style` attribute (a table column's width is a data attribute). Styles set
  through the CSSOM (the drop cursor's position, the node view wrapper's `white-space`) are allowed by the policy.
- **Accessibility**: the editable element is `role="textbox"` (multi-line) with `aria-labelledby` the field's label and
  `aria-describedby` its description and problems; the toolbar (`aria-controls` the editor) has one tab stop with a
  roving tabindex (arrows, Home, End; Escape back to the text; Alt+F10 from the text to the toolbar), toggles with
  `aria-pressed` and `aria-keyshortcuts`, and React Aria menus for the block type, Insert and table rows and columns.
  Its tools are at least 24 px, and 44 px on one row that scrolls sideways on a phone or under a finger.
  A component is a group named by its type and summary; moves and removals are announced.
- **Where the tools stand** is their parent's choice (`toolsSlot.tsx`): in the text's own field, or, inside a
  `TextToolsSlot`, in the element it names, for the text that has the focus. Nothing in the admin gives a slot yet.
- **Left for later**: a "/" menu, problems inside a component's fields shown on that field (they show on the rich-text
  field), merging and splitting table cells, and Firefox's handling of inputs inside a draggable node (untested).

*As built (M12-A)*: the editor is `/admin/entries/{id}?locale&changeset&field`, linked from Home's recent entries
and from a changeset's review (with its `changeset`), and loads as its own chunk. M12-A builds the form, every field
editor but rich text's, saving, validation and leases; the preview pane, rich-text editing and Publish come with M13 and
M15, History, Restore, Discard, the locale switcher's Add locale, translation mode and the picker's Create new with
M12-B (as built below). Decisions the sections here leave open:

- **Layout.** Until the preview pane comes, the side column holds the **problems panel** and an **entry panel** (each
  locale's status, linked to its form, who has it open, the last edit, when it was published, its address). Below
  860 px the form is one column, the problems panel above the form and the entry panel below it. Since M13-B these
  panels share the side column with the preview as tabs (*As built (M13-B)* under [Preview](#preview)).
- **The registry** is `packages/admin/src/editor/builtins.ts`: `{ kind, format?, component, labelling }`, where
  `labelling` says whether the field's label is a `<label>` for one control or names a group (`fieldset`/`legend`
  semantics through `role="group"`). The form looks every field up there (a format first, then the kind) and falls
  back to read-only JSON. Editors hold no rules: they send values, and the core's warnings and refusals show on the
  field.
- **Values.** An emptied text field is `null` when the field is nullable and `""` otherwise; a non-nullable field set to
  nothing is `unset`. A value the editor can't send yet (a half-typed number, date or JSON, an unsafe link) stays
  local, marked on the field, and is sent once it is valid; so is a slug with a character it can't hold (`.` or upper
  case, or `-` or `_` at either end), and the message is in the admin's language (English or Norwegian).
  `components` and `objects` lists are written as `ops`
  (insert, move, remove by item key, the keys made by the admin) with the item's own fields as paths inside it
  (`sections[k:KEY].headline`). A single `component` field is set whole only when it is chosen or removed; its fields
  are paths inside it as an item's are (`factBox.title`, `factBox.facts` for ops, `factBox.source.name`), which the
  core resolves through the component's `fields` (M12-A2; the path functions take a `Shape` of the model for it). Slugs
  follow the title while the entry has never been published and the slug is empty or still the title's. The rule is
  the core's (`Routing.Slugify`); the admin mirrors it in `model/slug.ts` so the slug follows every keystroke without
  a round trip, and `tests/fixtures/slugs/cases.json` is run by both suites (`slug.test.ts`, `SlugFixtureTests`), so
  the two can't drift: a change to one is a change to both and to the fixtures. The valid-slug rule is shared the same
  way in `tests/fixtures/slugs/valid.json` (`isValidSlug` in `model/slug.ts` and the core's `FieldValues`/`Slug`); the
  slug editor and the create dialog check it as the author types and keep an invalid slug unsaved; `hello-` on the way to `hello-world` is only marked once the field is left. (A read operation
  for one string per keystroke would have been a second surface for nothing the fixtures don't already guard.) *Since
  #757*, the form's slug field takes the message's room as soon as the slug can't be saved, hidden while it may still
  become valid, and keeps it until the field is drawn again, so leaving the field moves nothing that is being pressed.
  Hidden, the message isn't read out. `firstClickFlow` presses a control below the rich text and below the slug.
- **Autosave** (`model/patch.ts`'s `EditBuffer` under `editor/session.ts`) sends at most one batch at a time,
  of no more than one call takes (1 000 `ops`, 2 000 paths; [06](06-api.md#input-limits)): the changes after those wait for the next, in
  order. Each change remembers the value it was based on (a removal the item it removed). Whenever a newer draft state comes in
  (a batch's answer, a conflict's re-read, the 30-second refresh), every unsent change is rebased on it: kept when its
  path still holds its base, dropped when it already holds the value, and otherwise shown as a conflict, so a change
  typed while a batch was out never goes over someone else's save of the same field (the core checks only the
  batch's own fields). A sent value the person has typed over since conflicts with the latest one as yours, and not at
  all when that is what the draft holds. A batch's own values are adopted from its answer. Batches stay internally
  consistent as changes are added and rebased: a value set inside an item the batch removes, or inside a value it sets
  whole, folds into or gives way to the outer change, as the core's grammar requires. A dropped connection retries the same batch with the
  same idempotency key. A refresh no newer than the state the form shows (by revision) is ignored. *M13-A*: one
  that comes while a batch is out is kept, and used when the batch's answer (or a conflict's re-read) is older than it
  (a retry can be answered from the idempotency record); the batch's own places are then adopted only where nothing
  changed them since the answer. The form is flushed when the tab is hidden and before leaving the route.
- **Refusals.** A batch refused for good (not a conflict, not the connection) is split by the problems' pointers
  (`/set/{path}`, `/unset/{i}`, `/ops/{i}`, and index-based ones under `/fields`): the changes they name are held, still
  shown in the form with the core's message on the field and **Try again** / **Discard yours**, and the rest is sent
  again. A value refused in an item that was also moved holds the value, not the move, so the list keeps the order shown.
  A refusal that names no change (a closed changeset, a blocking lease, a permission) holds the whole batch.
  The header says **Needs your attention** while anything is held or in a conflict, and a notice above the form lists
  what isn't saved (with conflicts that have no field of their own: a changed item someone removed, or one you removed
  that someone changed). Before holding anything, the form reads the draft again: if it moved since the batch's
  revision, the refusal may be about a stale view (an item someone removed), so the batch is rebased as on a conflict.
  Typing at a held change's place replaces it. No operation names an item that isn't in the draft: one placed beside an
  item that was refused, or put in and taken out again before it was sent, is placed beside the nearest one left, so the
  list keeps the order shown. Held changes apply after everything unsent, and an item one of them puts in or moves is
  placed again where it was shown whenever the list under it changes, so the order stays whatever comes of later saves.
  *M12-B2*: index-based pointers are read against the draft the core
  counted in: the server's fields with the refused batch applied as the core applies a patch (ops in order, then
  `set` and `unset` outer paths first: `applyAsPatch`), so a refusal inside an item that an insert moved lands on that
  item. Values are compared by identity (`identityOf`): a reference by its id, a shared component by its `ref`, never by
  the title or fields a read expands, so a referenced entry published meanwhile is no conflict.
- **The property test** (`packages/admin/test/session.properties.test.ts`, fast-check) runs the session against a
  simulated host with the core's patch semantics (ops first, outer paths first, `badPath`/`not_found`/validation
  refusals, conflicts per top-level field, idempotency keys, a closed changeset) and a second writer, over random
  interleavings of typing, list operations, sends, answers (lost requests and lost responses, retries), the other
  writer's saves, stale and fresh refreshes and the person's choices. It checks that no save of the other writer's is
  ever overwritten unseen, that the form never shows an older state than it showed, that every typed value ends up
  saved, waiting, held or in a conflict, and that every batch is one the core's grammar accepts and names no item that
  isn't in the draft it is based on, in the order the form shows, and that neither sending nor what comes of it changes
  that order in a list nobody else touched. *M12-B2*: the host
  stores references and shared components as the core does (an id, a `ref`) and expands them on reads (stubs with
  titles, shared fields), and a "publish" command changes those titles and fields without a write; its refusals are the
  core's (`not_found` with no pointer, `badPath` at `/ops/{i}/path`, a taken key at `/ops/{i}/value/key`, validation at
  `/fields/...` in the patched view); it checks that a refusal holds exactly the changes it names and that every
  conflict is at a path the other writer changed. *M23*: a second property has a field open over the page, widened, undone
  and closed among the rest: Undo takes back what the person changed there and nothing the other writer wrote, and leaves
  nothing refused or in conflict. 10 000 runs each by default (a few seconds; 100 000 in about half a minute each);
  `ARONIA_PROPERTY_ITERATIONS` and `ARONIA_PROPERTY_SEED` as for the .NET suites.
- **Validation.** A write's warnings are for the whole entry, so each write replaces the warnings shown. Problem
  pointers are index-based (`/fields/sections/0/fields/headline`) and placed on the item by its key. The problems
  panel's problems also show on their fields; a problem in another locale links to that locale's form with `?field=`.
  For that, publishing's problems carry `entry` and `locale` ([06](06-api.md#errors)).
- **Leases.** The form takes its lease when it opens and releases it when it closes (and on `pagehide`, with a
  `keepalive` request). Someone else's live lease makes the form read-only with **Take over**, as a takeover does with
  **Take back**: an editor doesn't type under another person's lease without saying so. After either, the form reads
  the draft again, since the other person may have saved since it last read. Two browsers of the same person share the
  lease, so they edit together and meet as conflicts. The tabs of one browser tell each other which forms they have
  open (a `BroadcastChannel`): closing one tab releases the lease only when no other tab has the same form open, so it
  doesn't end the lease the others edit under. A tab that crashes leaves the others not releasing, and the lease lapses
  as it would anyway; separate browsers aren't counted (the core keeps one row per holder, not per tab).
- **Assets.** An upload in place (`uploads.create`) makes an entry of the asset type that matches the file's kind, in
  the form's layer, and references it. Thumbnails are read through `uploads.file` (`w=256`) and shown as data URLs, so
  the CSP's `img-src` needs no origin for them (it lists only the sites' origins, for their favicons). An asset nobody has described yet goes by its file's name.
- **References** show the stub's title; stubs carry published titles only, so a referenced entry that isn't published
  is read once (`entries.get` in the form's layer) for its draft title.

*As built (M12-B)*: the entry picker's **Create new…** (`editor/CreateEntry.tsx`, from ref, refs, link and asset
fields, for an actor who may run `entries.create`) swaps the dialog to a first step: the type among the field's allowed
ones, its title field (with the type's own label) and the slug following it when the type has them, and for a page in
the site's tree a parent among the pages the manifest's tree rules allow (a parent type that isn't a leaf and takes the
child, and the child's parent types; "No parent (the site's root)" only when the child has no parent types), found with
`entries.find` in the form's layer. `entries.create` writes where the form's edits go (the working changeset or the
shared draft), with the site a page, singleton, redirect or type with `[AllowedIn]` belongs to and the locale for a
localized type; the core checks every rule again and a refusal shows in the dialog. The site and locale come from the
rule described under [Types by site](#where-things-are): one possible site is used, else the switcher's or open
entry's site when allowed, else the create step asks (`picker.create.site`), and the locale is the place's or open
form's when the created site has it, else that site's default. The dialog sends only the title and slug it
asked for: the fields the call leaves out come back filled from the type's starting content
([03](03-content-model.md#starting-content)), in the
entry it reads straight after the create, with no rule of the admin's own. The new entry then opens in the dialog in the
editor's own form (`editor/CreatedForm.tsx`, a second `EditorSession` and `useFormValue`, autosaving as the editor does);
**Done** writes what is left and picks it. Once the entry exists, the dialog closes only through Done.

*M12-B2*: each create attempt has its own idempotency key, kept while the input stays the same, so a retry after a
lost answer doesn't make a second entry; when the create succeeded and reading the new entry failed, the dialog only
reads it again (**Open it**). The new entry's form takes its lease as the editor does (read-only with the holder named
when someone else has it), writes what is typed before it closes, and has the editor's leave check and held values (a
refusal keeps the value on its field, and Done waits until nothing is held). The parent is a searchable list
(`entries.search` with the typed text, else `entries.find` by last edit, limited to the allowed parent types, in the
form's layer); the core decides the rules again on create.

### Locales and translation mode

- The **locale switcher** lists the site's locales with each variant's status. A missing variant offers **Add locale**
  (`entries.addLocale`), empty or copied from another locale.
- **Translation mode** shows, beside each localized field, another locale's value read-only (its draft, or its
  published value), with a "copy" action per field. Invariant fields aren't repeated.
- The preview follows the form's locale.

A type has languages when any of its fields is localized, as the core decides which types have variants. The manifest's
`types[].localized` is only the default for the type's fields, so the admin doesn't go by it: it works the answer out
where it reads the manifest (`readForm`, `model/form.ts`), and the switcher, translation mode, creating, publishing and
the type lists all follow it. The sample's `author`, with only its `bio` localized, has languages.

*As built (M12-B)*: the **locale switcher** is a menu beside the status in the editor's header
(`editor/locales.tsx`): the site's locales (the entry's own first when it has no site) in the site's order, each
existing variant with its status in the form's layer, and under "Not translated yet" **Add {language}…** (when the actor
may run `entries.addLocale` and the form isn't read-only). Add locale asks for a copy of an existing locale (the current
one by default) or empty fields, writes what was typed first, calls `entries.addLocale` in the form's layer, and opens the
new variant. The locale is in the address (`?locale=`). **Translation mode** is a toggle in the header (kept per tab,
`aronia:translation`); a bar picks the other locale, by default the site's default locale when the form is in another
one, else the locale the person last had open for this entry, else the first other variant. Beside each localized
field that isn't a container (components, objects and lists are walked into, so nested fields are matched by item key)
it shows the other locale's value read-only (its draft in the layer, else published, as `entries.get` gives it; read
again every 30 seconds) with **Copy**, an ordinary `set` of that path; "Same as here" when the values agree, "Not in
{language}" when the other variant has no such item, and no Copy for an empty value. Invariant fields aren't repeated.

### Saving

- **Autosave.** A field's change is written about a second after typing stops, and at once on blur, navigation or
  closing the tab. Each write is `entries.update` with the paths that changed only (`set`, `unset` and `ops`, never
  `replacePart`), the draft revision the form last saw, and an idempotency key, so a retry after a dropped connection
  writes once. The header shows Saving, Saved or Not saved (with a retry), and leaving the page with unsent changes
  asks first.
- **Concurrent changes.** A patch applies unless a top-level field it touches changed since its revision
  ([03](03-content-model.md#the-shared-draft-the-everyday-flow)). On a `conflict`, the admin reads the draft again. When
  the paths it set still hold the values its change was based on (another editor changed a different component in the
  same list, say), it sends the patch again against the new revision; otherwise the field shows both values ("changed
  by Kari: keep yours, take theirs"). The core checks every attempt. Changes not yet sent are compared the same way
  with every newer state the form takes, so they meet another editor's saves as conflicts too.
- **Save version** makes a checkpoint (`drafts.checkpoint`), with an optional note. Autosave history is the core's
  (time-bucketed checkpoints, [03](03-content-model.md#history)).
- **Undo** is the field's own (TipTap's history, the input's) while it has focus. Anything larger is **History**: the
  entry's versions and events (`entries.versions`, `entries.events`), a diff between any two (`entries.diff`), and
  **Restore** (`entries.restoreVersion`, a patch into the current layer). There is no undo stack across the form.
- **Discard** removes the entry's draft in the current layer (`drafts.discard`) after a dry run shows what is lost.
- **Conflict markers** left by a publish under a changeset's draft show on their fields with their values (base,
  published, theirs, mine) and are resolved per field (`drafts.resolveConflicts`).

*As built (M12-B)*: **History** is a drawer (`editor/History.tsx`) with two tabs. *Versions* lists the parts the form
edits (the invariant part and its locale's variant) from `entries.versions`: kind (published, saved version, autosave,
sent for review, before discarding), number, part, who (`actor.name`, added to `entries.versions` and
`entries.getVersion` for this) and when, the note, and the changeset; **Compare with this draft** and **Restore…**.
*Compare* picks any two states (this draft, published now, or a version; beside a version the other side offers that
part's versions only, as the core compares within a part) and shows `entries.diff` with the review page's field-change
components, rich text rendered. *Activity* lists `entries.events`, changed fields by their labels. *M12-B2*: the diff
(the review page's, the history's and Restore's, `components/FieldDiff.tsx`) reads the form model in the UI language: a
plain object or a component shows as its labelled fields, each value by its kind (enums and booleans by their labels,
references by title, rich text rendered); for a whole field's change the entries referenced on either side are collected,
and where two different ids read the same title each shows its address, or its id when it has none or they share one,
wherever it appears on either side—a single reference, a reference list, a component or a shared component named by title,
including insertions, removals and reorders—while differing titles add nothing; a component by its type's label and a short
summary (its title field, else its first text), a shared one with the entry it comes from; a place inside
a value by its fields' labels (`Sections › Questions`), an order change's items by type and summary (else their former
position). Item keys are only in tooltips. The editor's conflict box and conflict markers follow the same rule for
references on either side (`ValuePreview`, internal links included), using the stubs and what the form has already
read, with no extra request per reference; a marker's sides carry the same reference stubs as the entry's fields
(`entries.get` expands them, and `entries.getVersion` for the base side), so both sides show their titles and their
addresses where two share one. **Restore…** runs `entries.restoreVersion` as a dry
run (what it changes, or that the draft already has these values) and restores with the dry run's confirm token when it
gave one. **Discard draft…** (in the header's More menu, for an actor who may run `drafts.discard`) asks for this
locale's variant or every part (a localized type), runs the dry run (each part's changed fields and conflicts, plus the
changes in the form that aren't saved), says the draft is kept in the history, and discards with the confirm token;
the form then opens afresh (in the entry's language when the variant went with its draft). The typed client passes a
dry run's confirm token to an `onConfirmToken` callback (`@aronia-cms/client/authoring`); the admin never makes one up.
Restore and resolving a marker go through `EditorSession.serverWrite`: what was typed is written first, no batch goes
out while the operation runs (with `baseRevision`, the revision the form saw), and then the draft is read again with
anything typed meanwhile rebased on it, as on any newer state (the property test's `own` command writes this way).
*Since #737*: the Versions tab asks `entries.versions` by the entry id alone. Only when that answers `not_found` does
it ask again with the form's target changeset, inside the same query, so no error shows in between; the layer that
answered the first page serves the following pages. An entry that exists outside the changeset, including one created
in a changeset that has since been published, is answered by the first call, so the changeset's checkpoint filter
never hides its shared versions. `entries.diff` and `entries.restoreVersion` already take the target changeset;
`entries.events` and `entries.getVersion` find an entry created in a changeset on their own.

**Conflict markers** are read with the entry (`entries.get` gives `sys.conflicts` since M12-B) and after every write;
each shows on its top-level field with the value before both changes (`entries.getVersion` of the marker's base),
the published value and this draft's, and **Keep this draft's** / **Take the published** (`drafts.resolveConflicts`);
a notice above the form counts them. People acting through the admin (its session client, `access.mine`'s
`actor.client`) are named as themselves; any other client is "through an agent".

### Validation

Draft writes accept incomplete content and return problems as warnings; publishing refuses them
([04](04-schema.md#validation)). Each write's problems show on their fields as they come back. The **problems panel**
runs `changesets.validate` or the publish dry run and lists every problem of this entry from every problem the
validation found, linked to its field, locale and component (a problem in another locale switches the form there).
When the changeset is invalid but this entry has no problem, the panel says that other entries have problems and links
to the changeset; it never says there are none while the changeset can't publish. The changeset page's Validation
groups every problem by entry, each entry linked to its editor, and says when the list stops at 100. Pages that would be
under each other (`treeCycle`, #222) are listed by title, each linked to its editor in the layer, wherever the refusal shows (Validation,
the problems panel, a publish, a move), with what to do in the admin's own words: another parent for a move, a page moved out of the
loop for a changeset. Validation itself
runs in phases (entries, then routes, then scheduled changesets) and stops after the first phase with problems: entries
and routes collect all their problems (a path that can't be planned at all, and the moves check after the route checks,
still stop the phase at the first), and scheduled changesets report the first scheduled changeset the change breaks, as
publishing does.

### Publishing

- **From the shared draft**, Publish opens a dialog about the entry it was opened from, which is ticked. The person's other
  unpublished edits and then others', with their names, are listed under it, unticked. One dry run of `entries.publish` for
  everything ticked says what each entry would publish (the languages with drafts, the changed fields, the address) or its
  problems, each linked to its field. A ticked entry with a problem stops the publish until the person unticks it: the dialog
  never leaves one out by itself.
- **What is ticked** goes out with one `entries.publish`, the other entries in `with`
  ([06](06-api.md#publishing-entries-together)), and the dry run's confirm token. It goes live in one transaction or not at all.
- **Schedule…** and **Ask for approval…** are in the same dialog and move what is ticked into a changeset of
  its own (`changesets.create`, `changesets.addEntry` with `move` for each), then schedule it or send it for review.
- **Where the policy needs approval** for direct publishes (a dry run is refused with `approvalRequired`), asking for it is
  the dialog's main action and the header's button says so. The person stays on the entry, now shown in the changeset it
  moved to.
- **In a changeset**, publishing is the changeset's ([Changesets](#changesets)).
- **Unpublish, Delete, Restore and Duplicate** run their operation's dry run first. Any operation that asks for
  confirmation (`confirmationRequired`) shows what its dry run showed and confirms with its token; the admin never
  builds a confirmation of its own.

*As built (the admin redesign, C1)*: the editor's header has **Publish…**, or **Ask for approval…** where `access.mine`
says the actor doesn't publish the entry's type on its site directly (for an entry outside any site, when any site says
so). Both open `editor/PublishEntry.tsx`, as the Redirects view's Publish does. In a changeset the button is **Publish
changeset…**, the changeset's publish dialog.

- **The lists** (`editor/publish/edits.ts`) come from `entries.find` in the shared draft, newest first: `changed` (live with
  draft changes) and `draft` (not live), merged, with `editedBy: me` for the person's own. Five rows show, and five more
  with each Show more, in each list for itself. An entry whose shared draft holds nothing (`hasDraftChanges` is false,
  [06](06-api.md#finding-entries)) is left out: its edits moved into a changeset, or it was unpublished as it was. The lists
  hold the entry's own site and the entries of no site (authors, files), whose types `access.mine` lists (`unsited`).
  Without the right to make a changeset the dialog is about the opened entry alone.
- **The dry run** (`editor/publish/checks.ts`) runs once what the form holds is written, and again when a tick changes, one at a
  time and always for the newest ticks. The core judges the entries together. The dialog only shows its answer, by entry. An
  entry that is the same as on the site says so, and that there is nothing to publish. A dry run without an answer has **Try
  again**. `approvalRequired`, or `missingPermission` for an entry the core's rights say the person may write, makes asking for
  approval the main action for all that is ticked.
- **A row that can't go out** stays ticked, is marked as such and says "Untick it to publish the rest". The main action is off
  until it is unticked or right. The other rows say nothing of what they would publish meanwhile, since a refused dry run
  doesn't tell.
- **An entry that needs another.** When an error is that another entry isn't live (`requiredRefNotLive`, `parentNotLive`), the row
  names and links that entry (the error's `target`) and the languages it lacks. **Tick both** is there only when a second dry
  run, with that entry in it, no longer has the error and has none that stops that entry. Otherwise the row says why: its
  edits are in a changeset, which is linked, they can't go out as they are, or it has none that would put it there. An entry
  ticked this way may need another in turn, and its own row says so.
- **Right before anything goes out**, what is typed is saved, and it stops while something isn't (a failed save, a refused
  or conflicting value), with **Try again**. A publish carries the dry run's
  confirm token, which the core refuses when an entry was edited, moved or deleted since, or gets another address or visibility
  because of a page above it ([06](06-api.md#dry-runs)). The dry run is then asked again. Schedule… and Ask for approval…
  ask it again before they make the changeset, since `baseRevision` doesn't tell of a move. If an entry isn't what was shown,
  was edited since (`drafts.list`'s revisions) or is gone, nothing goes out: the dialog names it and shows it as it is now. Of an
  entry that only has another address, it says that it moved, and the new address.
  A page that was never live and whose draft moved into a changeset meanwhile says so, with a link to the changeset.
- **A link in the dialog**, to a problem's field for one, closes it, and the field gets the focus.
- **The steps of scheduling and asking** (`editor/publish/sharedMove.ts`): make the changeset, look for others' edit leases with a
  dry run of every move, move each entry with a dry run right before it, then schedule or request the review. Each move names
  the shared draft's revision that was checked (`baseRevision`), so an edit saved since stops it. Every write carries an
  idempotency key, kept while the same call is tried again. Leases are shown once, with **Move it and schedule** (or ask for
  approval). Going no further abandons the empty changeset.
- **A step that fails** keeps what was made. The dialog names the entry it stopped at, links the changeset and says what is
  in it, and **Try again** goes on from that step. Closed after something moved, the editor opens the entry in the changeset,
  and a toast says that it isn't scheduled or waiting for approval yet. When the answer to the last step is lost, the changeset
  is read before anything is said about it. If it can't be read either, the dialog says that the step may have gone through.
- **Asking** takes a title ("Publish {title}", or "Publish {title} and 2 more", editable) and a message for the reviewer.
  **Scheduling** has the changeset's fields ([Changesets](#changesets)), and a time that has passed is refused before
  anything moves.
- **After it**, a toast (`editor/publish/released.ts`) says how many pages went live, as the publish answered, or which changeset is waiting for
  approval or goes live when, with **Open the changeset**. An opened entry that moved stays open, in that changeset, and the
  tab works in it.
- **Words.** The button counts what is ticked: "Publish this page", "Publish 3 pages", and "entry" and "entries" where one of
  them has no page of its own. Ctrl/Cmd+Enter does the main action from anywhere in the dialog.

### Visibility (M20)

Who may read an entry ([09](09-security.md#visibility-m20)) sits beside its placement in the editor's page panel:

- **The editor** shows the entry's own visibility (everyone, signed-in visitors, or groups by their labels), what it
  inherits and from where ("Members, from /members"), and the type's minimum. Changing it is a dry run of
  `entries.setVisibility`: narrowing applies, widening asks for confirmation naming how many pages become readable to
  whom. Without `content.visibility` it is read-only. A drafted change shows as a change, like a drafted move.
- **The tree** marks restricted pages with a lock (and a drafted change like a drafted place), the media library
  restricted assets.
- **Changeset review** shows a visibility change as its own row, and widening is highlighted ("makes 14 pages readable
  by everyone").
- Previewing as a visitor in a given group comes later; a preview shows every visibility.

*As built (M20-D)*: the panel is `editor/VisibilityPanel.tsx`, in the editor's Details tab under the entry's facts (the
Details tab is where placement lives since M16-C), for every entry type, assets included: that is where an asset's
visibility is set, from the media library's card. It reads the pages above the entry one `entries.get` at a time in the
editor's layer (nearest first; a requirement is named once, at the nearest page that sets it, ancestor types' minimums
included), and shows who reads the entry on the site in the end (own, type minimum and inherited, as words: "Members or
Staff", "Members and Signed-in visitors"). The dialog is everyone, signed-in visitors, or some of the model's groups
(checkboxes by their labels, `visibility:{key}` translations from the manifest). Save runs the dry run; a dry run that
doesn't widen is applied at once with its token, one that widens turns the dialog into an alert ("This makes 14 pages
readable by everyone"; who comes from the dry run's `after` for the entry, so inherited requirements count), confirmed
with the dry run's confirm token. Read-only is the hint from `access.mine` (`content.visibility` in the type's scoped
permissions, else the global ones; `access.mine` left `content.visibility` out of a type's permissions until M20-D); for
an actor with a limited grant, the entry's `sys.rights` (whether its `invariant` holds `content.visibility` where the
entry is, [09](09-security.md#grant-limits-m21)) decides instead. A change recorded in the editor's changeset is marked "Changed in this changeset"
from `sys.visibilityChanged` (added to `entries.get` for this; a read of the shared draft would leak another layer into
the editor's). In the shared draft a change to a live entry applies on the site at once (through publishing, as
`entries.setVisibility` does), so there is no drafted state to mark there; the panel says so beside the button. The
tree (`sites.tree`) carries each page's effective visibility as the view would publish it (`effectiveVisibility`, with
drafted changes in a changeset's view and what it inherits from pages above the page that aren't on it), its own
`visibility` and `visibilityChanged`: the row shows a lock (its words, "Readable by Members", for screen readers and as
a title) and a "Visibility changed in this changeset" chip like a moved page's. `entries.find`'s summaries carry the
own `visibility` (null when public) and `visibilityChanged`; the media library shows a restricted badge from them and
the type's minimum. Thumbnails are unaffected: the admin reads files through the Authoring API (`uploads.file`), which
needs no signed address. `changesets.diff` carries a `visibility` object on an entry whose own visibility the changeset
changes, or (since the M20 review) whose recorded move takes a published page under a parent readers read differently
(`before`, `after`, `widens`, the pages whose effective visibility changes and their `count`, computed against
what is published now as the dry run does, not when it was recorded); the review page shows it as its own row under the
entry ("Visibility: Members → Everyone", or "Its new place changes who may read it" for a move, whose own visibility
stays), a widening in a warning notice ("Makes 14 pages readable by everyone"), a narrowing in quiet text. A field
with `[Visibility]` shows a lock and "Only Members" (or "Not published" for `nobody`) beside its label, described by it.

## Edit leases

An open form holds an **edit lease** on the parts it edits, so others see who is editing
([03](03-content-model.md#the-shared-draft-the-everyday-flow)).

- **What it covers:** an entry's variant and its invariant part, in one layer (the shared draft or a changeset's
  drafts), stored in `draft_leases` ([05](05-storage.md)).
- **Holding:** `drafts.lease` takes or renews it every 30 seconds while the tab is visible; it lapses 2 minutes after
  the last renewal, and `drafts.releaseLease` gives it up when the form closes. The same person's other tabs share it.
- **Seeing:** `entries.get`, `entries.find` and the tree carry an entry's live leases (`leases: [{ locale, layer, actor,
  name, since, expiresAt }]`), so lists and the tree show who is editing, and the form's header shows the holder.
- **Writing under someone else's lease:** a write to a leased part by another actor (agents and the CLI included) gets
  a `leasedBy` warning naming the holder, shown in the CLI's and MCP's results too. With `Aronia:Leases:Blocking` it is
  `refused`/`draftLeased` instead, for every actor but the holder.
- **Taking over:** an explicit action (`drafts.lease` with `takeOver`), recorded as an event (`draft.leaseTakenOver`).
  The previous holder's next renewal answers with the new holder; their form says so and turns read-only until they
  take it back.

Leases are advisory protection on top of patches and conflict markers, not the only one. Real-time co-editing comes
later ([Later](#later)).

*As built (M11-D)*: `drafts.lease` and `drafts.releaseLease` ([06](06-api.md#the-operation-catalog)), `draft_leases`
([05](05-storage.md)), `Aronia:Leases` (`RenewInterval` 30 s, `Lifetime` 2 min, `Blocking` false).
The admin's form takes them since M12-A ([The entry editor](#the-entry-editor)); the CLI and MCP see the warnings. Decisions the list above
leaves open:

- **The holder** is the actor (its kind and id) and, for an agent, its client: a person's tabs, sessions and CLI share
  one lease, and an agent acting for them (an MCP host, the CLI under Claude Code) is a holder of its own, so the
  person's open form warns it. A takeover's answer is `held: true, takenOver: false`; the holder taken over from gets
  `held: false, takenOver: true` with the new holder on its next call. Releasing a lease that already lapsed answers
  `released: false` (the caller's row goes anyway).
- **Live** means unexpired and in a layer that can still be written: the shared draft, or a changeset that is open, in
  review or approved. A lease in a scheduled (or failed) changeset doesn't count, and counts again if it is unscheduled
  before it lapses; one in an abandoned or published changeset never counts again.
- **Writes that meet leases** are draft writes to the part, in the layer: every draft save (`EntryWrites.SaveDraftAsync`:
  `entries.update`, `replacePart`, `components.*`, `entries.addLocale`, `drafts.resolveConflicts`,
  `entries.restoreVersion`, plans' steps), discards (`drafts.discard`, `changesets.addEntry`'s `discardShared` and
  `move`, `changesets.removeEntry` and its purge of a created entry) and forks into a changeset
  (`changesets.addEntry`). A write to a variant meets the leases on that variant; a write to the invariant part meets
  every lease on the entry in the layer. Not counted: publishing, unpublishing, deleting, restoring and moving (they
  write published state or structure, and a form sees them through the draft's base), checkpoints, schema actions,
  publishing's rebases, an entry created in the same operation, Aronia itself (the system actor: scheduled
  publishes, runs' bookkeeping) and, since M12-A, environment sync (`sync.pull` and `sync.push`: they apply another
  environment's published content into the sync changeset, and a person's open form there must not make a pull fail).
  Plans (and their runs' chunks) and content migrations count: they are an actor's edits, written into a changeset
  someone may have open, so they get `leasedBy` (and, with blocking leases, a chunk refused with `draftLeased` fails
  its run like any other refusal). In practice a migration writes into its own new changeset, where nobody holds a
  lease.
- **Agents** (M12-A): a lease's layer defaults the way a write's target does ([06](06-api.md#concurrency-and-idempotency)):
  without `changeset` (or `target: "shared"`), a person's lease is on the shared draft and an agent's on its
  per-client changeset, made as its first write would make it, so an agent that leases before writing holds the layer
  its writes go to. `drafts.releaseLease` defaults the same way but never makes the changeset. An agent leases the
  shared draft with `target: "shared"`. A takeover keeps the previous holder with its agent flag, so a person whose
  agent was taken over isn't told it was their lease, and the other way round.
- **Warnings** reach every result that carries `warnings` (`EntryWriteResult`, `ChangesetView`, `DraftDiscardResult`,
  `PlanApplyResult`): the core notes them while the operation runs and the executor attaches them, so no handler
  forgets one. A blocking refusal is `refused`/`draftLeased` (403), naming the holder, and so is its dry run.
- **Events:** `draft.leaseTakenOver` (draft retention) is a content event, so `entries.events` shows it to anyone who
  reads the entry. Taking, renewing and releasing write none (they happen every 30 seconds).
- **The property suite** takes, renews, takes over, releases and lets lapse leases as a second editor (a user granted
  as an editor) in the note programs; `NoteModel` predicts each write's `leasedBy` and, on a host with blocking
  leases (a second fact), `draftLeased` and the refused write's absence.

## Preview

- The pane shows the site through a **preview token** for the current layer's stack (`preview.createToken`: the shared
  drafts, or the working changeset), at the site's preview address (`sites.list`'s `preview`, a locale's own with a host per locale:
  `Aronia:Sites:{site}:PreviewUrl`, else the site's origin; an entry without a site previews on one site its pages use,
  [The admin follows the chosen site](#the-admin-follows-the-chosen-site)). It reloads through the
  existing SSE `change` event after each write ([07](07-frontend.md#preview)).
- **Framing:** the admin's CSP gets a `frame-src` with every site's preview origin. The overlay learns the admin's origin
  from the preview handshake (the token's link carries it, checked against the configured admin origin), not from the
  referrer, which the admin doesn't send.
- **The protocol** is `aronia:focus` (preview to admin, `{ entry, locale, path }`) and `aronia:highlight` (admin to
  preview), with a protocol `version` on every message. Paths are the `entry:locale:path` addresses `editable()`
  emits, with components by key ([07](07-frontend.md#visual-editing)).
- **Entries without a route** (an author, a shared component, a menu) preview through the pages that use them: the pane
  offers those pages from `entries.whereUsed`.
- Front ends without `editable()` still preview; only the focus and highlight links are missing.

*As built (M13-B)*: the pane is `editor/preview/` (`PreviewPane.tsx`, `link.ts` for the link and the message channel,
`layout.tsx` for the tab bar). Decisions the points above leave open:

- **Layout.** At 1200 px and wider the editor is the form and a side column whose tabs are **Preview**, **Problems** and
  **Details** (the entry panel); the column collapses to a rail of the same three (remembered for the tab's session,
  as is the chosen tab), and the form then takes the width. From 760 to 1199 px the editor has two tabs, **Form** and
  **Preview**, with the problems and entry panels under the form. Below 760 px there is no pane (the form as before;
  the site opens in its own tab from a changeset's preview link). The pane shows only when the page has a preview URL,
  the entry has a site and the actor may run `preview.createToken`. Check for problems opens the Problems tab (or the
  Form tab).
- **The token** is made for the form's layer (`{ site, shared: true }`, or `{ site, changesets: [id] }`) when the pane
  opens, in the admin's shown language (`language`; the query key includes it, so switching the UI language makes a
  token again), and made again 45 seconds before it expires (preview tokens end with the session token that made them, 15
  minutes); the pane keeps the page it was showing (the overlay's `aronia:ready` names it), so a renewal doesn't take
  the person back to the entry's page. Preview reads carry field hints for empty fields that declare a placeholder
  (07's [Field hints](07-frontend.md#field-hints)); the pane shows them on the page, a comparison frame's link carries
  `compare=1` and a picture's `static=1` so their overlays hide them. The link is the preview URL's template with `{token}` and `path` (and, for a
  site with a host per locale, `locale`: the chosen page's, else the form's, [07](07-frontend.md#the-admin-preview-pane)), plus
  `admin=<the admin page's origin>` in the fragment; **Open in a new tab** opens the same page without `admin`.
- **The entry's page** is `sys.url` (the published route in the form's locale), else its place in the layer's tree
  (`sites.tree` rooted at the entry, depth 0, which a page never published has once it has a parent and slug: the
layer's draft route, M15-B). A page
  without either says so and offers the front page. An entry without a route lists the pages that use it in the
  form's locale (`entries.whereUsed`, the shared draft's or the working changeset's, each page once, only pages with an
  address; of the rows the core gives per referring locale, the form's locale's, else the invariant one, else the
  first; an entry without locales of its own has no form locale, so the locale in its address counts, which a region
  clicked in the preview puts there, else the site's default), and the pane opens the one chosen, with **Other pages** back to the list. The list is empty-stated when no
  page uses it. An entry outside any site (an author, a tag) previews on the site chosen in the header.
- **The device widths** are full width, tablet (768 px) and phone (390 px), a toggle group remembered per browser; a
  narrower device is drawn at its width and scaled down to fit the pane when the pane is narrower (CSS variables set
  from a `ResizeObserver`, since the CSP allows no inline style). **Reload** loads the link again.
- **Focus from the preview** (`aronia:focus` from the frame's window and the preview URL's origin, version 2, else
  ignored): the same entry and locale reveals the field (collapsed items opened, scrolled into view, its input, its own rich
  text (never a list item's inside it) or a node view's field focused, or, for an editor that is a group (a list, references, a choice, sections), the
  group itself, named by its label; a path the form has no row for falls back to its closest parent) and marks it, as
  **Go to field** does, with a violet edge and a faint violet wash until focus or a click goes elsewhere; another locale
  or entry opens that form at the field (`?field=`). The form is shown first: its tab, and the narrow arrangement's sheet
  closes.
- **Highlight to the preview**: focusing anything inside a field's row or a list item's header posts
  `aronia:highlight` with that path (an item's whole path for its header); the last one is sent again when the overlay
  says it is ready (a new page, a refresh).
- **Trust.** Messages are posted with the preview origin as their target and accepted only from the frame's own window
  with that origin; the frame has `referrerpolicy="no-referrer"`. The site's overlay accepts highlights only from the
  admin origin the CMS confirmed in the handshake ([07](07-frontend.md#the-admin-preview-pane)).
- **Accessibility.** The frame is titled "Preview of {title}"; the toolbar is a labelled `role="toolbar"`; the tab bars
  are WAI-ARIA tabs with a roving tabindex (arrows, Home, End); every control has a label, and the collapse control
  says what it hides.
- **Left for later**: optimistic in-place text updates ([07](07-frontend.md#preview)); since M17-B, [On the page](#on-the-page).

*As built (M14-A)*, the pane's carry-overs:

- **Images that aren't published** show: a preview token's reads give asset URLs a grant bound to the token
  ([07](07-frontend.md#images-in-a-preview)), so an image uploaded into a draft or a changeset shows in the pane before
  it is published.
- **Two tabs, two layers.** Each admin tab names its own preview slot in the link, so two tabs previewing different
  layers in one browser each keep their own token ([07](07-frontend.md#the-admin-preview-pane)); Open in a new tab and
  the site's Exit leave the pane's cookies alone. A duplicated admin tab starts with its opener's slot (sessionStorage
  is copied) and takes a new one when the other tab answers its claim (M14-A3, `TabSlot` in `editor/preview/link.ts`).
  M14-A4: the pane loads its first frame only once the claim settled (no answer within 150 ms, or a fresh slot), so a
  duplicate never loads the site with the copied slot before the original could answer; and a tab coming back into
  view claims again, so when the original was frozen in the background (it answered nobody and the duplicate kept the
  slot), the original takes a new one.
- **Mounted while it shows.** The pane is rendered only while it is visible (the Preview tab, or the side column on
  its Preview tab), so a hidden pane holds no frame or stream; shown again, it opens the page it showed last. Its token
  isn't renewed while the admin's tab is in the background (a stale one is fetched when the tab comes back).
- The pane follows client-side navigation in the site (`aronia:ready` again), the frame is sandboxed, and a region's
  focus from the site counts only after a person's click or key press there.

*As built (the editor follows the preview)*:

- **Following.** A `aronia:ready` naming another page than the one the frame showed, and not the first after the pane
  set or changed the frame's link (its own load: the entry's page, a page chosen, Reload, a token renewal, a new frame),
  is a page the person went to inside the frame (a link, Back, a full-page navigation). The pane resolves its path in
  the stack the frame shows: the Query API's `GET /api/query/v1/sites/{site}/resolve?path=` on the admin's own host
  (the admin is served by it; `connect-src 'self'`) with the pane's preview token as the bearer (`previewResolverFor`
  in `api.ts`, `resolvePreview` among the app's services). An entry (only the latest navigation's answer counts) other
  than the form's, or the form's in another locale, is opened (`/entries/$id` with that locale, the working changeset
  kept, pushed so Back returns; the router asks the open form first, as for any navigation). A redirect, a 404 (a
  listing, nothing there) or an error follows nothing. So an entry without a route, previewed on a page that uses it,
  never jumps to that page; only a page the person goes to from there is followed.
- **The frame survives the switch.** The pane is the frame's (see [Layout](#layout)), not the form's: a new entry
  resets what was chosen for the last one, keeps the token (per site and layer) and keeps the frame's link when the
  frame already shows the new entry's page (paths compared without a trailing slash) or while its page is still being
  read, so nothing loads again. A region clicked for an entry without a route keeps the page it was clicked on (chosen
  in the page picker once the pages that use the entry are read, when it is one of them); a region of another entry
  with a page opens that page. In the narrow arrangement the sheet stays open on a page followed while the form behind it
  switches; a region clicked closes it, whichever entry's, since the field it points at is behind it.


*As built (M16-C)*, the preview in the Canvas layout ([Layout](#layout)):

- **Real widths.** The device control is a segmented group of **Desktop** (1280 px), **Tablet** (768 px) and **Phone**
  (390 px) (`DEVICE_PIXELS` in `link.ts`, remembered per browser): the site is always laid out at that width and scaled
  with a transform to fit the canvas's width (never above 100 %), and the frame is as tall as the canvas allows (its
  height is the available height divided by the scale), so a scaled-down desktop still fills the canvas. Beside the
  control: "1280 px · shown at 68 %" (localized; just "390 px" at full size). Sizes are set as custom properties from a
  `ResizeObserver` (`--preview-scale`, `--preview-width`, `--preview-height` and the box's), never a `style` attribute;
  the focus ring is drawn by the viewport around the scaled box, so it lines up with what shows.
- **The toolbar** names the layer it shows (*Shared drafts*, or the changeset's token) and the page's path, then the
  device control, the scale, Reload and Open in a new tab; an entry without a route has its page picker there.
- **Mounted while it shows** (M14-A) is replaced: in the Canvas layout the pane shows whenever the editor does; in the
  narrow arrangement it is made on the sheet's first opening and kept while the sheet is closed (no stream is lost and
  the token goes on renewing until the editor closes). M13-B's side column with its collapse rail and the tablet's
  Form/Preview tabs are gone; below 760 px the preview is the phone's full-screen sheet rather than none.
- A renewal more than about 24 days away (a far expiry in tests) is capped to the longest timer a browser runs, which
  would otherwise fire at once.

### On the page

*M17* ([07](07-frontend.md#stega), [07](07-frontend.md#editing-on-the-page)): the pane's page maps to the form without
`editable()`, follows the form as an editor types, and takes plain text edits itself.

- **Stega (M17-A).** The pane's reads carry stega marks unless the host or the front end turns them off; nothing in
  the admin changes for it: a region found from a mark sends `aronia:focus` like any other. The pane's toolbar has no
  switch for it.
- **Patches (M17-B).** A field editor that holds plain text (`text` with no `[Format]`, single- or multi-line) posts
  `aronia:patch` with the value it shows as the editor types, at most once per animation frame, through the pane's
  link; the autosave and the refresh after it are unchanged. Values from elsewhere (a restore, a conflict resolved, a
  rebase) aren't patched: the refresh shows them. *As built (M17-B)*: the registry's `patches: true` marks the plain
  `text` editor; the form's row (`FieldRow`) posts through the pane's channel (`PreviewChannel.patch`) with the value
  the field showed before (`previous`), only for a field without a format and only once the overlay's `aronia:ready`
  named `patch`; restores, resolved markers and rebases write through the session, not the row, so they never patch. A
  form opened at a field (`?field=`, a region of another entry clicked) outlines it in the pane itself, without waiting
  for a focus event its listener may not have been there for ([07](07-frontend.md#editing-on-the-page)).
- **Edits from the page (M17-C).** The registry says which editors take edits from the page (`onPage: true` on the
  plain text editors in `builtins.ts`; none else in the first cut: rich text, assets, references, components and lists
  focus the form). On `aronia:ready` and whenever the form changes entry, locale or layer, the pane sends
  `aronia:fields` with the open form's paths whose editor has `onPage` and that the editor may write (a `[ReadOnly]`
  field, a field without write permission or one in a part leased with blocking leases is left out). An `aronia:edit`
  is accepted only from the frame's window and origin, for the open entry, locale and a path in the last
  `aronia:fields`, and only for the one edit open on the page: a `start` that follows a person's activation in the frame
  opens it, each `input` needs that activation and the open edit's field, and its `commit` or `cancel` needs none;
  anything else is ignored. The risk accepted: a framed site's script can type into the field the person is editing
  while they edit it there (drafts only, visible in the form, undone through the history). It sets the field's value
  through the editor session as typing in its field does (`set`, then autosave as patches), so validation, warnings,
  leases, conflicts and history are the form's own, and the field's row shows the value as it changes. `cancel` sets
  the value the edit started from. The pane marks the field's row as it marks Go to field while the page has it.
  *As built (M17-C)*: `onPage: true` sits on the plain `text` editor beside `patches`; `onPageFields`
  (`editor/preview/pageFields.ts`) lists the form's fields at their form paths (objects and components by key), none
  while the form is read-only (no write permission, someone else's lease, which is how blocking leases show here) and
  none `[ReadOnly]`, retired, computed, hidden or in `readOnlyFields`. The pane sends them through the channel
  (`PreviewChannel.fields`, only to an overlay whose `aronia:ready` named `edit`, again after every load) and checks an
  edit against them (`allowsEdit`); the editor takes `start` and `input` only with the person's activation in the frame
  (the frame has the focus, and `navigator.userActivation.isActive` where the browser reports it). The value goes through the form's `set`, exactly as the text editor's change (an emptied nullable field
  is null; the slug follows the title), and the page's other places follow by `aronia:patch` from the value before.
  The row gets `data-on-page` (the Go to field look) and "Being edited on the page" ("Redigeres på siden") beside its
  label, is scrolled into view without taking the focus, and is unmarked on commit or cancel, which also writes at
  once. Not a new way to change content for the editor session: it is `set` on a path, as typing is, so
  `session.properties.test.ts` covers it. A value the form goes back to without typing (a held change discarded, a
  conflict's other side taken) patches the page back where an earlier patch had changed it (`PreviewChannel.sync`,
  from the row: the M17-B verifier's finding), and a new load forgets what was patched.
  *As built (M17-C2, the M17-C verifier's findings)*: the editor keeps one open page edit (`pageEdit` in
  `EntryEditor.tsx`: its path, the value at its start, the last value it set). Only an activated `start` opens it
  (ending any other); an `input` needs the activation and the open edit's path, and no longer begins an edit by itself
  (a script could otherwise write any listed field while the activation from the person's typing lasted); `commit` and
  `cancel` need the open edit's path but no activation (a blur into the admin leaves none), the commit carrying the
  final value (the overlay no longer posts a last `input` first), and each sets the field only while it still holds
  the page's last value (or the start, before any): typing in the form since wins. The pane's `onPageLoad` (every
  `aronia:ready`, a new link or Reload, the frame element going or changing) ends the open edit and unmarks its row; a
  form changing entry, locale or layer remounts, which drops it too.
  *As built (after M22-A's review)*: the page keeps its text while a region is edited, whatever is saved meanwhile, so
  the session remembers what the page showed there as the edit started (`EditorSession.openPlace`). The draft is read
  again as the edit starts. When the page was ahead of the form (it had followed another person's save the form hadn't
  read), the edit is based on what the page showed and saves as usual; when someone else changes the field after that,
  what is typed on the page is a conflict at once (`collide`), never a write over a change the person hasn't seen.
  Cancel puts the field back to the draft's value. The property test's `pageStart`, `pageType` and `pageEnd` commands
  and its `unseenOnPage` check cover this.
- **Accessibility.** In-place editing is a pointer convenience over the form, which stays the complete way to edit; a
  region being edited has `role="textbox"` and the field's label as its `aria-label` (from `aronia:fields`, which
  carries labels in the admin's language), and the overlay announces the start and end of an edit in a live region.
  *As built (M17-C)*: the sentences come with `aronia:fields` (`preview.edit.start`, `startMultiLine`, `commit`,
  `cancel` with a `{label}` placeholder the overlay fills); the region also has `aria-multiline` for a multi-line field,
  and Enter on a focused region that isn't a link starts an edit for a keyboard user. *Since M17-C3* a link follows on a
  plain click and on Enter, as on the site; Alt-click or Alt+Enter on any region opens its field, and the overlay's
  hint beside a link that holds a field is `preview.edit.linkHint` ("{key}-click to open its field", the key "Option"
  on a Mac, else "Alt"), sent with `aronia:fields` ([07](07-frontend.md#editing-on-the-page)).
- **Tests.** The protocol in Vitest on both sides (the overlay's in `@aronia-cms/preview`, the pane's on the fake
  host), the codec's shared fixtures in both suites, the engine's marking in integration tests over REST, `batch` and
  GraphQL (marked only with a preview token, the header and the setting; `stegaClean` gives the unmarked answer back;
  `GraphQLProperties` with marks on), and `e2e-admin.sh`'s `stegaFlow` (`E2E_ONLY=m17a`, `m17b`, `m17c`): a field the
  sample doesn't mark with `editable()` focused from the page, a patch shown before the refresh, a heading edited on
  the page and the form, the draft and the page agreeing after; screenshots in `artifacts/admin-shots/m17-*/`.

### Full screen (M22-A)

The site at the whole window, with the admin reduced to a small bar: for reading a page as a
visitor sees it, editing on it, and (with the assistant) asking for changes while watching them happen. It is the
admin's own, useful without the assistant.

- **Where.** `/admin/preview?site=&layer=&path=&locale=` (the layer `shared` or a changeset id). Opened from the
  editor's preview toolbar (**Full screen**), a changeset's page (**Preview**, where it opens on the changeset's first
  page) and a tree page's menu (**Preview**). The address is the state, so a reload, Back and a shared link land on the
  same page and layer.
- **The frame** is the pane's (`PreviewPane`'s link, token, slot, device widths and following, [Preview](#preview)) at
  the window's size: Desktop shows the site at the window's own width, unscaled; Tablet and Phone are drawn at their
  width, centred. Navigation inside the site follows as in the pane, and changes the address (`path`).
- **The bar** is a labelled toolbar along the bottom edge: the layer (its token, *Shared drafts* or the changeset's
  colour), the locale, the page's title and path, the device control, Reload, **Edit** (the page's entry in the editor
  at this layer), Open in a new tab, **Exit** (back where it was opened from, else Home) and, with the assistant, its
  button. It folds to a small handle at the corner, remembered per browser; the handle is a button that unfolds it.
  Nothing else of the admin is drawn.
- **Editing on the page** works as in the pane (M17-C): the page's entry (the one the path resolves to in the layer)
  gets an editor session without a form, which takes `aronia:edit` through `set` and autosaves as patches, leases,
  history and conflicts included; the bar names the field being edited. Its lease is the person's own, so it doesn't
  stand in the assistant's way ([08](08-agents.md#where-its-writes-go)). A click on another entry's region (Alt-click on
  a link) offers **Edit {title}**, which opens the editor. Any other field of the page's entry opens over the page since
  M23 ([below](#editing-fields-in-full-screen)).
- **Phones.** The bar sits above the system's bottom edge; device widths are hidden (the phone is the device).
- **Keyboard and accessibility.** Focus starts on the bar's first control, and the bar comes first in the tab order
  (the frame after it); no shortcut is taken from the browser or the site (Escape and F6 included); Exit is always the
  bar's last control. The frame is titled as in the pane.
  Axe runs on the bar in both languages and themes, as elsewhere.
- **Pointing** (for the assistant): the admin posts `aronia:point` (admin to preview, a new feature of protocol
  version 2: the overlay names `point` in `aronia:ready`'s `features`; in `bridge.ts`, `link.ts` and
  [07](07-frontend.md#editing-on-the-page)); the overlay then outlines regions under the pointer and takes the next
  click or Enter on one as an `aronia:focus` without following a link or starting an edit; Escape or `aronia:point` with
  `off` ends it. With an overlay that doesn't name the feature, the panel says the page can't be pointed at.

*As built (M22-A)*:

- **The route** is `pages/preview/FullScreenPreview.tsx` at `/preview` (`readFullScreenSearch` in
  `editor/preview/fullScreen.ts`), outside the shell (`Shell` draws only the outlet there). Besides `site`, `layer`,
  `path` and `locale` it takes `from`, the admin path it was opened from, which **Exit** returns to (only a path inside
  the admin, never `/preview` itself; else Home). A page the site navigates to *replaces* `path` in the address rather
  than adding an entry: the frame's own navigation already adds one to the tab's joint history, so Back steps the frame
  back and the address follows. The locale is the one the path resolves to (written back when `locale` is missing),
  shown on the bar, not switched there. Without a preview site, a site or the right to make preview tokens the page
  says there is nothing to preview.
- **Shared with the pane**: `editor/preview/frame.ts` holds what `PreviewPane` and the full screen both use (the
  token and its renewal, the frame's address, the message handling with double-click and following, the device
  fitting, the stored device), and `PreviewPane.tsx` exports the device control, the stage and the layer token.
  `editor/preview/pageEdits.ts` (`usePageEdits`) is editing on the page (M17-C/C2's rules), used by the entry editor
  and the full screen alike.
- **The session without a form** (`PageSession` in `pages/preview/PageSessions.tsx`) is an `EditorSession` on the
  resolved entry at the layer. It takes its lease only when an edit on the page starts (reading a page leases nothing);
  while someone else holds the part (the entry's `sys.leases`, or the answer to its own request) the page takes no edits
  and the bar says "{name} is editing this page", until that lease ends. The bar's title follows the edit as the form's
  heading does (`titleOf`), and shows the session's save state (as the editor's header does) once the page has been
  edited. The draft is read again on the editor's interval (`REFRESH_MS`), when the page says it is ready and as an edit
  starts, and what is being typed is kept ([On the page](#on-the-page)).
- **One session per part.** The sessions live above the frame, one for each entry, locale and layer (`partKey`), so a
  page reached again by any way finds the one it had. A page the person leaves is written at once. If something there
  still isn't saved, its session is **kept**, with its lease, and the bar says "Unsaved edit on {title}" with **Go back**
  (to its page and layer; the frame loads it again even when its link named that page all along) and **Discard**; there
  can be several. Back on the page, the text that isn't saved (refused, or not arrived) is drawn on it
  again. A kept save that didn't arrive is tried again on the interval and when the browser is online again; once it is
  saved, the session closes and its lease is released, as it is by Discard.
- **Leaving.** Exit, Edit, Edit {title} and the browser's Back out of the preview go through the editor's leave check
  (`useLeaveQuestion` in `editor/leave.tsx`, which `useLeaveCheck` uses too): every page's typing is written first, its
  answer awaited, and the person is asked only when something still isn't saved, with each entry named. Closing the tab
  prompts while something isn't saved. So Edit opens the form with what was just saved.
- **Resolving in the editor.** The bar has no conflict UI. A change that was refused, or that someone else changed
  too, shows as "Needs your attention" with a link, **Resolve {field} in the editor**. Opening the entry's own form
  (with the link, or Edit) hands its session over in memory (`editor/handOver.ts`), held changes and conflicts
  included, so the form's own Try again, Keep yours and Discard work on it. Nothing is lost by that, so it isn't asked about; edits kept on other
  entries are. It is asked about when its form wouldn't take it: the changeset was finished meanwhile, the entry can't
  be read, or the tab works in another changeset. Should the form fail to take it even so, the editor's page shows what
  it holds with Copy and Discard (`WaitingNotice`), and leaving asks about it. From the shared drafts, Edit also moves the tab's working-in switch to the shared drafts.
- **An edit cut short.** An edit open on the page ends in the admin when its field is taken away while it is open (in
  `usePageEdits`, for the editor too): a lease that turns out to be someone else's (the full screen asks for it only once
  the edit started), a permission gone, the field no longer offered. The field goes back to its value at the start, as
  a cancel does (only while it still holds what the page set last), the page is patched back and offered nothing, and
  the bar stops naming the field; the overlay's own cancel, refused by then, changes nothing.
- **Edit {title}** is offered for any region the person focuses on the page (a single click, or Alt-click on a link):
  another entry's opens its editor; the page's own opens the editor at that field, or since M23, as **Edit {field}**, the
  field over the page.
- **Entry points**: the editor's preview toolbar (**Full screen**, at the page the pane shows); a changeset's page
  (**Preview**, for people who may make preview tokens: in the changeset's order, the first of its first 20 entries
  with an address there, its own or its tree place's in the changeset, else the front page of the first of them on a
  site; read five at a time; entries the changeset deletes are left out, and one that can't be read counts as having no
  page); a tree page's menu (**Preview**, pages with an address).
- **Focus** starts on the bar's first enabled control. Reload, Edit and Open in a new tab wait for the page (its
  preview token, its entry), so they are disabled at first; once one before the focused control is enabled, the focus
  moves to it, unless the person has moved it meanwhile (on a phone it would otherwise stay on Fold).
- **The bar** is first in the document and drawn at the bottom (CSS `order`), with the safe area's inset under it; the
  folded handle sits at the bottom left (away from the site's own badge), its state in `localStorage`
  (`aronia:preview-bar`; a browser that refuses storage keeps the bar unfolded). On a phone (under 760 px) the device
  control is gone and the site is drawn at the window's width. The bar leaves a place (`extra`) before Exit for the
  assistant's button, which M22-C fills (a bar drawn anew while the assistant's window has the focus leaves it there).
- **Said aloud.** A polite status region beside the bar, there whether it is folded or not, says "Not saved", "Needs your
  attention" with the field, the kept edits and who is editing the page; a save tried again isn't said anew. While
  something waits for the person the folded handle shows the alert icon and names it ("Show the preview bar (Not
  saved)").
- **The shell** leaves the preview bare by the route drawn, not by the address: while the person leaves, the address is
  already the next page's, and the shell drawn around the preview then would mount it, and its sessions, again.
- **Pointing** in the admin: `PreviewChannel.point(on)` (posted only to an overlay that names `point`, and posted
  again after the frame reloads), `pointing`, and the frame hook's `onPoint`, which gets the region pointed at (an
  `aronia:focus`, not handled as a focus) or `null` when pointing ends without one: Escape on the page (the overlay posts
  `aronia:point` with `on: false` to the admin), or a new page whose overlay doesn't point. Pointing outlives a Reload
  or a new frame: the next page's `aronia:ready` is asked again. Nothing in M22-A turns it on; M22-C's panel does (its **Point**, [below](#the-assistant-m22)).
- Tests: `test/full-screen.test.tsx` (route, bar, focus, folding, Exit, following, the formless session taking an
  edit, leaving with a refused and with an unfinished save, kept edits, the hand-over to the editor, a draft changed
  elsewhere, leases, Norwegian, phones, the editor's entry point, pointing), `test/changesets-m15a.test.tsx` (a
  changeset's Preview), `test/session.properties.test.ts` (edits on the page), `@aronia-cms/preview`'s `test/point.test.ts`;
  stories for the bar and the page; `m22aFlow` in `scripts/admin-shots.mjs` (`E2E_ONLY=m22a`), screenshots in
  `artifacts/admin-shots/m22-a/`.

### Editing fields in full screen

*M23.* Every field the page marks can be edited in full screen, not only plain text: an image, formatted text, a link, a
list. The field opens over the page with the form's own editor, on the page's session, so autosave as patches, leases,
conflicts, history and permissions are the form's and nothing is written any other way.

- **Opening.** On a wide screen a double-click on a region that isn't edited in place, or Enter on one, opens its field;
  Alt-click (Alt+Enter) opens any region's, plain text and links included. Plain text stays in place
  ([On the page](#on-the-page)). A single click offers **Edit {field}** on the bar. With a field open, one click on another
  region switches to that field, and a click on the page outside every region closes it.
- **Beside the region.** A popover on the first side with room (right, left, below, above) that leaves the region
  uncovered and, where it can, the assistant's window too. It follows the region as the page scrolls. The region is
  outlined while its field is open.
- **In a dialog** when no side has room, or when the popover grows over its region as it opens (an editor's code and
  previews load late). Which it is settles while nothing has been typed or pressed in it; it never changes afterwards.
- **A list item** (a component, an object in a list) opens all its fields when its own region was chosen. **All of
  {list}** widens an item, or a field in one, to the whole list, with the item in view. **Open in the editor** goes to the
  field in the entry's form.
- **On a phone**, upright or on its side, nothing is edited in place: a tap outlines the region and the bar offers **Edit
  {field}**, which opens a drawer from the bottom. It isn't modal. It takes the height its field needs, at most half of what
  is visible; the page shrinks above it and keeps the region in view, and one tap on another region switches to its field.
  Its handle, dragged or tapped, takes it to nearly the whole height and back; a swipe down closes it, as Done does. It
  stands on the on-screen keyboard (the visual viewport), where formatted text and lists take the height that is left.
  Inputs are at least 16 px, so iOS doesn't zoom in on them, and the drawer takes the focus as it opens, not its input, so
  the keyboard doesn't cover the page before the person has seen what opened. A tap outside every region leaves the
  drawer open: it may be meant for the page.
- **Closing keeps the changes.** Done, a click elsewhere, a press outside the dialog and the swipe down leave what was
  changed; it is in the draft already. **Undo changes**, there while something of the person's can be taken back, leaves
  the field as it would be without what they changed since it opened. What someone else wrote meanwhile stays: field by
  field in an object, item by item in a list, and in one and the same value the later of the two, so over someone else's
  text it isn't offered. A change that was refused or in conflict goes with it. Widened to its list, a field keeps what
  can be undone. While the entry turns out to be someone else's Undo isn't offered, and is again when they are done. After
  it the field's editors start from the value again: no half-typed text or error stays.
- **Escape** closes it when nothing was changed. Otherwise it asks in place of the buttons, with no second dialog: "Keep
  your changes?", with **Keep changes** (focused), **Undo changes** and **Continue editing**; Escape again goes on editing.
  Read-only, it closes without asking. An Escape that closes something inside (a menu, a picker, a suggestion list) doesn't count. Escape on the page does
  the same as in the surface. Escape while plain text is edited in place cancels that edit, as before.
- **What isn't finished** ("12x" in a number, half a position, a tag typed and not added) is no value, so it isn't saved and
  no Keep could keep it. Every way out of the field then asks first: Escape, Done, the swipe down, a press outside, another
  region, the whole list, Open in the editor, an edit in place. A link with no address or entry yet counts too. "What
  you typed isn't finished, so it isn't saved.", with **Continue editing** (focused), **Close
  without it** (what was saved stays) and, when there is something to undo, **Undo changes**.
  A link followed on the page is the exception: the page is gone before the admin hears of it.
- **What can't be changed** is shown read-only with why: someone else is editing the entry, or the person may not. No
  lease is taken for it. A field inside one that can't be written says why as the form does beside that one ("No longer used"). Another entry's region, a shared component's and a hidden field's offer the editor, as before.
- **The assistant.** Its window stays usable beside a popover (the popover is drawn over it where they must meet) and
  behind a dialog; the drawer hides it while open, since a phone has no room for both. An open field counts as editing: the
  preview waits with following the assistant's changeset until it closes. Pointing goes to the assistant, not to a field.
- **Accessibility.** Each surface is a dialog named by its field; only the fallback is modal. The focus goes to the field
  (on a phone, and where it is read-only, to the surface), and on closing back to the page or the bar's button. Every drag
  has a press that does the same: the handle's tap and Done. With reduced motion nothing slides.

*As built (M23)*: `PageSessions` holds the open field (`field`, `setField`, `changeField`) and draws `FieldSurface` in `pages/preview` on the
page's session: `placeField` (`fieldPlace.ts`) finds what a path opens from the model, the session
(`trackUndo`, `canUndo`, `undo`) with `model/undo.ts` what Undo writes, as one three-way merge, `editor/unfinished.ts` what
isn't finished, `fieldPlacement.ts` where a popover goes; `FieldPopover` and `FieldDrawer` are two of the surfaces and the
dialog is in `FieldSurface`. `useDrawer` is the rule for a phone: under 760 px wide, or at most 480 px high with a coarse
pointer. The drawer sets `data-field-drawer` and `--field-drawer` on `<html>`, which the frame's height follows. What the
page and the admin say to each other is in [07](07-frontend.md#fields-opened-over-the-page); with a site whose overlay
doesn't name `open`, the full screen is M22-A's. The editor's own pane is unchanged: the form is beside it. Tests:
`test/field-surface.test.tsx`, `test/session.properties.test.ts` (Undo beside a second writer), `@aronia-cms/preview`'s `test/open.test.ts`, `FieldSurface.stories.tsx`, and `m23Flow` in
`scripts/admin-shots.mjs` (`E2E_ONLY=m23`), screenshots in `artifacts/admin-shots/m23/`.

## The assistant (M22)

*Built (M22-B's panel, M22-C's full screen and pointing).* The admin's side of the assistant in [08](08-agents.md#the-admin-assistant-m22). Shown only when
the host has it on (`aronia-config`'s `assistant`: the models' names, and `budget`, whether a daily budget applies) and `access.mine` lists
`assistant.use`. No rule lives here: the panel shows what the turns' events say.

- **The panel.** It is the **Assistant** tab of [the panel](#structure) on every page (the palette's **Ask the assistant**
  opens it too, no shortcut of its own). Choosing the tab puts the focus in its box; moving along the tabs with the arrow keys, or
  a page that loads with the tab remembered, leaves the focus where it is. When a turn ends while the tab is out of sight, the tab
  gets a mark, and so does the bar's panel button while the panel is closed. The mark adds a sentence to the control's name: "The
  assistant answered.", "The assistant is waiting for your answer." or "The assistant didn't finish.". A live region in the frame says
  the same sentence once. Showing the tab removes the mark, and choosing it puts the focus on a question that waits
  (`assistant/Waits.tsx`, `waits` in `AssistantProvider.tsx`). In the full-screen
  preview it opens from the bar as a small window over the site's corner, which can be moved to the other side and
  folded. One conversation per tab, the same in the panel and in full screen.
- **Starting.** A new conversation asks nothing by default: the default model (the one named `default`, else the first by name) and a new changeset. **Options** offers
  the model (when the host names more than one) and **Work in**: a new changeset, or an open changeset the person may
  write to (`changesets.list`), with the note that the assistant becomes one of its authors, so it needs the approvals
  agents' work needs and loses an approval it had. **New conversation** ends the current one; when its changeset is
  unpublished and has changes, it asks **Keep the changeset** or **Abandon it** (`changesets.abandon`, with its dry run).
- **The conversation** is a `role="log"` list: the person's messages; the assistant's text (Markdown through
  `@aronia-cms/richtext`'s parser, rendered as the admin renders rich text, never as HTML; its links open in a new tab,
  only for addresses `isSafeHref` allows), shown as it streams and
  announced once complete; each tool call as a compact row ("Updated *Title* on *Spring sale* (nb)", "Searched for
  'opening hours'") linking to the entry at the changeset; a refusal as the row's reason in words; a confirmation as a
  card with what the dry run showed and **Apply** / **Don't**; the stop reason when it isn't an answer (the step limit,
  the budget). The box takes Enter to send and Shift+Enter for a new line, and **Stop** while a turn runs.
- **The changeset** shows as a card at the top once it exists: its title, how many entries it changes, **Open** (its
  page in Changesets) and **Preview** (full screen at the changeset). When the conversation's first write creates it,
  the admin offers to switch the tab's working-in layer to it, so the open form and the preview pane show the
  assistant's changes; in full screen the preview switches to it on its own.
- **Live changes.** A `wrote` event for the entry open in the form at that layer makes the editor session read it again
  (`EditorSession` takes another writer's changes as it does a colleague's, typed changes kept and rebased); a preview at
  that layer reloads through its stream's `change` event, as after any write. Nothing is patched in place from the
  model's output.
- **Context** sent with each turn ([08](08-agents.md#context-from-the-admin)): the route, the open entry, locale and
  layer, the full-screen preview's page, what was pointed at (its reference: the host reads the value, withholding
  personal data), the date and time zone. **Point** (in full screen, and beside the pane in the
  editor) starts pointing; the chosen element shows as a chip in the box ("*Hero heading* on *Spring sale*"), removable,
  sent with the next message.
- **Kept** in `sessionStorage` per user (`aronia:assistant:{user id}`): the conversation, the model and the changeset.
  Signing out forgets every user's in the browser's open tabs, as for the recent entries, and ends the turn on its way
  ([One person per page](#one-person-per-page)). A duplicated tab starts with a copy (the
  browser copies `sessionStorage`) and goes on as a conversation of its own in the same changeset; the transcript is
  the tab's, the changeset shared.
- **Budget.** The panel shows what is left today when the host has a budget, and says when it is spent.
- **Languages and accessibility.** Every string in `en.ts` and `nb.ts`; the assistant is told the admin's language. The
  log, the cards and the box are reachable by keyboard; streaming text isn't read out token by token; the panel's
  opening moves focus to the box and closing returns it to the button.
- **Tests.** Stories for the panel's states (empty, streaming, a tool row, a refusal, a confirmation, the changeset
  card, budget spent, pointing) on the fake host with a scripted event stream; Vitest for the conversation's storage,
  the events' handling and the refresh of an open form; the `m22` flow in `e2e-admin.sh` ([08](08-agents.md#tests)).

*As built (M22-B, the panel):* `packages/admin/src/assistant`. `wire.ts` is the one module that knows the endpoint
(`GET /assistant`, the turn's server-sent events read as they arrive, the session token as for every other call, one
retry after a 401); `conversation.ts` keeps the conversation (as the host returned it, sent back unchanged: the
`messages` event replaces it, never appends) and reads the transcript from it, a person's messages that joined after a
turn that failed before answering shown one by one; `AssistantProvider.tsx` runs turns; `AssistantPanel.tsx` and
`parts.tsx` draw them. Where it differs from the above:

- **Starting** has no **Options**: the model is a choice on the empty conversation when the host names more than one,
  and the changeset is always the conversation's own. Choosing an open changeset to work in is M22-C's, with full screen.
- **Preview** on the changeset card opens the full-screen preview at the changeset's first page (as the changeset's own
  page does, `changesetPreviewPage`), when the host has a preview site.
- **The changeset's first write** shows **Work in it** / **Not now** at the top of the panel; Work in it sets the tab's
  working-in. The open form reads its entry again on a `wrote` event for its entry, locale and layer
  (`useAssistantLink` in `EntryEditor`).
- **Context** is the route, the open entry, its type, locale and layer, the site, the admin's language, the person, the
  date and the time zone, as structured values only; the full-screen page and what was pointed at come with M22-C.
- A turn refused before its stream starts puts the message back in the box, before whatever was typed since. A turn cut
  short (**Stop**, a connection that broke off, a page reloaded under it) sends no conversation back, so the model
  doesn't remember it and reads the changeset again when asked. The panel names the changes the turn finished (from its
  tool events), and a step that was still running as not known, since it may have made its change; they stay in the
  changeset. The message goes back into the box only when no tool step had started. A confirmation stays (in the tab and
  in `sessionStorage`) until a conversation from the host replaces it, so an answer that fails or is stopped can be sent
  again. The conversation is written to `sessionStorage` as it changes, before the note of the turn on its way is removed, so a
  reload as a turn ends keeps the turn (#769). A turn whose conversation is kept leaves no note, even when the page was
  already going away. Focus moves to the confirmation's heading when it appears and back to the box after Apply or Don't, and to the
  notice when the assistant turns out off or the budget spent. The log is `aria-live="off"`; a status line says the
  answer once it is complete. A finished or empty changeset is left without asking on **New conversation**.
- A message sent while another answer runs (in another tab, say: [08](08-agents.md#one-turn-at-a-time)) is refused in the
  panel's words and goes back into the box; a turn another one took the place of, and one whose person lost
  `assistant.use`, end with a line saying so. A step whose end nobody saw (`outcomeUnknown`) is shown as not known, never
  as refused: it may have made its change. Calls the model made after the one that asks show as waiting, and run in
  their own rows once it is answered.
- The confirmation of a module's own tool shows what the tool was given and what its trial run answered, and says it may
  change things outside the changeset.
- A status line says how a turn ended when it wasn't an answer. The page behind the panel is inert where the panel lies over it.
- The `m22b` flow in `e2e-admin.sh` runs the panel on the real host with a scripted model on loopback
  (`scripts/assistant-model.mjs`, OpenAI's protocol); the `m22` flow above, with full screen, is M22-C's.

*As built (M22-C, full screen and pointing):* `assistant/pointing.ts` (`usePointing`, the pointed element and what the
turn's context carries of it), the panel's `variant="window"`, and `pages/preview/FullScreenPreview.tsx`. Where it differs
from the above or says more:

- **The window.** The bar's **Assistant** button (before Exit, which stays last) opens the panel as a window over the
  site's top right corner (380 px wide, at most 620 px tall), moved to the top left and folded to its head from its own
  head, both remembered per browser (`aronia:assistant-window`). On a phone (under 760 px) it is a sheet above the bar
  (62% of the height) that shrinks to its head and the pointing line while the person points, so the page shows. It is
  drawn beside the full screen rather than in it, so when the preview switches layers the window, its conversation and
  the focus stay. Opening it there moves the focus to its box; a full screen opened while the panel was already open
  (from the editor) leaves the focus on the bar, as M22-A says.
- **Point** is a button above the box wherever a page with a preview offers a pointer: the full screen, and the editor's
  pane (whose page the panel can point at while the pane is shown: the narrow arrangement's closed sheet offers none). It turns
  pointing on through the frame's channel (`PreviewChannel.point`); the panel says what to do and offers **Stop
  pointing**; Escape in the panel ends pointing before it closes the panel, and Escape on the page ends it there. An
  overlay that doesn't name `point` leaves the button disabled with "This page can't be pointed at." While pointing,
  **Stop pointing** has the focus, and the focus goes back to the box when pointing ends. While pointing, an
  `aronia:focus` is taken without the frame's focus, unlike every other one (the overlay keeps the press before the
  click from the page, which keeps the focus out of the frame too), asking only for an activation
  (`navigator.userActivation`). That check is no safeguard: the person's own press on **Point** makes the activation
  active, so the page could name any region in that time, and any entry it references (an author card) is a legitimate
  thing to point at. What keeps pointing safe is elsewhere: the host reads the value as the person's assistant, with
  their rights and the withholding of personal data ([08](08-agents.md#context-from-the-admin)), and the person sees
  the chip, naming the field and the entry, before anything is sent, and can remove it.
- **The pointed element**: a region whose entry isn't a uuid or whose path isn't a field path makes no chip. The chip
  names the field (its label, walking objects, components and lists by key in the model) and the entry (its title), from
  the page's editor session when it is the page's entry, else from `entries.get` at the layer shown ("*Heading* on
  *Spring sale*", the remove button named after it), and the focus comes back to the box. The next message carries its
  reference only (`pointed`: `entry`, `locale`, `path` and `changeset`, the layer shown); before it goes, the page's own
  editor session for that entry is saved, so the host reads what was typed; when the save fails or leaves changes
  refused or in conflict, nothing is sent, the message and chip stay, and a notice says to resolve them first. A read
  for the chip that comes back after the message went (or after the chip was removed) is dropped. The host reads the value and decides what
  the model gets ([08](08-agents.md#context-from-the-admin)). The chip goes with the message; one refused before its
  turn started gets the chip back with its words. The person's message in the log says what it was sent pointing at
  (read from the turn's context, as the host wrote it, in the conversation; the field's label in the admin's language,
  by the `fieldId` the host names). The pointing line's live region holds its
  words only; **Stop pointing** sits beside it.
- **Context** in full screen adds `page` (`site`, `path`, `locale`, `entry`) and the layer shown, and the page's entry as
  the open entry (its session links to the assistant as the form does: a `wrote` event for it at the layer shown reads
  it again).
- **Following the changeset.** A write the assistant makes in another layer than the one shown (the first write's new
  changeset, or a chosen one) replaces the address's `layer` with it while the person still looks at the layer the
  conversation last showed (where the turn started, or what it followed to): the frame gets a token for that changeset
  and shows the same page. While the person is editing on the page the switch waits and happens when the edit ends. A
  layer the person chose meanwhile stays, and the panel offers the changeset instead (**Show its changeset**). Writes in the layer shown reach the page through its stream's `change` event, as before. After
  following, the panel says that the page shows the changeset over what is published, so shared drafts that aren't
  published don't show, with **Show the shared drafts**. That is the preview stack's rule (03, and the changeset preview
  above): a changeset's stack is published content plus the changeset, so a reference to an entry that was never
  published (an author, an uploaded hero image) doesn't resolve there, and a value with an unpublished change in the
  shared drafts is not what the changeset starts from. The **Work in it** offer isn't made where the page already shows
  the changeset.
- **Work in** is offered on the empty conversation (no **Options** behind it), to someone `access.mine` says may run
  `entries.update` and `changesets.update`: **A new changeset** (the default) or an open changeset from `changesets.list`, with the note about authorship and approvals; the choice is the conversation's
  `changeset` from the first turn on, checked by the host before the first model call (as a write into it would be:
  readable, in a state writes take, and the person may write into changesets) and on every write. **New conversation** leaves a chosen changeset
  as it is (it never offers to abandon it), and a chosen changeset never offers **Work in it** (no `changeset` event).
- Tests: `test/assistant-full-screen.test.tsx` (the window, focus, Point on and off, Escape, a page that can't point,
  regions that aren't an entry's field, the chip and its removal, the reference sent, a nested field and another entry,
  the refused message getting its chip back, following the changeset with its notice and back to the shared drafts, the
  offer when the person chose another layer mid-turn, re-reading the page's entry, Work in, the window's side and fold,
  Norwegian, the editor's pane saving the form before the turn, and its closed sheet offering no pointer); the host's
  side in `AssistantTurnTests` (a value read at the layer shown, personal data withheld, a path inside it, bogus
  pointers, a value over the limit, non-ASCII text, a person who can't read, and chosen changesets that are published,
  abandoned or only readable); stories for the window, pointing, the chip, a page that can't point and a chosen
  changeset, and the full screen with the assistant; the `m22` flow in `e2e-admin.sh`
  (`E2E_ONLY=m22`), screenshots in `artifacts/admin-shots/m22-c/`.
- **Fixes from verifying M22-B:** the context's `layer` is the open entry's own when there is one (its shared draft was
  sent as the tab's working changeset).

## Content

- **The tree** (`sites.tree`): the site's pages in the current layer, drafts and unpublished pages included, each with
  its title, type, status, locales and leases. It pages and expands lazily, as the Query API's tree does
  ([06](06-api.md#trees)).
  - **Move and reorder** by drag-and-drop, with keyboard equivalents (cut and paste, move up and down) and a "move to"
  dialog (`entries.move` with `after`/`before`).
  - **New child page** offers the types the manifest's `childTypes` and `parentTypes` allow there.
  - Unpublish, delete and restore; deleted pages appear under a filter.
  - In changeset mode these are recorded in the changeset, as the API does.
- **Lists per entry type:** title, status, locale coverage, last edited by and when, leases; sortable, and filterable by
  status, locale and who edited (`entries.find`). Deleted entries under a filter. The title sort follows the language's
  alphabet, as `entries.find` does (docs/plans/sorting.md): with a locale chosen, that locale's rules for types with
  variants and the entry's default locale's rules for types without variants; without one, each entry's title in the
  language it is shown in; untitled entries last both ways.
- **Singletons and menus** open their entry directly (`entries.singleton`). A keyed menu's list (`entries.find`,
  `sort=title`) uses the same title order.
- The page tree keeps its recorded place order (never by title). The media library stays newest-edit first, the palette
  and pickers stay in search-rank or edited order, and where-used stays in the reference's order; the statistics page
  list's title tie-break uses the same title keys as `entries.find`.

*As built (the redesign's A2)*: a person picks content in the panel's **Site** tab (`pages/content/SiteTab.tsx`), and it opens on
the stage. From the top the tab has the site switcher, **New page**, the site's page tree and **Also on the site**.

- **The tree in the panel** (`PageTree.tsx`, `variant="panel"`) draws a page as one line of 36 px (46 px on a phone and a touch screen):
  an icon (the front page, a page with pages under it, a page), the title, bold where it holds other pages, and its marks. The marks are
  a pencil for an edit in the shared draft, layers for one in the working changeset, a crossed ring for a page not on the site, locks
  for restricted and read-only pages, and who has it open. Each has its words for a screen reader, in the row's name too. A title
  that doesn't fit ends in an ellipsis and shows whole on hover and focus. The row's actions show on hover, on focus and on the open
  page; a touch screen has the "…" menu always.
- **The page on the stage** is filled and has `aria-current="page"`, whichever way it was opened. The pages above it open, found by
  climbing from it (`sites.tree` rooted at the page, `depth: 0, limit: 1`), and it is brought into view when it isn't in view already. That
  never happens under a person who is on another row, drags or has a menu open. Moved by someone else, the pages above it open again
  after the next read. A page the person folded stays folded: its row then has a light fill, and its name says that the open page is
  under it. Another changeset or the shared draft chosen keeps the panel's scroll, at the first row in view that the new tree has. Its title follows its form as it is typed. Its status is
  read again after a save. Picking a page keeps the changeset, the locale and where the panel is scrolled to.
- **A long level** shows its first 40 pages in the panel, those after them that are loaded and have edits, and the open one. A last row,
  **All 2,140**, opens the whole level on the stage (`/admin/content?under={id}`). The number is the core's (`sites.tree` with `count`,
  asked for with a level's first pages; above 5000 the row says "more than"). While some of the level isn't read, a line under the
  number says that pages further down may have edits that don't show there. A page not on the site counts as an edit, and the last
  ten pages made, copied or moved stay shown wherever they are in their level (`TreeStore.keep`).
- **Also on the site** (`AlsoOnSite.tsx`) lists the site's types without a tree, Media, its menus (a type with an entry per key,
  folded, its entries read when opened, with New for another key), its settings and Redirects, each only for a person who may read it.
  An entry on the stage that isn't in the tree is marked there by its type. Type names are the manifest's labels in the UI language.
- **Out of sight it reads nothing.** The tab stays mounted while another shows, and its reads wait (`shown`).
- **Organise** opens `/admin/content`, the tree on the stage (`ContentTree.tsx`): the same component over the same store
  (`variant="stage"`), with columns for the locales, whether the page is on the site and who has it open. It has room for moves over a
  whole site, shows a long level whole, and holds the deleted pages and the lists of the tree's own types.
- **States:** a site without pages says so. A failed read says why, with **Try again**. A person who may read no page type gets a line
  that says it, and still sees the rest of the site.

What the tree does, in either place:

- **The tree** (`PageTree.tsx`, `treeStore.ts`) is a React Aria tree grid. The top level is a
  `sites.tree` walk of depth 0; a page's children are a walk rooted at it, depth 1, read when it is first expanded,
  50 at a time, with "Show more pages" on the stage continuing the level's cursor, so what it reads follows what is open, never the
  site's size. After a move, a creation or a delete, the levels that are loaded are read again, each as far as it
  showed (up to 200 a call). On the stage each row has the title, the type, a pill per locale toned by its status (the language and
  status in words for assistive technology) and avatars for other people's leases (the person's own forms in this admin
  aren't shown; an agent acting for them is). Each row has an actions menu: New child page, Move to…, Cut, Duplicate, Unpublish
  and Delete. Arrows, Home/End and type-ahead are the tree grid's; Enter opens the editor. **Keys:** Alt+Up/Down
  moves a page among its siblings (`entries.move` with `before`/`after`), Ctrl/Cmd+X cuts a page and Ctrl/Cmd+V pastes
  it under the focused page when the rules allow it there, else after it; Escape drops the cut; Shift+F10 (or the
  context menu key) opens the row's menu. A move that is refused, a failed Add to changeset and a move recorded in a new changeset show in a notice stuck to the lower edge
  of what scrolls, with Close, and the live region says the same with the reason. A move is announced in a live region and focus follows the moved page; when
  it lands beyond the part of its level that is loaded, focus goes to its new parent (or the level's Show more) and the
  announcement says it is further down (M14-A2). While a page is cut or dragged a line at the tree's foot says how to place it or
  drop the cut; otherwise no help shows.
- **Drops and pastes are offered only where the manifest's tree rules allow them**: the child must be a tree page, at
  the top level only without `parentTypes`, under a parent whose `childTypes` and its own `parentTypes` allow it, never
  under itself or a page below it (as far as the tree has read). These are hints: the core decides, and a refusal
  shows above the tree with its reason. Every page the tree shows is a neighbour a move can name, published or not:
  unpublished pages hold draft places among their siblings (M14-A2, [06](06-api.md#trees)), which edits, discards and
  publishes of their drafts leave where they are (M14-A4, their drafted place, [05](05-storage.md#drafted-places)).
- **Move to…** searches the parents the rules allow (`entries.search` with a query, else recent pages of those types,
  and the site's top level where allowed), leaving out the page itself and its descendants (the first 200 of its
  subtree, read with `sites.tree`; the core refuses a cycle anyway), then a position among that parent's children (at
  the end, before or after one). The parent list scrolls inside a border with a shade at the edge that has more; its rows have no borders of their own
  (a tint marks the chosen one; M14-A4), and its label sits at the rows' inset (M14-B).
- **New child page** (and New page at the top level) offers the types the rules allow there (each with its
  description), then M12-B's create step with the parent fixed, and opens the editor.
- **Unpublish, delete, restore and duplicate** run a dry run first and show what it found (the side effects and
  warnings), then the real call with the dry run's confirm token. Deleted pages are listed under "Show deleted pages"
  (`entries.find` with `deleted`, the tree's types), each with Restore. *M14-B*: a delete whose dry run warns
  `unplacedChildren` (pages under it that aren't published, which the deleted page hides from the tree) says so in the
  UI language with the count, and the deleted list says "n pages under it" for each (`entries.find`'s
  `unplacedChildren`, [06](06-api.md#finding-entries)).
- **In the shared draft**, moving a published page moves it on the site at once (as `entries.move` with
  `target: "shared"` does), which the page says, and the core asks for a confirmation (M14-A2): every move (drag,
  Alt+arrows, paste, the menu, Move to…) runs `entries.move`'s dry run first, and when it returns a confirm token a
  dialog lists the addresses that change (`moved`, the first 100 and how many more) before the real call with the
  token; a move of an unpublished page (no token) goes through at once (`moveFlow.tsx`). Where a direct change to
  published content needs an approval, the refusal shows in the dialog with **Move it in a new changeset**, which
  creates a changeset named after the move, records the move there and links to it. **In changeset mode** every action
  goes to the working changeset without a dry run, and a page moved there is marked "Moved in this changeset".
- **Lists per type** (`/admin/content/types/{type}`, `TypeList.tsx`): a table with the title, status per locale,
  locale coverage (the locales with a variant of the site's), last edited by and when, and leases. Title and last
  edited sort (`aria-sort`); status, locale, "Edited by me" and Deleted filter, all in the address (the default sort,
  newest first, is left out of it); the filters fold behind a button on a phone, where a select sorts instead of the
  headers. "Show more" continues the cursor. New creates an entry of the type and opens it; deleted rows have Restore.
  `site` is sent for routed and singleton types only.
- **Redirects** have a view of their own in place of the list ([below](#redirects)).
- **Singletons** open their entry (`entries.singleton`); one not made yet is created (empty) when the person may create
  entries, then opened; if someone made it meanwhile (`singletonExists`), theirs is read again and opened. A keyed
  type's entries come from `entries.find` sorted by title, in the language's alphabet. "New {type}" uses the type's label as a noun (lower case
  first letter unless it is an acronym; "Opprett {type}" in Norwegian, which has no gender-free "new").

### Redirects

*As built (#525)*. The list of the model's redirect type (`/admin/content/types/{type}` where the type has `redirects`; `pages/content/Redirects.tsx`,
loaded when opened) shows a site's redirects from `redirects.list` ([06](06-api.md#redirects)): those people made and, read-only, those
moved pages left. The columns are the address, where it leads (the page's title and URL, the address, or Gone for a 410 with no target), the type (301, 302, 307, 308 or 410) and
the status, which for a moved page's says so, with how long it is kept under the address. A row opens in the entry editor; it can be
deleted and restored as in any list, and in the shared draft published from the row through the editor's own publish dialog, or sent for review where
that needs approval. In a changeset the rows are as it has them, and it is published whole.

- **One search box** filters by address and target. What reads as an address (it starts with `/`, `http://` or `https://`) is also looked up with
  `redirects.check`, and the answer shows above the table (`AddressTrace.tsx`): how it ends, then each step with the redirect that sends a visitor on.
  Two redirects or more on the way to a page, from one a person made, get a hint that it could lead straight there. Where
  nothing answers, **Create redirect** opens the form with the address filled in, unless one from there waits to be published: then that
  one is offered. An address that ends at a live 410 (gone) redirect isn't offered one. A step that answers because the address
  differs only in letter case says so (`origin: letterCase`), in the admin's language, and has no entry to open when it leads
  to a page.
- **New redirect** opens a form at the top of the table (`RedirectForm.tsx`): the address, where it leads (a typed address, or a page from the entry
  picker), and the type; the locale too on a site with a host per locale. A type of 410 (gone) asks for no target and sends none. A full URL may be pasted as the address: the core says whether it is the
  site's, and in which locale (`redirects.check`). It is an ordinary entry, drafted where the tab's edits go
  (`createRedirect.ts`, shared with Statistics' Create redirect). The core's refusal shows in the form with what was typed kept, and its warnings when it is made.
- **Filters** are in the address, with the search: all, added by people, from moved pages, a status, deleted, and Edited by me. Links to the plain list's
  filters work as before. The list is by address: unlike the other lists it isn't sorted by title or last edit.
- The view is one site's: under All sites the redirect type isn't offered, as before.

What an address does, what may be made and what may be published are the core's answers; the view has no rule about redirects.
`test/redirects.test.tsx` holds it, on `testing/redirectFixtures.ts`, which the stories and the demonstration's `redirects` scene share;
`E2E_ONLY=redirects` runs its browser flow (screenshots in `artifacts/admin-shots/redirects/`).

## Assets

- **The library:** a grid of asset entries, filtered by asset type and media type and searched by title and alt text
  (`entries.find`), with thumbnails of unpublished assets read through the Authoring API (`uploads.file`).
- **Upload** by dragging files in, several at once (`uploads.create`, then an asset entry per file, in the current
  layer), with progress, and the kind's limits as the core reports them.
- **Editing an asset** is its entry form, with the image and a **focal point picker** for the blob's `focalPoint`.
- **Where used** lists the entries that use it (`entries.whereUsed`).
- Cropping per preset and folders come later.

*As built (M14-B)*: **Assets** is **Media** under Also on the site in the panel (`/admin/assets`, `pages/assets/`, loaded when first
opened; the bundle's own files moved to `/admin/static/` so the address is the library's).

- **The library** reads `entries.find` over the model's asset types in the tab's layer, newest edit first, 48 a page
  with "Show more" on the cursor, as a grid of cards (the thumbnail, the title or else the file's name, the media type,
  dimensions and size, the status, who edited last and when) or a table with the same columns. The filters (asset
  type when the model has more than one, media: images, video, audio or documents as `mediaType` `image/*`, `video/*`,
  `audio/*`, `application/*`; status; edited by me; deleted) and the search (`q`, the title, which is an image's alt
  text) live in the address (`?media=image&status=draft&q=lake&view=list`) and fold behind a Filters button on a phone.
  Deleted assets have Restore. Thumbnails are `uploads.file` at a width of the default transform policy (384 for the
  grid, 256 in tables and the picker, 1080 for the form's preview), read as data URLs (the CSP's `img-src 'self'
  data:`), for published and unpublished assets alike, and cropped around the focal point (`object-position` from CSS
  variables the page sets through the DOM); a file that isn't an image shows its kind's icon and its extension. A
  draft's thumbnail is cached per file for the page's life.
- **Uploads** come from Upload files or from files dropped anywhere on the library (a drop target shows while files
  are dragged over it; a drag without files is ignored). Up to three upload at once, each listed with its name, size
  and a `<progress>` (XMLHttpRequest, the one browser API that reports an upload's progress), then the asset entry is
  made where the tab's edits go (`entries.create` in the shared draft or the working changeset, the site's locale for a
  localized type), of the first candidate type whose `assetKind` matches the file's media type, else a `file` type, else
  the first; with an asset type filter set, that type. A refusal (`uploadTooLarge`, `imageTooLarge`, `badUpload`,
  `notSupported`, or the entry's) shows on its file with the core's detail and hint; the rest go on. A live region
  announces the start, each file done and each refusal. Nothing in the admin decides what is allowed.
  *M14-B2*: each file waiting or uploading has Cancel, and the list Cancel all; a cancelled upload's request is aborted
  and no asset entry is made for it, even when the host answers after (the entry is made only once the upload answers,
  and never for a cancelled file; a blob the host stored first is left unreferenced, and the blob sweep removes it).
  Making the entry, once started, isn't cancelled. Leaving the library while files upload asks first (Stay until they
  finish, or Cancel them and leave; the browser's own prompt on unload); changing the filters or the view doesn't ask.
  A queue that goes away (the picker closed) cancels what it still runs.
  An asset type with `[AllowedIn]` can't be shared, so its upload names a site, by the rule creating uses
  (`uploadTarget` over `creationTarget`, `model/create.ts`): from a reference field on an entry of a site, that site;
  else the type's only possible site, else the site the switcher is on when it is one of them, else the admin asks.
  The library and the picker ask once for all the files that could go to the same sites (**Site** and **Add _n_
  files**, above the list), and an upload in an asset field asks under the field, naming the file. A file that waits
  for its answer can be cancelled. A field's question belongs to the value the field had when it asked: choosing
  another, **Remove**, undo or someone else's save drops the waiting file, and a field open over the full screen asks
  before closing would lose it. A type that may be shared is made as before: without a site, except from a reference field on an
  entry of a site, whose uploads are that site's. Among asset types of the file's kind, one allowed in the place's
  site comes first. Where the type isn't offered at all (not allowed in the entry's site, or required on a shared
  entry), the core's refusal shows.
- **An asset's form** shows the file large: an image (not SVG) as the focal point picker, other files as their
  thumbnail, with the name, media type, dimensions and size, and Replace. **The focal point picker**
  (`editor/FocalPoint.tsx`) is the image with a marker and a crosshair at the point: a click or a drag moves it (only the
  marker moves while dragging; the value is written when the pointer lets go), and the marker is a `slider` for the
  keyboard (arrows by 1 %, Shift by 10 %, Home to the centre; its value text says both coordinates), with Clear. The
  point is written through the form like any edit: the blob field's value `{ sha256, name, focalPoint: { x, y } }`
  (rounded to thousandths), whose facts (media type, size, dimensions) the host fills in again; until it answers the
  form keeps showing the facts it last read for that file.
- **Where used** (`editor/WhereUsed.tsx`) is a panel beside an asset's form (the side column, or the Details tab with a
  preview): `entries.whereUsed` with the form's changeset, 20 references a page with "Show more", each referring entry
  once (its title, type, status, address and the fields it uses the asset in, by their labels; its row in the form's
  locale, chosen as for the preview's pages, else the invariant one, else the first, the fields from every row), linked to its form in the same layer.
  An entry's rows can span pages, so the row shown for it can change when "Show more" loads its row in the form's
  locale. The core decides what the layer sees ([06](06-api.md#where-used)); since M14-B2 it finds an asset
  made in the changeset the form works in.
- **The asset picker** (an `asset` field's Choose from the library…) is a grid of thumbnails with each asset's title
  and status, Upload… (the same queue: one file picked once its asset is made, several listed with Choose each) and no
  Create new.
- *M14-B2*: an asset without a title goes by its file's name in every surface (the core's title,
  [03](03-content-model.md#system-fields)): Home, the form's header, the palette, where used, `entries.find`,
  `entries.search` and the tree. The form labels an asset's file field **File** (**Fil**) when the model gives it no
  label. The navigation and the page agree on the section's name: **Assets** (**Filer**). At phone width a card's title
  takes two lines before it is cut. Action dialogs on a page say "this page" ("Delete this page?").
- *Design choices not in the spec*: the library is a page of its own rather than a dialog; a card has no actions but
  opening (and Restore when deleted); the library's search is the title only (`entries.find`'s `q`, which is the alt
  text for the sample's images), not full text; uploads go to the site's current locale for a localized asset type.

*As built (M16-D)*: the library, its uploads, an asset's form and the picker in the Enamel look: the grid's tiles and
the table sit in one hairline panel, the picker's grid matches the library's. An asset's form stays in the centred
column ([Layout](#layout)), so the focal point picker takes the column's width (up to 780 px) and where used is on the
Details tab. Stories: `AssetLibrary.stories.tsx`, `uploads.stories.tsx`, `components/assets.stories.tsx` and the
editor's *An image* stories, on `assetHost` (`testing/fixtures.ts`: six assets with drawn thumbnails, an image's
versions, leases and where used).

## Changesets

- **The list:** every changeset the actor can see, filtered by state, kind (named, agent, migration, sync), owner and
  author, with "waiting for my review" computed by the core (`changesets.list`). The core also filters by the site a
  changeset touches (`site`) and names each changeset's sites (`sites`, on the list's items and `changesets.get`), so the
  list can follow the site switcher and a changeset show the sites it spans; shared entries belong to no site. A
  changeset whose entries are all in sites the actor doesn't read is left out by the core before paging, and a link to
  it or to an unknown id shows the normal not-found page on the changeset and compare routes; Home, the list and the
  working-in switch read the same lists, and the switch leaves a changeset it can't read for the shared draft.
- **Create** with a title and description, and **work in** one (the working-in switch).
- **A changeset's page** is the review page (its diff, validation, review state and history, authors, the approve and
  reject flow with step-up, as built in M8-C; [09](09-security.md#approvals)), plus its entries with add and remove
  (`changesets.addEntry`, `removeEntry`), open conflicts, a preview link, and the actions the actor may take: request
  review, schedule (a date and time in a named time zone, shown in the browser's zone too) and unschedule, publish
  (dry run, then confirm) and abandon.
- `/admin/schema/plans/{hash}` stays the schema plan approval page.

*As built (M15-A)*: the list has **New changeset…** (`changesets.create`), which works in the new changeset and opens its
page; the working-in switch's **New changeset…** works in it where the person is. A changeset's page
(`pages/ChangesetReview.tsx` with `pages/changeset/`) keeps M8-C's review and adds:

- **The changeset panel** (`ChangesetActions.tsx`), offering what the state and `access.mine` allow
  (`model/review.ts`'s `changesetOffers`; hints only): **Publish…**, **Request review** (open; an optional comment),
  **Schedule…** and **Unschedule** (scheduled or failed), **Work in this changeset**, **Edit title and description**
  (`changesets.update` with the version read; with a limited grant it is offered only where the core's `mayRename`
  says the actor may change it, else according to `access.mine`) and **Abandon…** (its dry run, then a danger
  confirmation; the tab leaves the changeset if it worked in it). A scheduled changeset shows when it publishes, in the browser's zone.
- **Publishing** (`PublishChangeset.tsx`) reads the changeset, runs `changesets.publish` as a dry run with that
  `contentHash`, lists each entry it publishes with its type, languages, addresses and a deletion or unpublish, says
  when it is approved as it is, and publishes with the dry run's confirm token and the same hash. `approvalRequired` and
  `approvalStale` are a notice saying plainly that it needs approval, with **Request review** when it is open (or that
  it waits for review); other refusals list their errors as the editor's do.
- **Scheduling** asks for a date (its weekday beside it), a time and a time zone (a native select of the browser's IANA zones, the browser's own
  first chosen and marked), shows the instant in that zone and, when it differs, in the browser's, and runs
  `changesets.schedule` as a dry run whenever the time settles (with the content hash): its refusals
  (`GuardScheduledAsync`'s among them) show in the dialog, and Schedule sends that exact instant with the dry run's
  token. `zones.ts` turns a wall-clock time in a zone into an instant with `Intl` only: a time a clock change skips moves
  forward by the gap; one that happens twice is the first. A time past what the person's roles from an identity provider last (the
  `providerRolesLapse` warning) gets a notice to sign in through it again shortly before (or, `providerRemoved`, to have someone else schedule it); it stops nothing.
- **Its entries** (`ChangesetEntries.tsx`, from `changesets.get`): each with its type, New or its structural changes,
  the fields each part changes by their labels, and its conflicts linked to the editor in that locale and changeset; a
  notice above the page counts the open conflicts. **Add an entry…** searches the shared view (`entries.search`, else the
  latest edited) and, once one is chosen, asks how it comes in by its status: a copy of the shared draft (the default),
  moving the shared draft in, or what is published. **Remove** runs `changesets.removeEntry`'s dry run, then removes (an
  entry created in the changeset goes entirely). When the core refuses because pages created in the changeset are under
  it (`draftedChildren`), the dialog says so and lists them by their titles in the changeset, each linked to the editor
  and with **Remove … first**, which turns the dialog to that page.
  *Since the M24 review*: the entries and what publishing them changes are one list under **Entries** (they were two, an
  Entries card above the changes): a card per entry, in the changeset's order, with its title (to the editor in the
  changeset), type, New or its structural changes, **Compare** (M24), the **Reviewed** tick the compare route keeps in this
  browser (named for its entry), **Remove**, the line of the fields it changes per language with its conflicts linked to the
  editor, the pictures of its page, and its field changes in full (`EntryChanges.tsx`, read with `changesets.diff` as its
  pages arrive; "Reading its changes…" until its page is in, "No field changes." when the diff doesn't list it). An entry the
  diff lists before `changesets.get` does gets a card from the diff alone. The count, the diff's progress and Add an entry
  head the list. A published changeset's list (**Entries it published**) has the **Checked** tick on each entry too.
- The page reads `changesets.get` every 30 seconds and when the tab comes back into view; its state and review badges
  come from it, and when its content hash changes the diff and validation are read again, so an approval dropped by a
  later edit (an agent's, say) shows without a reload (and the last decision's "Approved" message goes); Home's cards
  and the banner follow through the shared query keys.

*As built (M11-B)*: the list and the review pages moved into the shell, in both languages. The list's filters are
"show" (all, waiting for my review, mine, ones I wrote to), the state (default: every state) and the kind, kept in the
URL's query (`/admin/changesets?show=mine&state=open`, which Home's links use), and pages of 50 with "Show more". The
review page puts the decision and validation beside the changes on wide screens and above them on a phone; field labels
in the diff follow the UI language. Approve shows only when `access.mine` says the actor may approve (`approve`, and
`changesets.approve` among its operations) and Reject only with `changesets.reject`; the rest of the page's logic is
M8-C's. Questions before something that can't be undone (rejecting aside, revoking a connection, removing a passkey) are
modal alert dialogs (React Aria), not the browser's `confirm`.

*As built (M11-C)*: people are named by their display name everywhere the admin names an actor (a changeset's owner
and authors, review steps, Home's rows): the user's name, else a service's client, else the id; a user granted in
configuration without a user row shows as their email. *M13-A*: well-known actors are named from the admin's
catalog (the local developer "Local developer"/"Lokal utvikler"; the system and the scheduled publisher "Aronia"). An agent's changeset has no title of its own: the admin names
it in the UI language from its owner and client ("Claude's changes for Kari Nordmann", "Endringer fra Claude for Kari
Nordmann"; a service's own changeset is "Importer's changes"), as the CLI and MCP do in English. An author whose writes
came through an agent client is marked "(through an agent)" only when it is a person: a service with an agent token is
the agent itself and is named as it is (M11-C2; `changeset_authors.agent` stays true for it, as approvals' agent rules
need). Below 760 px the
list's filters fold behind a "Filters" button (`aria-expanded`, `aria-controls`) that shows how many are active. In the
review page's diff a field the model gives no label is labelled from the catalog when it is a built-in (`slug`: "Slug",
"Adressenavn"), else from its key made readable (`publishedAt` → "Published at"); paths inside a value
(`items[2].heading`) stay as they are.

*As built (M15-B)*: the changeset panel disables **Publish…** while publishing would surely be refused, and says why
beside it (`aria-describedby`). For a changeset in review that isn't approved as it is, the panel runs `changesets.publish`
as a dry run once per content hash. When that dry run answers `approvalRequired` ("waits for a person's approval") or
`approvalStale` ("it changed after it was approved"), the button is disabled; any other answer leaves Publish… to its
dialog. The publish, schedule and abandon dialogs run their dry run again on their own when a confirm comes back out of
date (`api.ts`' `dryRunOutdated`), with a notice. The content hash shows as "Content fingerprint", a disclosure that
explains what it is for, shows the hash shortened and copies it whole (`HashDetails`, `components/ui.tsx`). "It changed
since you opened it" says what happened in words, and the two fingerprints are behind the same disclosure. The Entries
card gives one line per entry: the fields it changes (or a count above three) and the languages they are in, plus its
conflicts linked. The diff below no longer shows parts with no field changes and no conflict. A file in a diff (a blob
value: name, size, width, height, length, type, focal point) is listed with labels in the UI language. Its size uses
`sizeText` and its fingerprint shows the first eight characters, with the whole one in the tooltip. The schedule dialog
names each zone by its place and its offset on the chosen day ("Oslo (GMT+1)", "Buenos Aires (GMT-3)", through `Intl`'s
`shortOffset`), sorted by place, with the IANA name kept as the option's value.

*As built (M16-D)*: a changeset's page in the Enamel look. Its entries are hairline sections with the title in ink and
the type as a quiet label; a changed field's before and after are one bordered box split by a hairline (stacked, split
by a top hairline, on a phone); a new entry no longer repeats "Created" among its changes; an instant in a diff reads as
a localized date and time (`<time datetime>`). The list's table has sentence-case headers on the surface colour and the
quiet row hover; on a phone its rows are one panel with hairlines between them, not separate cards. The schema plan
page shows its steps the same way. Stories for every state (`ChangesetReview.stories.tsx`: in review, open with a
conflict, approved, changed after approval, rejected, an agent's, scheduled, published, with problems, read-only,
loading, not found, a phone), the panel and its Schedule, Abandon, Edit and Request review dialogs
(`changeset/ChangesetActions.stories.tsx`), Publish and its problems, the list and the schema plan, on `changesetHost`
and `schemaHost`.

### Comparing on the pages (M24)

The route for an open changeset is built (M24-A2), and a published changeset's (M24-B: the version overlay and `changesets.compare` in
M24-B1, the admin's side in M24-B2); the pictures, the inline diffs and Home's panel came
with M24-C, which finished M24. A changeset's
page shows its changes field by field; a reviewer of someone else's work, often an agent's, also wants to see the pages they
change, as they were and as they will be. The author checking their own work before publishing uses the same page.

- **The compare route**, `/admin/changesets/{id}/compare`, full screen: three **views**, picked in the bar and kept in the
  address as `view=` (`text`, `both`, `pages`): **Text** (the field changes as the page's one scrolling column), **Text and
  page** (the diff beside one frame, with a Before/After toggle; F toggles it too) and **Pages** (two preview frames side by
  side, **Before** and **After**, at the same width — Desktop or Phone, a switch in the bar). With no `view` an entry that only
  changed text and rich text without embedded components opens on Text and page where there is room (else Text), and anything
  else (images, assets, references, components, component lists, structural changes, created or removed entries) on Pages; a
  chosen view stays while the person moves between entries. Phones offer Text and Pages only. In Pages the frames scroll
  together, anchored on the changed regions rather than on pixels, since the two pages differ in length: the frame the person
  scrolls leads, the other follows at once. The selected entry's changed fields' regions are outlined in both, solid and in the
  changeset colour after, dashed and amber before, with its label, wherever the entry renders on the page (an author card on an
  article too); inside a rich-text field each changed block (or table row) is outlined on its own, the current change stronger,
  and each side gets only what it has (a one-sided block is not borrowed onto the other side, where it would outline an
  unchanged equal block; a changed component is outlined by its own address). A block not found falls back to its field's
  region as an outline only, never filled.
- **Change by change**: previous and next walk an entry's changes in reading order (each changed field, and inside rich text
  each changed block, component, table row or paired list (a paired list counts as one change, not one per item); `k` and
  `j`, not while typing, with modifiers or while any dialog or menu is open) with "Change 2 of 5", continuing into the neighbouring entry. The text views scroll the diff to the
  change and mark it, and scrolling the diff updates the change and moves the page; in Pages the frames go to it and the drawer
  scrolls to it. **Reviewed, next entry** (**Checked, next entry** for a published changeset; when every entry is ticked it is
  `aria-disabled`, still focusable and inert, and names that every entry is reviewed or checked through `aria-describedby`)
  ticks the entry and goes to the next unticked one; Approve remains the distinct decision in the bar.
- **Flip mode** in Pages: below about 1100 px there is room for one frame, with a Before/After toggle (the F key toggles it
  too); the other frame stays loaded under it.
- **The rail**, on the left: the changeset's entries, each its title (its type for assistive technology, and shown where
  titles collide), badges only for what stands out (new, taken down, moved, changed again since), a **Reviewed** tick and a
  bar showing how many are ticked. For the selected entry: its own address, and one collapsed disclosure "Used on N other
  pages" (`aria-expanded`; opened by itself when the page shown is one of those, or the entry has no page of its own) whose
  items lead with the page's title and its path second, with "used by N entries without a page" inside it. `entries.whereUsed`
  in the changeset or as published finds the pages one step out; an author shows on the articles that name them. Picking a
  page loads it in both frames.
- **The field changes** of the selected entry, as the changeset page shows them (rich text diffed inline by word, tables by
  row and then by word in each cell, small changed lists by item, marks and link targets compared and named in words, images
  as thumbnails; M24-C): the scrolling column in the text views, or a drawer below the frames in Pages.
- **Approve** and **Reject** in the top bar for a changeset in review, with the changeset page's flow (a comment, step-up), as
  `access.mine` allows.
- **Ways in**: **Compare on pages** on a changeset's page and in each entry's diff; small before and after pictures per entry on
  the changeset page (still pictures of the page, a few loaded at once), and **Recently published** on Home (the latest published
  changesets, each with Compare).
- **What before and after are.** For an open changeset, before is what is published now (a published-only preview token) and
  after is the changeset's preview stack. For a published changeset both sides are a
  [version overlay](03-content-model.md#preview) on today's site: the changeset's entries at the versions it published, or at the
  versions those replaced. An entry published again since says so ("changed again since, by …, at …") and still shows the
  changeset's version; a page it moved opens at today's address on both sides with a note naming the old address; a page it
  created shows a placeholder before, one it unpublished or deleted a placeholder after; an entry whose replaced version this
  database doesn't have shows as published before, with a note. An abandoned changeset, and a direct publish outside a
  changeset, have no compare.
- **What the bar says it doesn't show.** Visibility is today's on both sides, so a visibility change isn't undone before; the frames
  read as any preview does, so members-only content shows; a reference shown only through its title (a byline) isn't outlined.
- **Reviewed ticks are kept in the browser** (`localStorage`, per person and changeset, `aronia:reviewed:{user}:{changeset}`),
  each bound to the entry's fingerprint (its parts' revisions in an open changeset, its after versions in a published one), so an
  edit clears that entry's tick and no other. They are the reviewer's own notes on where they are, not a decision: an approval stays
  the only decision the host stores, and storing ticks would make a second, weaker one that others could mistake for review.
  Signing out forgets them, as it does the recent entries.
- **Older sites.** The frames need the preview overlay's `compare` feature ([07](07-frontend.md#comparing-two-frames-m24)). A
  site on an older package keeps one slot state per tab, so two of its frames would read one session: it is shown one side at a
  time (the side shown loaded alone, with the selected entry highlighted), with a note that its Aronia packages should be updated.

**As built (M24-A2).** `pages/compare/ComparePage.tsx`, loaded when first opened and drawn without the admin's frame, as the full
screen is. Its address is its state: `?entry=&site=&path=&locale=&device=&view=` (`search.ts`), so a reload and a shared link
land on the same comparison; `resume` is the step-up page's way back to it. Without `device` the frames are drawn at a phone's
width on a phone's screen (below 760 px) and at Desktop's elsewhere; choosing either writes it. `view` is one of `text`,
`both` or `pages` (unknown values are ignored); without it the selected entry's changes decide the default, and a diff still
loading decides nothing yet, so the view never flashes between defaults. Changing view keeps a frame that stays shown (Pages
and Text and page share their frames; switching view doesn't reload them). An entry without any page shows its text alone.

- **The frames** are the full screen's (`usePreviewFrame`, `PreviewStage`, `useDeviceFit`), one `PreviewChannel` each. Before
  reads with a published-only token and After with the changeset's (`usePreviewToken` keys tokens by kind), each on the tab's slot
  with a letter after it (`a`, `b`), so the two frames of one site keep their own sessions. Until a frame of the site said its
  overlay compares (`aronia:ready` naming `compare`; `editor/preview/support.ts` keeps what any frame of the site said for the
  page's life), only Before loads (After where Before has no page), and After waits; an overlay that doesn't compare (an older
  package, which keeps one slot state per tab, so two frames would read one slot) is shown in flip mode, the side shown loaded
  alone, with a note that the site's Aronia packages should be updated to see the sides side by side. Desktop draws them at 1024 px
  (`COMPARE_DESKTOP_PIXELS`, narrower than the editor's 1280, so two frames side by side are scaled less and their text stays
  legible) and Phone at 390, scaled to fit. A side where the page doesn't exist shows a placeholder: a page the changeset creates has no Before, one
  it deletes or unpublishes no After. A page the changeset moves opens at each side's own address.
- **Outlines and scrolling** go only to an overlay that names `compare`, and the changed blocks only to one that also names
  `blocks` (an additive feature; an older overlay keeps the field's region outline and entry reveal): only the selected entry
  is outlined (with the paths the diff says changed, the whole entry for a structural change), solid in After and dashed in
  Before, each side labelling it with its type and its own title (After the changeset's, Before the one it has outside the
  changeset, as the review page reads references; one the changeset creates by its type alone); **Outline changes** turns them
  off. A changed rich-text block, list or table row is found by a fingerprint of its text (without stega marks, whitespace
  collapsed, at most 64 characters) and its occurrence inside the field's region, outlined faintly, the current change
  stronger; a block not found falls back to its field's region as an outline only, and a block on one side only scrolls the
  other side to the nearest kept block before it and marks nothing there. Each side is sent only the blocks it has, and the
  current block's index per side; past 64 blocks the admin sends a window around the current one. A changed rich-text
  component (no stored text to fingerprint) is outlined by its own address (`body[k:q]`), with `currentPath` when it is the
  current change, even beside other changed blocks in the field; an older overlay (without `blocks`) keeps the field's whole
  region outline. A frame's `aronia:scroll` goes to the other as `aronia:scrollTo` (`scroll.ts`) while
  **Scroll together** is on: the overlay keeps the content both pages share at the same height, holding while the other frame
  is in content only it has. `aronia:scrollTo` names the entry (with a field `path` or a changed `block` when the admin is
  walking changes), else anchors and ratio, and brings that region into view. Picking an entry or a page in the rail (and the
  first page) brings the current change into view in both frames, once each frame shows the page asked for (an author's card
  far down an article, say); the outline's boxes are placed again on the page's own scrolling too (once per animation frame,
  re-measuring the regions already found), so an outline in a sticky or fixed element follows it. While a newly picked entry's
  pages are read, the frames keep the page they show and only the rail (on a phone, the selects) says it is loading (#458): an
  entry whose own page is the one showing never loads it again. What the person does meanwhile counts for the entry picked,
  on the page the frames show. A frame whose overlay doesn't compare gets `aronia:highlight` of the selected entry (and, as
  above, the sides show one at a time). A page the person goes to inside a frame is shown in both, and a region of another of
  the changeset's entries clicked there selects it.
- **Flip mode** below 1100 px, or chosen beside **Side by side**: one frame in the place of both, with **Live now** and **With this
  changeset** (F toggles them, not while typing). The other frame stays loaded under it and scrolls along, so flipping keeps the
  place.
- **On a phone's screen** (below 760 px) the rail is two selects above the frames (`ComparePicker`): the entry, the reviewed ones
  said so, and the page, with *Reviewed n of m* under them; the ticks are the drawer's there.
- **The rail** lists `changesets.get`'s entries by their title (their type is in the button's accessible name, and shown
  where two entries share a title), with badges only for what stands out (New entry, Taken down, Moved, Changed again since),
  and a **Reviewed** tick each, with *Reviewed n of m* and a bar. The ticks are
  `reviewed.ts`'s: `aronia:reviewed:{user}:{changeset}` in `localStorage`, each bound to the entry's fingerprint (its parts'
  locales and revisions and its structural changes), so an edit clears that entry's tick only; storage that throws keeps them for
  the page's life; signing out forgets them. For the selected entry the rail lists its own page (`entryPlaces`: its published
  address, not read for an entry the changeset creates, and its address in the changeset, or its place's in the changeset's tree)
  and one collapsed disclosure of the pages that use it one step out
  (`entries.whereUsed` in the changeset, the first 50, each entry once with an address; its items lead with the page's title
  and show its path second), with "used by N entries without a page" inside it.
- **The drawer** (Pages only; the text views show the same `EntryChanges` as their scrolling column) is the changeset page's
  `EntryChanges` for the selected entry, from the same `changesets.diff` pages (`useChangesetDiff`), with the entry's Reviewed
  tick and the current change marked. Open, it is a third of the screen high whatever the entry's changes (they scroll inside
  it), so the frames keep their size from entry to entry; it starts folded on a screen under 900 px high, and the tab remembers
  it open or folded (`sessionStorage`). A skip button before the frames (shown when focused) goes to its toggle, since the
  frames hold the site's own tab stops. A side toggle shows in flip mode and in Text and page. **The toolbar** is one row at
  1280 px and wider, in English and Norwegian, in this order: previous / "Change n of m" / next; the views (hidden for an entry
  without a page); Side by side or Flip, or the Before/After toggle; then, pushed right, a **Display** menu (Desktop/Phone,
  Outline changes, Scroll together) and **Reviewed, next entry** / **Checked, next entry**, marked `aria-disabled` and
  explained through `aria-describedby` when every entry is ticked (still focusable and inert). Key hints live in the buttons' tooltips and `aria-keyshortcuts` (not text in the bar, and left out on
  touch); `F` flips, `K`/`J` walk changes, and none acts while a dialog or menu is open. On a phone the bar, picker and
  toolbar are compact and their controls wrap or shrink without sideways scrolling in English and Norwegian (the back link
  is its arrow for sighted readers, the picker's labels are for assistive technology).
  In the text view every field has padding, so the current change's ring clears its label and text without a shift; a current
  table row is outlined, never filled, so its removed/added colours stay. Each story and test covers the views and the change
  walk.
- **Approve…** and **Reject…** open a dialog each over the comparison, with the changeset page's flow (`useChangesetDecision` in
  `changeset/decision.ts`, which both pages share): the hash the person opened is the one Approve sends, a change since asks them
  to confirm first, and step-up comes back to the compare route with only a nonce in the address.
- **Ways in**: **Compare on pages** in the changeset page's header beside Preview, and **Compare** on each entry in its changes,
  opening at that entry; both only for a changeset that is open, in review, approved, scheduled or failed, and only where a site
  has a preview address and `access.mine` allows `preview.createToken`. A published changeset's are as built in M24-B2, below.
- Stories: `ComparePage.stories.tsx` (in review, a new page, a moved page, Text and page, Text, a phone's width, on a phone,
  flipped, an open changeset, a published one, no preview), `CompareRail.stories.tsx` (with the phone's selects) and
  `CompareDrawer.stories.tsx`, on `compareHost` (`testing/fixtures.ts`). Tests: `test/compare.test.tsx`,
  `test/compare-552.test.tsx` (views, defaults, change stepping and blocks) and `test/changes.test.ts` (the pure reading-order
  change list and default view). The admin demonstration answers a published-only token with the published article, so its
  changeset's **Compare on pages** works there too. `E2E_ONLY=m24` in `e2e-admin.sh` is its browser proof: the route opens
  on the text when only text changed, stepping changes moves the diff and the page, a sticky element's outline follows it as
  the page scrolls, the rail's disclosure folds, and on an article that After makes longer in the middle, wheels over either
  frame in Pages keep the heading or paragraph both pages share at the leading frame's reference line within a few pixels in
  the other; picking its author brings the author's card into view in both; on a phone, the selects, Phone by default, and the
  frame near the top.

**As built (M24-B2).** A published changeset's compare is the same route and components, reading `changesets.compare` instead of
`changesets.get` (`pages/compare/published.ts`'s `useChangesetComparison`, every page of it before anything is drawn).

- **The sides** are named **Before this changeset** and **Published version**. Each frame reads with a `preview.createToken` of
  `versions: {changeset, side}` (`usePreviewToken`'s kinds `before` and `after`). The frames can't say why a read failed, so a
  versions frame that isn't ready three seconds after it was asked for a page probes its token through the Query API's `resolve`
  (`AppServices.checkPreview`, `previewCheckerFor` in `api.ts`): on `previewOutdated` (a schema plan applied since the token was
  made) it makes a new token once, silently, and only when the next probe says the same does the frame say so (`compare.outdated`).
- **The bar** says when and by whom it was published (`publishedAt`, `publishedBy`) where Approve and Reject would be.
- **The rail** shows each entry's title and only the notes that stand out as badges: **New entry**, **Taken down**, **Moved**,
  **Changed again since**. Its ticks read **Checked**, keyed to the parts' after versions
  (`publishedFingerprint`). While a published entry's diff is still pending it is treated as unknown, so the previous view
  stays rather than flashing Pages. Under the bar, `CompareNotes.tsx` says what the selected entry's notes mean: who published
  it again and when, that Before shows today's published version where the replaced one is missing, and the old address of a
  page it moved.
- **Places** come from `changesets.compare`'s pages (`publishedPlace`): a page it created has a placeholder before, one it took down
  a placeholder after and opens at its last address; the pages that use an entry are `entries.whereUsed` of the published content.
- **The drawer** shows `entries.diff` per part between the before and after versions it published (`usePublishedDiff`; from `none`
  for a part it created), with its structural change (a delete, unpublish or move) added as the changeset page shows one.
- **The changeset's page** for a published changeset lists `changesets.compare`'s entries under **Entries it published**, in place of
  its entries and what publishing it changes (`published-entries`): the title, type and
  kind, a **Changed again since** badge with who and when, the address with the old one for a move, and **Compare** at that entry;
  **Compare on pages** sits in the header. Every entry's card, open or published, carries the same Reviewed / Checked tick as
  the compare route (the same `reviewed.ts` storage and fingerprints, so a tick on one page shows on the other) and folds its
  body when ticked, with a Show changes button to unfold it without unticking; anything needing attention (a conflict link,
  problems, warnings, the changed-again note) stays visible outside the fold.
- Stories: `ComparePage.stories.tsx`'s `Published` (and a created, an unpublished, a moved entry and a missing before),
  `CompareRail.stories.tsx`'s `Published` and on a phone, `CompareDrawer.stories.tsx`'s `Published` and `Notes`, and
  `ChangesetReview.stories.tsx`'s `Published`, on `publishedCompareHost` (`testing/fixtures.ts`). Tests:
  `test/compare-published.test.tsx` (tokens, labels, placeholders, notes, the drawer's diffs, Checked, the outdated retry) and
  `test/demo-published.test.ts`: the demonstration records what each publish replaced and answers `changesets.compare` and versions
  tokens from it. `E2E_ONLY=m24` goes on with a changeset `plans.apply` publishes (a changed article and author, a created and an
  unpublished article) and the article published again since: its page's list, both frames at their versions, outlines, the note,
  the placeholders, Checked, and Norwegian in dark.

#### Where a link goes

A link's text can say anything, so whoever reviews or follows it is told where it goes. In rich text shown for review (a
changeset's cards and changes, the compare route's Text and Text-and-page views and its drawer, an entry's history, a conflict)
an external link's whole address follows its text in parentheses, and an internal link's entry by title and address, with its query
and anchor. Two entries can share a title, so the address is there even when the text is the title; an entry without an address,
or with one that another entry the changes link to has too (a path in two sites), has its id instead. An entry without a title is
"Untitled", one the reviewer can't read (not found, or refused) says so, and one whose read failed says that it couldn't be loaded, each with
the same address or id. The title and address are those the changeset under review gives the entry, so a page it creates is named like
any other; an entry that can't be read there is read outside it. The link's title is shown too, and that it opens in a new tab (`newTab`). The assistant's answers show an external link's host, as the browser reads it (`xn--` for other scripts). A
link that bold or other marks split says it once, and one whose text is its address (or, in an answer, its host) says nothing
more; in a diff that is asked of its text before and its text after, each on its own. Characters nobody sees are written percent-encoded, a host that isn't plain from its address (behind a user name, in
letters of another script) is named after it, and the note, its address and each title in it keep their own direction whatever the others hold. A link
field shows the same: an external one its address, an internal one its entry's title and type with the address or id after it, also
inside components and plain objects. (A link field has no title or new-tab choice of its own.)

In a diff, words are matched by their text, so a word whose marks changed stays in place and says what changed. A kept run
whose link was added, changed (its new-tab choice included) or removed names its old and new destination in words ("Link
changed from … to …", "Link added: …", "Link removed: …"), named as above, the old and the new address or entry both shown
for a changed link, right after the run it describes and once per link (a link with a bold word inside says it once, at
the end of its run); a kept run whose bold, italic or other formatting changed is marked and names which marks were added,
removed or had their settings changed ("Formatting changed: Bold added", "highlight changed"). Inserted and deleted words
keep their `<ins>`/`<del>` marks and show where their links go. When only a word of a link's text changed, the link's one
address stands beside the changed words. The address is shown wherever rich text is drawn for review: edited blocks, table
cells and paired list items; whole blocks, rows, cells and list items added, removed or unchanged; and a whole field's rich
text. A changed link target is a change in the change list.
*As built*: `model/links.ts` and `components/ReviewText.tsx`; `components/useTitles.ts` reads the entries; `links.test.tsx`, `diff.test.ts`, `field-diff.test.tsx`,
`reference-titles.test.tsx`.

**As built (M24-C).** The ways in and the better diffs.

- **Rich text inline** (`model/diff.ts`'s `diffRichText`, `components/FieldDiff.tsx`'s `RichTextDiff`): one column instead of two
  sides. Top-level blocks are matched whole (longest common subsequence over their canonical JSON); between two matched ones, each
  removed block is paired with the added block at the same place when both are text blocks (paragraph, heading, code) of one type and
  attributes and keep at least a third of their words, and is diffed word by word (words and runs of space, each with its text node's
  marks, matched by their text alone; a kept word's marks are compared too, so a word whose link was added, changed—its new-tab
  choice included—or removed stays in place and names its old and new destination in words (above), and one whose other formatting
  changed is marked and names which marks were added, removed or changed, "Formatting changed: Bold added", placed right after
  the run it describes and once per link, in paragraphs, table cells and paired list items alike; kept text takes the after side's
  marks and keeps its before marks for the note; mark sets are interned to numbers once per diff so comparing cells never
  re-serialises them; a line break is its own token), shown as `<ins>` and `<del>` in the block's own element (each announced by its `data-mark`, "inserted:" or "deleted:",
  out of sight; an inserted or deleted hard break shows a visible `↵` and names "line break" for assistive technology). Others are
  removed or added whole, and runs of unchanged blocks fold into "… N paragraphs unchanged" (a `<details>`). An unchanged run of
  fewer than three words between two edits is folded into the edits around it only when the edits around it include both a
  deletion and an insertion, and then appears on both sides (so the before and the after text can both be rebuilt; a run between two
  deletions or two insertions stays unchanged), so a diff doesn't become confetti. A removed and an added table of the same column
  count are paired and diffed by row (longest common subsequence on rows, then unpaired rows paired by similarity within a bounded
  word-comparison budget, then in place), then word by word in each cell; row and item words are counted once per gap and reused
  for similarity and diffing; unchanged rows fold into "N unchanged rows" (the header row always shown); a different column count
  or a limit hit falls back to whole tables. A removed and an added list of the same type and attributes with one-paragraph items,
  at most 40 items together, is paired item by item the same way (a changed item word-diffed inside its paragraph); otherwise lists
  and quotes stand whole. It stays linear-ish: the common start and end are matched first, and the rest is compared cell by cell
  only up to `DIFF_LIMITS` (250 000 cells per comparison, 2 000 000 for all of a field's word diffs and pairing together); equal
  keys are matched again without the mark tie-break when that would exceed the limit, and beyond it blocks are shown whole. A
  changed multi-line code block stays one code block (one `<pre><code>` without inline code chips per line), and newlines inside
  changed code show `↵` with the hidden "line break" words while keeping the newline. Whole removed blocks keep their background,
  bar and accessible "Removed" label without a strikethrough (deleted words in an edited block keep it). Tables use auto layout
  with a 9 rem minimum column width so words aren't broken, inside a keyboard-reachable scrolling box (`.diff-table-scroll`, a
  named region) that scrolls sideways instead of the page even at 320 px.
- **Files and images** in diffs (`FieldDiff.tsx`): a blob value shows a small thumbnail beside its facts; a reference to an asset (an
  `asset` field, or a reference to an asset type) shows its file's thumbnail with its title, file name and size, its entry read
  with `entries.get` in the changeset and the part's locale (`DiffReads`, given by the changeset page), else as published.
  Thumbnails come through `uploads.file` as data URLs (`AssetThumb`), so restricted and unpublished assets show as in the library.
- **Pictures of pages** (`pages/changeset/PagePictures.tsx`): each entry on a changeset's page that the person can compare gets its
  first page before and after (an open changeset's from `entryPlaces` once on screen, a published one's from `changesets.compare`;
  *since the M24 review*, an entry without a page of its own, an author or an image, gets the page `changesets.compare` names as
  showing it, `shownOn`, at the same address on both sides and labelled **Shown on:** with its title; the changeset's page reads
  `changesets.compare` for an open changeset too, for that alone),
  as frames loaded with `static=1` (no stream, no overlay; [07](07-frontend.md#comparing-two-frames-m24)) at the compare route's
  desktop width, scaled to 240 by 150 px (136 by 96 on a phone), on the tab's slot with `b` and `a` (the compare route's; the two
  are never on screen at once in a tab, so a tab uses three slots at most) and the same tokens as the compare route. Their links
  name the admin's origin, so a static frame says once that it is there; until a frame of the site said `compare`, only the
  first pair's first frame loads (`PictureBudget.probe`), and for an older overlay the pictures give way to a note above the
  list (`PicturesNote`). `PictureBudget` lets a pair load only while it is on screen (an IntersectionObserver) and only the first three on
  screen at once, in the page's order; the others are placeholders until scrolled to. A side without a page says so ("A new page",
  "Taken down", "No page here"); an entry without a page on either side shows nothing. The pair is one link to the compare route at
  its entry.
- **Home's Recently published** (`Home.tsx`'s `PublishedPanel`): `changesets.list` with `state: published`, newest published
  first, each with Compare, and View all to the list filtered to published; hidden without a site with a preview address or
  `preview.createToken`. With a site chosen in the switcher it lists the changesets that touch it, as Home's other panels do.
- **Loose ends**: a published changeset's compare labels Before's outlines with the title each entry had at the version it replaced
  (`entries.get` of `id@version`); a published changeset's page shows no Validation (nothing to say of a changeset that has
  published). Still as before: in a published compare only the selected entry's changed fields are outlined, the others whole,
  since their changes would take an `entries.diff` per part; the open compare keeps reading `changesets.get` and `changesets.diff`,
  which it needs for the decision anyway (`changesets.compare` would not remove that).
- Stories: `FieldDiff.stories.tsx`'s `RichTextEdits`, `Table` and `Image`, `PagePictures.stories.tsx`, `Home.stories.tsx`'s
  `RecentlyPublished`. Tests: `test/diff.test.ts` (pairing, marks, breaks, tables, short unchanged runs, the limits and
  adversarial sizes), `field-diff.test.tsx`,
  `review.test.tsx`, `page-pictures.test.tsx` (the budget, static links and slots), `compare-published.test.tsx` (Before's titles),
  `shell.test.tsx` (the Home panel). The admin demonstration has a `compare` scene (the journal's changeset, with its preview page
  outlining and scrolling along) and its screenshot. `E2E_ONLY=m24` goes on with an edit inside a paragraph diffed inline, the
  pictures loaded static with no request to the preview stream, a pair opening the compare route, Home's Recently published, and a
  published changeset's pictures without Validation.

**As built (with several sites).** Each page is compared on its own site, at that site's preview address (`sites.list`'s
`preview`, a locale's own with a host per locale; `usePreviewTemplates`), as the editor's pane previews
([the admin follows the chosen site](#the-admin-follows-the-chosen-site)).

- **The compare route** takes the site from the page in the rail (an entry's own page, or a page that uses it, each with its
  site; `changesets.compare`'s pages and `shownOn` carry it), so a changeset that touches two sites compares each page on its own
  site, and a shared entry's pages on each site that uses them. Each side keeps one `PreviewChannel` for the route's life, and the
  frame gives it the origin of its page's site. A page on a site without a preview address here shows *No preview for {site}* in
  place of the frames (`compare-no-preview`), with the key to set, and its field changes below; the route as a whole needs some site
  with a preview address.
- **Whether an overlay compares** is kept per site and preview address (`supportKey`), so one site on an older package doesn't
  put another's pages in flip mode.
- **The pictures** use the preview address of their page's site; a page on a site without one gets none.
- **The changeset's page** offers Compare on pages, and Preview, when the changeset touches a site with a preview address, and
  otherwise says which sites have none (`changeset-no-preview`).
- Tokens are a site's: Before's and After's are made for the page's site, so a frame of each site has its own.
- Story: `ComparePage.stories.tsx`'s `SiteWithoutPreview`. Tests: `compare.test.tsx`'s *with several sites* (a page on its
  site's address with that site's tokens; a site without one) and `page-pictures.test.tsx` (each pair at its site's address, none
  without one).

## People

For actors with `users.manage`: the user list (state, roles and their source, sign-in methods, last
sign-in), **Invite** (an email, roles, and the language of the invitation), set roles from the roles configuration
defines (`roles.list`; roles aren't edited here), disable, enable and delete (destructive, confirmed). Every rule (a
role needing every permission it grants, the target-permissions rule) stays the core's
([09](09-security.md#effective-rights)).

*As built (M15-B)*: `/admin/people` (`pages/People.tsx`, its own chunk). The section shows in the navigation and the
palette when `access.mine`'s `permissions` hold `users.manage` (since M15-B2: `users.list` needs it, so `roles.manage`
alone sets roles through the API and the CLI, not here). The page lists `users.list` 50 at a time
with Show more. It searches with `q` (the id, email or name, case-insensitive) and filters by state. Each row has the
person (a row header), the state, the roles with where each comes from ("from configuration", "from
login.example.com"; built-in roles by their names in the UI language), how they sign in ("2 passkeys, a password and
login.example.com"), and the last sign-in or, for someone invited, until when the invitation is open. A row's menu
offers what `access.mine`'s operations allow:

- **Set roles…**: the roles `roles.list` gives, with their permissions. A role held through configuration or an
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
for example `ownUser` ("You can't do that to yourself") when an administrator removes their own roles.manage. Since
M15-B2 the admin says what `ownUser` and `lastRoleManager` mean in its own words (en and nb, keyed by the reason), and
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
The round trip is shared with approving and destructive jobs (`src/stepUp.ts`), which act on the way back; People doesn't. For
all three, what is kept is the person's own (`src/model/intents.ts`): it names their user, so somebody else who signs in on the tab
gets nothing (no form filled in, nothing approved or run) and it is dropped, and signing out forgets it.

The core added for it:
- `users.list`'s `q` and `state`, and each invited user's `invitationExpiresAt`;
- `users.revokeInvitation`;
- `users.setRoles` refusing to take `roles.manage` (or `*`) away from the caller unless they keep it another way;
- `access.mine`'s `unsited`;
- since M15-B2, `users.setRoles`, `users.disable` and `users.delete` refusing (`refused`/`lastRoleManager`) to take
  `roles.manage` from the last who can give roles back (since M15-B3 a user who has signed in and holds it through
  stored roles, or one a configuration grant gives it to who isn't disabled; [09](09-security.md#effective-rights)),
  and the provider names above.

*As built (M16-D)*: the table takes the Enamel look (sentence-case headers, one panel); on a phone each person is a
row of that panel, separated by hairlines. Stories: the list, empty, a phone, and each dialog (invite, roles, disable,
enable, delete) with the core's refusal of changing one's own roles (`People.stories.tsx`, on `peopleHost`).

*As built (M21-B)*: grant limits ([09](09-security.md#grant-limits-m21)). A role held with limits shows them beside it
in the list ("Author in main, under Blog"; `users.list`'s `limits`, pages by title and types by label). **Set roles…**
keeps roles everywhere as checkboxes and lists the limited grants apart (`pages/Grants.tsx`, `LimitedGrants`): each
assigned one with Remove, those held through configuration or a provider without it, and a form to add one (a role,
then a site or every site, a page whose subtree it covers, content types, languages and own entries; every limit
optional, at least one set). **Invite…** has the same form. Saving sends `roles` and `grants`; the core decides what may
be given, and a grant wider than the caller's own comes back as its refusal in the dialog. Deviation: the page to limit
to is chosen from the first three levels of the site's tree (200 pages), not a search over the whole tree; a deeper
page is limited through the API or the CLI. Stories: `Grants.stories.tsx` (empty, with grants, adding, disabled, the
limits in words).

## Settings

The person's own **language** ([Languages](#languages)), **passkeys** and **connections** (as built in M8-C), and
sign-out. The pages move from `/admin/account/*` to `/admin/settings/*`.

*As built (M11-B)*: `/admin/settings` (General: the language, who is signed in and how, sign-out),
`/admin/settings/passkeys` and `/admin/settings/connections`; `/admin/account/*` is gone, without redirects
(`passkeys.*`' step-up return and the approval page's link point at the new paths). The language is a radio group:
"Browser default" (saved as null) and each shipped language by its own name. Choosing one saves it with
`users.setPreferences` and switches the page at once (the answer replaces the cached `access.mine`). For an actor
without a stored user (`preferences: null`) the group is disabled with a sentence saying why. The connections page
offers "Everyone's connections" only with `tokens.manage`.

*Removing a passkey* ends the browser sessions that were started, or last stepped up, with it, and its question says so ([09](09-security.md#identity)): that
other browsers are signed out and this one isn't, or, where this session was started with it (`current`), that it is signed out here too; the page
then goes to the sign-in. *Roles from an identity provider* (`access.mine`'s `providerRoles`): the connections page says until when they count for connections and personal
tokens. When they don't count in this session either (it was started with a passkey, say), a notice above the page says so on every page with the frame, and scrolls away with the page, with *Sign out to sign in
again* (`signInAgain`; the refusal of `access.mine` itself when the person has nothing else); for a provider that doesn't give those roles here any more it says to ask for a role given here; the full screen says it where a field can't be changed ([09](09-security.md#mapped-roles-and-connections)).

*As built (M16-D)*: Settings is at most 960 px wide; passkeys and connections are one hairline panel each (a passkey's
icon neutral, not tinted). Stories: General (the browser's language, no user, a phone), Passkeys (none, one, several)
and Connections (each kind, none), on `settingsHost`.

*Sites*: `/admin/settings/sites` shows each served site from `sites.list`, read only: its id, its name (the model's
label in the UI language), its locales (the default marked), how its addresses carry the locale, its origin, its
aliases, where the admin previews it (`preview`, per locale with a host per locale, or "None: neither a preview URL nor
an origin here" with a warning naming `Aronia:Sites:{site}:PreviewUrl`) and whether search engines may index it, headed
by its name ([The admin follows the chosen site](#the-admin-follows-the-chosen-site)). A note says these come from the host's configuration in this environment, not from
content ([ADR 0029](../adr/0029-site-host-names-in-configuration.md)), and where (`Aronia:Sites:{site}`); a site
without an origin gets a warning naming the key to set. A site with a host per locale shows each locale's origin and
aliases instead (`sites.list`'s `origins` and `localeAliases`), and a warning for each locale without an origin, naming
`Aronia:Sites:{site}:Locales:{locale}:Origin`. The slug field's prefix shows the host of the form's locale's origin.
Stories: two sites, a site without an origin, a host per locale, one site, a phone.

## System

Decided in M18's design, built in M18-C. A section of its own, not part of Settings (the person's own things and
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
- **Jobs**: each job's schedule, next run, last outcome and its runs (trigger, actor, input, result, error). "Run now"
  for a job without required input; "Run with input…" opens a JSON editor validated against the job's schema. A
  destructive job's run opens a dialog saying what it deletes and asks for a stepped-up session (as approvals do)
  before sending `allowDestructive: true`. When the database is restored the tab says that jobs are off on this copy
  until it is adopted.
- **Event handlers**: read only: what each listens to, its lag, parked events with their error and replay (one or all),
  and handlers no longer declared (forget). Skipping a blocked event takes the confirm token's dialog.

Later: a form generated from a job's input schema.

*As built (M18-C)*: `/admin/system` (its own chunk) goes to the first tab the actor holds; the panel's System entry
shows with any of the three permissions (`showsSystem` in `app.tsx`, from `access.mine`'s `permissions`), and a tab opened
by hand without its permission says so. Every check is the core's: the forms send what the person wrote and show what
the dry run answers.

- **Webhooks** (`/admin/system/webhooks`, `/admin/system/webhooks/{id}`): the list, then a webhook's page (its facts,
  its filters, its documents and as whom they are read, its warnings, Edit…, Send test, Delete…, Enable again, and the
  newest 50 deliveries, polled while one is waiting, each with Redeliver). The form (create and edit in one dialog) runs
  `webhooks.create` or `webhooks.update` as a dry run 400 ms after each change and shows the core's refusals under the
  field their pointer names (`/where`, `/select`, `/events`, `/url`, …), or as a notice when none does; a `where` that
  isn't a JSON object, or a header line without `Name: value`, is said before asking. To place them, the core's
  refusals of a delivery's `types`, `where` and `select` now carry a pointer to the field (they had only a detail). The
  event picker groups `events.types` by first word (entries with `draft.*`, changesets, schema, people and access, the
  rest under Other), offers each prefix's `*` pattern beside the types, and keeps patterns it doesn't list (from the
  API) as checked boxes. Module event types from `events.types` appear under Other with their labels, and a stored
  webhook whose module is no longer installed keeps its type's name as a checked box. Documents, `where` and `select` show only while every chosen pattern matches entry events
  alone (`onlyEntryEvents`, the same rule the core checks). Editing sends the lists as they are, header values only
  when written again (their names are listed), and `include: none` when documents are turned off. The secret shows
  once, after creating, in a dialog with Copy; closing it opens the new webhook's page.
- **Jobs** (`/admin/system/jobs`, `/admin/system/jobs/{name}`): the list (schedule or "When run", next run, the last
  run's state), and a job's page with its runs (state, trigger and who, input, result or error), polled every 2 s while
  one is queued or running. "Run now" opens one dialog for every job: a job with an input schema gets a JSON editor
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
  it once, if the nonce is this tab's, the same person's and under 15 minutes old (the approval page's pattern); the address loses the
  nonce at once. Signing out forgets it.
- **Event handlers** (`/admin/system/handlers`): a card per handler (declared or not) with its state (up to date,
  catching up, waiting on a failing event or for another operation, no longer declared), events, kinds, lag and oldest pending event, what it does on
  failure, the event it waits on with its error and next attempt (a wait for another operation, the failure's `reason`, is
  worded as one, with a number of failures only where there were any; so are a parked event's line and Skip's dialog), and its parked events (`handlers.failures` with
  `state: parked`) each with Replay, and Replay all. Skip… runs `handlers.skip` as a dry run first, shows the event it
  moves past from the dry run's answer, and skips with that confirm token; Forget… (only for a handler no longer
  declared) runs `handlers.forget`. The list and the parked events are read again every 10 s.

Stories: `src/pages/system/*.stories.tsx` (every page and dialog, on `systemHost` in `testing/fixtures.ts`); tests:
`test/system.test.tsx`; the browser proof is `m18cFlow` in `scripts/admin-shots.mjs`, run by `scripts/e2e-admin.sh`
(screenshots in `artifacts/admin-shots/m18-c/`).

## Statistics

Only on a host with the optional [statistics module](10-platform.md#statistics), which the admin sees by `statistics.findings` being among `access.mine`'s
operations. Each word and state is in the [plan](../plans/statistics.md#12-the-admin).

- **The section** (`/admin/statistics`) follows the site switcher and opens on **To do**: findings, each with a count, why it matters and an action, in three
  groups (people can't find it; AI may be out of date; popular, but not updated in a year). A finding can be dismissed, for everyone on the site; it comes back when its count has
  doubled or after 90 days. The other tabs are **Pages**, **Searches**, **Missing pages** and **Sources**, for the last 7, 28 or 90 days.
- **People and AI never share a chart or a total.** People are violet, AI grey, and both are named in words. The numbers are called searches, views and
  fetches, and nothing claims more than they show: "hasn't fetched it since it changed", not "has an old copy".
- **Elsewhere**: Home shows the first four findings; the entry editor's Details tab has the page's numbers, with its publishes marked on the chart;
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

*As built*: `pages/statistics` (`Statistics.tsx` is the frame, one file per tab, `PagePanel.tsx` the page's numbers here and in the editor, `WorthALook.tsx`
Home's panel and what unpublishing and deleting say, `RedirectDialog.tsx`), `model/statistics.ts` for the addresses and what a change reads as, and two components of
general use: `Charts.tsx` (a line by day, a spark and bars, drawn as SVG attributes; the days by arrow keys, or as a table) and `Toast.tsx` (what was just done, with
Undo; it stays until closed). The filter, sorting, period and opened page are in the address. Tests: `test/statistics.test.tsx`, the stories (on
`testing/statisticsFixtures.ts`), the demonstration's scenes `statistics` and `statistics-pages`, and `statisticsFlow` in the browser (`E2E_ONLY=statistics`), which
posts counts to a real host's collect endpoint.

## Permissions in the admin

`access.mine` returns the actor's effective permissions (`grants ∩ scopes ∩ policy`, as the executor resolves them),
per site and content type so grant limits fit in when they come ([09](09-security.md#permissions)), and whether the
environment's policy lets the actor publish directly. The admin uses it to hide or disable what would be refused; field
permissions come from the manifest's `requiresPermission`. It is a convenience: the core checks every call, and publish
and approval decisions still come from dry runs. The CLI and agents can use it to explain what they can't do.

*M21* ([09](09-security.md#grant-limits-m21)): with grant limits, `access.mine` fills the per-site and
per-type lists from them and adds the subtrees and locales each permission is limited to; the tree shows pages outside an
actor's subtrees read-only, and People shows and edits each grant's limits (only within the editor's own).
*As built (M21-A)*: the core half. Sites a site limit leaves out aren't listed; per type, `permissions` are what the
actor's grants give for every entry of the type in the site, and `limited` lists each narrower grant
(`{ permissions, subtree, locales, ownOnly }`; empty without limits). The top-level `permissions` and `operations`
leave out what a limited grant can't give (platform permissions). The tree and People are M21-B.
*As built (M21-B)*: the admin's half. The admin holds no limit rule: for an actor with a limited grant the core reports,
per entry, what it may change where the entry is in the layer read (`entries.get`'s `sys.rights`, each `sites.tree`
item's `rights`: `{ variant, invariant }`, [09](09-security.md#grant-limits-m21)), and `model/rights.ts` reads that,
falling back to `access.mine`'s row for the type (everything when the row has no `limited` grants). The **tree** says
once why part of it is read-only (`tree-limited`, when some type there has limited grants), marks a page whose rights
lack `content.write` for its locale *Read-only* (a chip; no drag handle; its menu offers Open and Duplicate only, no
New child page, Move, Cut, Unpublish or Delete; keyboard moves and paste skip it as a source or a target), and offers
New page at the top level only for types the actor changes everywhere. The **editor** opens such an entry read-only
with the reason (`editor-outside-limits`), takes no lease, and offers no publish, unpublish, request review or delete;
with the variant writable and the invariant not (a locale limit), the shared fields are read-only. Publish and approve
in the Changesets section still come from the dry runs, which carry the core's refusal naming the entries outside the
limits. Deviation: type lists (`entries.find`) don't carry per-entry rights; an entry opened from one is judged in the
editor.

*As built (M11-A)*: `access.mine` (`GET /access`) asks the executor's own policy (`IOperationPolicy`, without an input)
for each operation in the catalog and lists those it allows (`operations`); an input can need more (a field's
permission, `roles.manage` for an invitation's roles). `permissions` is concrete (the built-in permissions and the
model's field permissions the actor holds, never `*`). Per served site, each entry type its entries may belong to has
`permissions` (the content ones: `content.read`, `content.write`, `content.publish`, `content.delete`,
`changesets.approve`), `publishDirectly` (the policy allows `entries.publish` and the approval policy needs no approval
for that type and site), `publishApproval` (the approval policy's reason when it does) and `readOnlyFields` (fields whose
permission the actor lacks). **Permissions are the same in every site and type today**: grants have no site or type
limits yet ([09](09-security.md#permissions)), so the per-type lists repeat the actor's; the shape is there so limits
fit in when they come (they did in M21-A, above). The top level has the same `publishDirectly` and `publishApproval` without type or site rules,
`approve` (a person, a user and not an agent, whom the policy lets run `changesets.approve`; approving one also needs a
stepped-up session and, with four-eyes, not being its author), the actor (`kind`, `id`, `name`, `client`, `agent`), its
`scopes`, and its `preferences` (null for an actor without a stored user). *M15-B*: `unsited` lists the same rows for the types whose
entries can stand outside any site (an author, a tag: the types `entries.create` takes without a site, so not pages,
singletons, redirects or types limited to some sites with `[AllowedIn]`), with the approval policy asked for no site, so
the editor names Publish… right for them, and Content under All sites lists them.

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
- *As built (M11-A)*: the attributes, the `.resx` files, the manifest members and the diagnostics (`ARN0030`–`ARN0032`)
  as [04](04-schema.md#editor-and-query-metadata) describes them; the sample model is labelled in English with
  `Labels.nb.resx` complete.

### The admin's own text

- Every string the admin shows is in a typed TypeScript catalog: `en` defines the keys, `nb` must give every one (a
  test fails otherwise). Plurals use `Intl.PluralRules`; dates, times, numbers and lists use `Intl` in the UI language.
- The host's own pages (sign-in, invitations, recovery, step-up, consent) and its emails come in the same languages,
  from .NET resources.

### Choosing the language

The UI language is the person's preference (`users.setPreferences`, stored on the user), else the browser's
`Accept-Language` among the shipped languages, else English. Emails use the recipient's preference; an invitation
uses the language it was sent in. Content locales are separate: the form's locale is the content's.

*As built (M11-A)*: the shipped languages are one list in the core (`UiLanguages`: `en`, `nb`), which preferences and
invitations are checked against. `users.setPreferences` (`PUT /users/me/preferences`, `{ "language": "nb" }`, null to
clear) sets the caller's own, on their stored user (`users.language`); `users.invite` takes an
optional `language`, which becomes the invited person's preference (inviting again sets it again; they haven't chosen
one yet). `users.get`/`users.list` show `preferences`, and `access.mine` the caller's own. Only a stored user has
preferences: a service token or client, Aronia itself, and the local developer before it signs in on the host's pages
(its row comes from that sign-in) get `preferences: null` from `access.mine` and `refused`/`userRequired` from
`users.setPreferences`. Only the person sets them: an agent acting for them (`agent: true`, an MCP host) reads them
through `access.mine` and gets `refused`/`personRequired` from `users.setPreferences` (M11-A2). Each change writes
`user.preferencesChanged` (audit class: the user and the language; `users.delete` pseudonymizes it as it does the other
`user.*` events). The host's pages and emails using the language came in M11-D (below).

*As built (M11-B)*: the admin's catalogs are `src/i18n/en.ts` (the keys, `as const`) and `nb.ts` (typed as `Catalog`,
so a missing or extra key fails `tsc`; `test/catalog.test.ts` also checks that both give the same placeholders and the
plural categories `Intl.PluralRules` needs). `t(key, params)` is typed by key: a message with `{name}` placeholders
needs those parameters, and a key that doesn't exist doesn't compile. The host sends its shipped languages in
`aronia-config` (`languages`, from `UiLanguages`); the admin offers those it has a catalog for. The language is the
preference, else the first of `navigator.languages` whose primary subtag is shipped (`no` and `nn` choose `nb`), else
English; it sets `<html lang>` and React Aria's locale (`en-US`, `nb-NO`). Problems' reason titles are in the catalog;
a problem's `detail` and `hint` come from the host in English for now.

*As built (M11-D)*: the host's own pages and emails follow the same rule ([09](09-security.md#identity)). Their text is
`HostText.resx` (English) and `HostText.nb.resx` in `Aronia.Core/Localization`, keyed by name (`SignIn.Title`,
`Email.Invitation.Body`, …) with composite placeholders; `HostTextTests` checks that every language gives every key with
the same placeholders and that every key the code names exists. A page builds its text with `PageText` (the language
negotiated from the person it knows, else `Accept-Language`, `UiLanguages.Negotiate`), problems shown on a page carry
their key (`HostMessage`), so a refusal is shown in the page's language while logs and the API see English. Dates are
written the language's way (`2026-12-05 14:00 UTC`, `05.12.2026 kl. 14:00 UTC`), lists with "or"/"eller". The
Norwegian wording follows the admin's `nb.ts` (passnøkkel, logg inn, godkjenne, endringssett). The invitation page and
email are in the invitation's language; a recovery email in the person's preference only.

*As built (M12-B)*: the host's pages (sign-in, consent, the device code, invitation, recovery, step-up, errors) have the
admin's look: its tokens, light and dark from `prefers-color-scheme`, the product mark over a card. The styles are one
file embedded in `Aronia.Identity` (`Assets/pages.css`), served at `/auth/assets/pages.css?v={hash}` (cached for good
under its hash, outside the identity rate limits and the issuer check, since an error page needs it too); the pages'
CSP is `style-src 'self'` with no inline style. The pages' structure and text keys are unchanged.

## Look and layout

M16 replaces M11–M15's plain look (system fonts, one blue, cards on grey) with one direction chosen from prototypes
(`packages/admin/.impeccable/prototypes/warm/enamel-v3.html`, the editor's "Canvas" layout; the product brief is
`packages/admin/PRODUCT.md`). It is meant to be warm and calm: few colours, quiet layouts, the content leading.

- **Frame.** A light panel on the left (tabs, the sections, the person at its foot) and a dark bar along the foot of the window
  (the mark as the panel's button, the address, the working-in switch as "Edits go to …"). Pages sit on a cool off-white ground; forms and
  lists on white panels with hairline borders, never cards inside cards. On a phone the panel covers the page when opened.
- **Where edits go is a colour.** Working in a changeset gives the bar a 3 px teal edge,
  and the working-in switch is filled teal; the shared draft is neutral. It is one colour for every changeset (a
  changeset has none of its own), and the frame replaces the banner M12-B added (its words stay, for screen readers,
  in the switch's name). The colour also marks fields changed in the changeset where the admin knows it.
- **Agents** are always named, with a spark beside the name; they get no colour of their own.
- **Attention** (a conflict to decide, problems before review) is amber; errors red; success green, used sparingly.
- **Type**: Figtree, bundled with the admin (SIL OFL 1.1, Latin and Latin Extended `woff2`, served under
  `/admin/static/`), for everything but code, which stays monospace. The host's own pages use the same tokens and font.
- **Shape**: 6 px corners on controls and fields, 10 px on panels and dialogs, 4 px on chips and tokens; avatars round.
- **The preview at real widths.** The preview renders the site at a device width (desktop 1280 px, tablet 768 px,
  phone 390 px) and scales it down to fit its space, saying so ("1280 px · shown at 68%"); it is never shown at an
  in-between width the site wasn't designed for.
- Light and dark themes from `prefers-color-scheme`, contrast to AA in both ([Accessibility](#accessibility)).

**Storybook.** Every component in `packages/admin` has stories (`*.stories.tsx` beside it; Storybook 10 with the
React and Vite builder), with the tokens documented in MDX pages. Stories that need the Authoring API use the fake host
the tests use (`test/harness.tsx`'s, moved where both read it) with fixtures. A toolbar switches language (en/nb) and
theme. Vitest renders every story and runs axe on it; CI builds the Storybook. It is local (`pnpm --filter
@aronia-cms/admin storybook`), not published.

*As built (M16-A)*: the tokens are on `:root` in `packages/admin/src/styles.css` (the names from before M16 kept:
`--bg`, `--surface`, `--text`, `--accent` and the rest; new ones for the bar (`--bar*`), where edits go (`--cs`,
`--cs-soft`, `--cs-ink`, `--on-cs`, and `--cs-shared*` for the shared draft), attention (`--attn*`, which `--warning*`
now name), agents' spark (`--agent*`) and people's carets (`--person`)); radii `--radius-sm` 4 px, `--radius` 6 px,
`--radius-lg` 10 px. The dark values are written twice, under `:root[data-theme="dark"]` and under
`prefers-color-scheme: dark` for `:root:not([data-theme="light"])`, so `<html data-theme>` forces a theme (Storybook's
switch; the admin itself follows the system). `test/tokens.test.ts` keeps the two dark blocks equal, the host's
`pages.css` on the admin's values, and the contrast pairs at AA in both themes (text 4.5:1, control edges and focus
3:1). Figtree (variable, 300–900) is in `src/fonts/` with its `OFL.txt`: Vite emits it hashed under `/admin/static/`
(served as `font/woff2`, `font-src 'self'`), and `Aronia.Identity` embeds the same two files and serves them beside
`pages.css` at `/auth/assets/` (its pages' CSP gained `font-src 'self'`); both NuGet packages carry the licence. The
building blocks restyled: buttons (violet primary, a pending state with a spinner), badges as 4 px tokens (a `changeset`
tone in teal with its dot), notices with the tone's edge, fields at 16 px with a ring and halo and an invalid state
(`errorMessage` on the text fields, React Aria's `FieldError`), checkboxes, popovers, dialogs, panels, empty states,
the page header; the `spark` icon. Storybook 10.6.8 (`@storybook/react-vite`, `addon-docs`, `addon-a11y`) is in
`packages/admin/.storybook`: the preview imports `styles.css`, sets `data-theme` from the toolbar's theme and wraps
every story in the admin's providers against the fake host (`packages/admin/testing/fakeHost.tsx`, which
`test/harness.tsx` re-exports; nothing in the app imports it), in the toolbar's language. A story that calls the
Authoring API gives a handler as `parameters.fakeHost`. The token pages (`src/docs/Tokens.mdx`, read from
`styles.css` itself) and the introduction are MDX. The `test/stories*.test.tsx` files render every story with
`composeStories` and the preview's annotations in English (light) and Norwegian (dark) and runs axe on it (without
colour contrast and the page-level landmark and heading rules).

*As built (M16-B)*: the frame, Home and the Content section in the Enamel look (the frame itself is now [the panel and the bar](#structure)); the page column is at most 1240 px.
**Home** keeps its five panels (M11-B), its rows' types and kinds quiet labels separated by a middle dot rather than
chips. **Content**: the tree is a grid with column headers (*Page*, *Locales*, *On the site*, *Open by*, hidden from
screen readers, which read each row's own words): the page's icon (dashed when not on the site), title, its type as a
quiet label, the moved, shared-draft-only and cut chips; each locale as a 4 px token (`EN`, `NB`, a dot when it has
changes, the changeset colour in a changeset, dashed when unpublished); a check with "On the site" (and a **Changed**
token when a draft is ahead) or "Not on the site"; the avatars of those who have it open (an agent as the spark on a
neutral disc, named "Claude for Kari Nilsen"); the row's menu. The drag handle, the keyboard moves and the row menu are
unchanged. The type lists, the move and new-entry dialogs and the phone disclosure take the same tokens; the index
stays a column beside the page (the prototype's tabs don't hold a manifest's many types and groups), its current item
raised on the surface like the prototype's tab, its group headings in sentence case. The search palette is calmer:
sentence-case groups, the active option on `--surface-3` with a violet edge, the type a quiet label and the address in
small monospace. Left out, for want of data the admin has today: the prototype's *Waiting to publish* column on Home
(nothing lists entries pending publication without new core reads) and its last-edited column in the tree. Stories
sit beside the frame's pieces (`Shell`, `WorkingIn`, `SiteSwitcher`, `PersonMenu`, `CommandPalette`), Home and the
Content pages and dialogs, on a library site's fixtures (`packages/admin/testing/fixtures.ts`: Garden talk in April,
Opening hours; Ola Nordmann, Nora Berg, Kari Nilsen; Claude as the agent) and a router for linking components
(`testing/StoryRouter.tsx`); `parameters.workingIn` sets the tab's changeset. `scripts/admin-shots.mjs`'s tour writes to
`artifacts/admin-shots/m16/` and covers the tree (also framed in a changeset), a type list and the panel on a phone.

*As built (M16-D)*: no label is set in capitals any more (table headers, `h5`, the parts' heads and the diff's sides
are sentence case, in `--text-2`/`--text-3`). The host's own pages (`Aronia.Identity`, `pages.css`) keep the admin's
tokens; their spacing between blocks works again (the element rules for `h1` and `p` had overridden it), with the lede
close under the title, and their mark is the admin's (the disc with the berry-pink dot). The emails
are plain text and carry no styles. The schema plan page has its breadcrumb. The design system as built is recorded in `packages/admin/DESIGN.md` (tokens in its
frontmatter, with the dark values, shadows, motion and breakpoints in `packages/admin/.impeccable/design.json`): the
direction, colour roles and their rules, type, spacing, shapes, elevation, focus, motion, the frame and layouts, the
components' conventions and how to add one.

*As built (the site's berry)*: the admin takes the marketing site's colours and mark while keeping its light working
look. The neutrals carry the site's blue-violet cast, the bar is the site's night (`--bar` #0b0920), the violet
moves toward the site's periwinkle (#4a40b4; dark #aeb3f7), and the agent magenta toward its wine. The mark is the
Aronia berry (`packages/admin/src/brand/aronia-berry.webp`, the render the site's header shows) beside the name set
lowercase, replacing the disc with the berry-pink dot and its `--brand` token; the host's pages show the same picture,
served beside their stylesheet (`/auth/assets/aronia-berry.webp`, so their CSP's `img-src` allows `'self'`), and the
admin's page has it as its icon.

## Accessibility

WCAG 2.2 AA. Every action works from the keyboard, including the tree's moves, reordering in lists and components, and
the rich-text toolbar; focus is visible and managed in dialogs; status changes (saved, conflict, lease taken over) are
announced. The building blocks are **React Aria Components**, unstyled and styled with the admin's CSS tokens; the few
styles React sets go through the DOM, which the CSP allows, so it stays free of inline `<style>` and `style` attributes.
axe runs on every page in the Vitest suite and in `e2e-admin.sh`.

*As built (M11-B)*: React Aria Components 1.22 (buttons, selects, the person's menu, radio groups, checkboxes, text
fields, dialogs) behind the admin's own building blocks (`components/ui.tsx`), styled with tokens in `styles.css`
(light and dark from `prefers-color-scheme`, one accent, system fonts, contrast checked to AA in both). React Aria's
press handling injects a `<style>` unless an element with the id `react-aria-pressable-style` exists: `index.html`
carries one (a `meta`) and `styles.css` the rule it would have added. One gap is known: on iOS, a modal dialog's
scroll lock (`usePreventScroll`) still adds a `<style>`, which the CSP blocks (the page behind the dialog can scroll).
Vitest runs axe on every page in both languages (`test/a11y.test.tsx`; without colour contrast, which happy-dom can't
compute); `e2e-admin.sh` runs it in Chromium on every page in both languages and themes, on desktop and phone, failing
on serious and critical violations, and fails on any CSP violation (a `securitypolicyviolation` listener). In the
editor's lists (M12-A2), removing an item moves focus to the next item's header, else the previous one's, else the
list's Add button, so keyboard focus never falls back to the page.

*As built (M15-B)*: a sweep against WCAG 2.2 AA, checked in `e2e-admin.sh` (`m15bFlow`) beyond what axe finds.

- **Keyboard (2.1.1, 2.4.3, 2.4.7, 2.4.11)**: a scripted keyboard-only pass covers Home, the sections, People, the
  Invite dialog, the tree, the entry editor and a changeset page. Every Tab stop must show an outline or ring and be on
  screen. The first Tab reaches the skip link, which moves focus to `main`. Following a section link focuses the new
  page's heading. Focus goes into the dialog, stays there, and returns to Invite… on Escape.
  The pass found the rich-text area's focus shown only by its border's colour: it now has the inputs' 2 px ring.
- **Reflow and zoom (1.4.10, 1.4.4)**: the editor, the tree, People and a changeset page at 320 px and at 640 px (400%
  and 200% of a 1280 px window) with no sideways scrolling. People's table becomes cards there, like the other lists.
  The pass found the rich-text toolbar's mark group 35 px too wide at 320 px: its groups wrap now.
- **Motion (2.3.3)**: `prefers-reduced-motion` stops every transition and animation (a global rule; the spinners stop).
- **Target size (2.5.8)**: axe's `target-size` rule (off in axe by default) runs on every page of the e2e as a note,
  and fails on M15-B's pages. The chip remove buttons (22 px) and the tree's drag handle (20 px wide) grew to 24 px.
- **Status messages (4.1.3)**: People's results go to a live region (`role="status"`), the dialogs' rechecks are
  status notices, and refusals are alerts.
- **Contrast (1.4.3, 1.4.11)**: axe's colour contrast in Chromium on every page, light and dark, as before.
- **Known gaps**: the iOS scroll lock's `<style>` (above). A disabled Publish… can't take focus; its reason is beside it
  in the panel's text.

*As built (M15-B2)*: the preview pane's frame is a Tab stop whose own outline the viewport cut off: the viewport draws
a 2 px ring over the frame while focus is in it (the keyboard pass checks the ring there). People's row menu button
has a border at 3:1 and is 32 px; the "…" icon's dots are filled. Checkboxes are at least 24 px tall, the label
included (the whole label is the target). The approved state no longer says "Approved" three times: the "Approved as
it is now" badge shows only when the changeset's state isn't `approved` already.

*As built (M16-D)*: the story test renders every story in English and Norwegian with axe, which covers every page and
dialog in both languages, including long Norwegian strings; the e2e's m16 tour checks the pages and the host's pages in
the browser in both themes and at phone width, with no sideways scroll on a phone.

## Build and test

- `packages/admin` stays private, built by `Aronia.Admin`'s own build and embedded, never committed ([AGENTS.md](../../AGENTS.md)).
  Heavy parts (the rich-text editor, the media library, People) load when first opened. The page is configured through
  the `aronia-config` meta tag (the shipped languages and the assistant; each site's preview address is `sites.list`'s; the admin's origin in a preview link is the
  page's own, which the host confirms to the site from `Aronia:Admin:Origin` or its issuer).
- Vitest with Testing Library on happy-dom against the fake host (`test/harness.tsx`), axe per page, and the catalog
  coverage test. `scripts/e2e-admin.sh` grows with each milestone: editing, autosave and conflicts across two browsers,
  leases, the preview pane's focus and highlight, the tree, uploads, publishing and request review, People, in both
  languages.
- *As built (M11-B)*: `scripts/admin-shots.mjs` seeds realistic content through the Authoring API (pages, drafts, a
  changeset in review, open and scheduled ones, an agent's) and takes the screenshot tour (Home, Changesets, a review,
  Settings and Passkeys in English and Norwegian, light and dark, 1440×900 and 390×844) into
  `artifacts/admin-shots/m11-b/` (ignored by git); `e2e-admin.sh` runs it, and it runs alone against a kept host
  (`ARONIA_E2E_ADMIN_KEEP=1`). The main script, which every page waits for, is about 376 KB gzipped; the entry
  editor with its field editors, rich text, the changeset page and most other sections are chunks of their own, loaded when
  first opened (`test/main-script.test.ts` keeps the field editors and the changeset page out of the main script).
  Since M11-C the tour writes to `artifacts/admin-shots/m11-c/` and adds the changeset list's filters at phone width,
  folded and opened (checking the active count), and Passkeys in Norwegian, light.
  Since M11-D `identityShots` adds the host's own pages into `artifacts/admin-shots/m11-d/`: the sign-in page in
  Norwegian (light) and English (dark), an invitation sent in Norwegian opened in an English browser, the step-up page
  in Norwegian, each checked with axe and for CSP violations and for `<html lang>`, and the invitation email (its
  `Content-Language` and subject checked) rendered as an `.html` page with its screenshot.
- *As built (M12-A)*: `editorFlow` in `scripts/admin-shots.mjs` (run by `e2e-admin.sh`) seeds an article with every
  kind the sample has and edits it in Chromium: autosave, a component added and moved, an image uploaded in place, the
  asset picker, a conflict between two of the same person's browsers, a conflict with another person's change (keep
  yours, take theirs), a field's problem and the problems panel, another person's lease taken over and the article
  taken back, each page checked with axe and for CSP violations; its screenshots go to `artifacts/admin-shots/m12-a/`.
  The editor's Vitest suite (`test/editor.test.tsx`, `test/patch.test.ts`, `test/form.test.ts`) covers the form, the
  edit buffer's rebase, retries with one key, conflicts, leases, the problems panel and component ops.
- *As built (M12-A2)*: `editorFlow` adds a save of Kari's while Ola's batch is held at the network (Ola's value typed
  meanwhile must show as a conflict, and her save must stand), the sample article's fact box (a single component: its
  title, a fact added to its list and its source, written as paths and ops, never the component whole) and a change
  refused for good (the form's changeset abandoned while it is open: the value stays with its reason, and Discard drops
  it). Vitest adds `test/session.properties.test.ts` (the model-based test under Autosave above), `test/slug.test.ts`
  (the shared slug fixtures) and `test/lease.test.ts` (the tabs' presence).
- *As built (M12-B)*: `m12bFlow` in `scripts/admin-shots.mjs` adds Norwegian to the about page from the locale
  switcher (a copy of English), translation mode in Norwegian (the English form with Norwegian beside it, then Copy
  from English into the Norwegian form), the history with a diff between two versions of one part, Restore of the
  published version, Discard of a draft, a conflict marker (Kari publishes the summary Ola's changeset changed) resolved
  with Take the published, working in a new changeset from the header (the banner, the editor following it, the edit
  landing in the changeset only) and the author picker's Create new there; each result is checked over the API, every
  step with axe and for CSP violations, screenshots in `artifacts/admin-shots/m12-b/`, where `identityShots` now writes
  the host's restyled pages too (checking the stylesheet link, no inline styles, the mark). Vitest adds
  `test/editor-m12b.test.tsx`.
- *As built (M12-B2)*: `m12b2Flow` writes to `artifacts/admin-shots/m12-b2/`: a value refused in an abandoned changeset
  and the layer switch's dialog listing it, the history's diff of a component and an object field (English and
  Norwegian, light), the restore confirmation, the review page's diff of a component change and Create new's parent
  search. Vitest adds `test/field-diff.test.tsx` (labels, never keys, in both languages) and
  `test/session-refusal.test.ts`, and the switch, Create new and banner cases in `test/editor-m12b.test.tsx`.
- *As built (M13-A)*: `m13aFlow` writes to `artifacts/admin-shots/m13-a/`: an article's body written in the editor
  (a heading, bold, an internal link through the picker, a quote component, a pasted Markdown list) and checked over
  the API, a move by keyboard and by the drag handle keeping the key, the body in Norwegian dark, the fact box's
  restricted note (its toolbar, a Markdown paste reduced to paragraphs and italic), a rich-text conflict with Take
  theirs, and translation mode beside the editor, each step with axe and the CSP check. Vitest adds
  `test/richtext-editor.test.tsx` and `test/richtext-roundtrip.test.ts`.
- *Writing with a mouse and keys*: `stageFlow` (`E2E_ONLY=stage`) writes to `artifacts/admin-shots/stage/`: on a desktop and
  an emulated phone, words chosen and linked in the picker, bold with and without a choice, undo of changes inside and before a link,
  a paragraph split and undone, and four paragraphs pasted as text and as HTML. Vitest adds `test/text-tools.test.tsx`.
- *As built (M13-B)*: `e2e-admin.sh` builds the sample front end and serves it on `http://localhost` as the host's
  preview site (`Aronia:Sites:main:PreviewUrl`, `ARONIA_E2E_ADMIN_WEB_PORT`), checks the admin's CSP frames that origin
  only, and `m13bFlow` writes to `artifacts/admin-shots/m13-b/`: the article's page beside its form (the link's token
  and admin origin checked) in English light and Norwegian dark, the summary focused and outlined in the page, the
  hero's headline clicked in the page and focused in the form, the heading edited and shown after autosave, the
  phone width, an author's pages that use it, and the preview tab at tablet width (a region clicked there goes back to
  the form); none at phone width. Axe in the e2e skips the frame (the site is checked by its own tests). Vitest adds
  `test/preview-pane.test.tsx`, where happy-dom loads no page into the frame, so the tests give it a window.
- *As built (M14-A)*: `m14aFlow` writes to `artifacts/admin-shots/m14-a/`: the tree with statuses and Kari's lease
  (English light, Norwegian dark, phone), Alt+Up, a drag onto another page (shot mid-drag), Move to…, New child page's
  type choice and the page it made, a type's list with filters, delete, the deleted filter and restore, a keyboard move
  in changeset mode (the shared tree unchanged), then the preview's carry-overs: an image uploaded in place and never
  published shown in the pane (private, `no-store`, a 404 without the grant), a client-side navigation in the site
  reaching the pane, and two tabs on different layers keeping their own previews across refreshes. Afterwards
  `e2e-admin.sh` restarts the host with its preview site on `http://127.0.0.1` (another site than the admin's
  `http://localhost`) and `crossSiteFlow` checks the page, the unpublished image and an edit there. The host runs with
  `Aronia:Media:BaseUrl` set, since the sample front end doesn't proxy asset URLs. `E2E_ONLY=m14a` skips the earlier
  milestones' flows (the sign-in, approval, seed and editor still run). Vitest adds `test/content.test.tsx`.
- *As built (M14-B)*: `m14bFlow` writes to `artifacts/admin-shots/m14-b/`: the library (English light with an
  unpublished image among published ones and a thumbnail cropped at its focal point, Norwegian dark, the list after a
  search by alt text, phone width), two files dropped on it with the upload throttled at the network (one shown in
  progress, one refused by the core with its reason, the other made an asset), the focal point moved with Shift+Right and
  Up and checked over the API, where used opening the article, the asset picker's thumbnails, the palette with a search's
  results and with a pasted path (Enter opens the page; the recent entries list it), a delete warning for two
  unpublished pages under a section and the deleted list's count, and the palette at phone width; each with axe and the
  CSP check. `E2E_ONLY=m14b` skips the other milestones' flows. Vitest adds `test/assets.test.tsx` and
  `test/palette.test.tsx`. *M14-B2* adds a file uploaded in the library while working in a changeset (the asset made
  there only, named by its file, its file field labelled File, where used empty and then listing the article the
  changeset points at it), the delete dialog's "Delete this page?" and the palette's close button on a phone.
- *As built (M15-A)*: `m15aFlow` writes to `artifacts/admin-shots/m15-a/`: the new changeset dialog, the add-entry
  picker, the schedule dialog with New York's time and the browser's (Oslo), the changeset page (English light, Norwegian
  dark, phone), the publish dry run and the published page, an agent's changeset with its approval dropped live and
  published, approval asked for from a tag's shared draft (the e2e host needs approval for tags:
  `Aronia__Approvals__Types__0=tag`), and the library and the tree in a changeset with shared-draft-only entries; each
  checked over the API, with axe and CSP. Its step-ups use Ola's passkey in each new browser context (a virtual
  authenticator with her credentials). `E2E_ONLY=m15a` skips the other milestones' flows. Vitest adds
  `test/changesets-m15a.test.tsx`.
- *As built (M15-B)*: `m15bFlow` writes to `artifacts/admin-shots/m15-b/`.
  - People: English light and Norwegian dark at desktop width, then phone width. The invite dialog with the email's
    language, setting Kari's roles with her configured editor role read-only, the refusal to remove Ola's own
    administrator role, and the disable confirmation with its counts. Inviting, enabling and setting roles go through the
    step-up page, and the form comes back filled in with nothing done (light, dark, and Norwegian).
  - Nora, invited in Norwegian, goes the whole way in Norwegian in an English browser: a passkey from her invitation, a
    changeset, a page made in the tree and edited beside the preview, an upload, and the diff with the file's details
    in Norwegian. She requests review; Ola approves with a step-up and publishes.
  - The changeset page after the clean-ups and its fingerprint, and the schedule's zone names.
  - The keyboard pass with screenshots of the focus, and the reflow screenshots at 320 px.
  - `e2e-admin.sh` then restarts the host with `Aronia:Approvals:FourEyes` (`fourEyesFlow`). Ola's approval of her
    own changeset is refused (`authorCannotApprove`, shown on the page). Kari signs in from an invitation with her
    passkey and approves, and Ola publishes. An agent's changeset is approved by Ola and published.
  - The axe check runs WCAG 2.2's target size everywhere (strict on these pages). `E2E_ONLY=m15b` skips the other
    milestones' flows.
  - Vitest adds `test/people.test.tsx` and cases for the editor's request (resume, leases, keys), the rechecks, the
    disabled Publish…, the zone names and a file's details in Norwegian.
- *As built (M16-D)*: Storybook covers every component. `test/story-coverage.test.ts` lists each `.tsx` in `src` that
  exports a component and fails unless a `*.stories.tsx` in its folder imports it or names it in a
  `// Covers: a.tsx, b.tsx` line; a short allow-list (the entry points, providers, a hook, the lazy rich-text wrapper and
  its glyphs, the preview's sizing context) says why each is left out, and the test fails on a stale entry too. Page
  stories pass a handler as `parameters.fakeHost` (from the fixtures' `changesetHost`, `assetHost`, `peopleHost`,
  `settingsHost`, `schemaHost`) and `globals.viewport` for a phone; the story test filters happy-dom's "Iframe page
  loading is disabled" traces. `pnpm --filter @aronia-cms/admin build-storybook` is part of the gate. In the e2e,
  `sectionsTour` adds to the m16 tour: a changeset's Schedule and Publish dialogs, the schema plan, the media library
  with an upload, an asset's form, the asset picker, People with the invitation dialog and Connections. `identityShots`
  moved into the tour as `host-…` (sign-in, recovery, the device page, an invitation, step-up, the email), with dark
  themes and phone widths. `editorTour` checks that the sheet at 1024 px covers the bar, and that the panel and a full-height editor end at the bar.
- New operations follow the catalog's rules (examples, reasons, write fixtures, OpenAPI, the typed client). Leases join
  the property suite: `NoteModel` predicts `leasedBy` and, with blocking leases, `draftLeased`.

## New operations and model attributes

What the admin needs that doesn't exist yet. Each is an ordinary catalog operation (the CLI and MCP get it too) or
model attribute, built in M11.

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

*As built (M11-A)*: the model attributes and labels, `sites.list`, `entries.find`'s additions (without leases;
[06](06-api.md#finding-entries)), `changesets.list`'s additions ([06](06-api.md#the-operation-catalog): `owner` and
`author` take `me` or an actor's id; `awaitingMyReview` asks the approve gate's rules, a person the policy lets approve,
and leaves out changesets the caller wrote to whether four-eyes is on or not), `access.mine`, `users.setPreferences` and
`users.invite`'s `language`. The CLI's `aronia find` takes `--status`, `--sort`, `--edited-by` and `--media-type`;
the MCP tools `find_entries` and `list_changesets` take the new inputs (their schemas come from the catalog), and the
other new operations run through `aronia op` (MCP tools of their own come with the rest of M11).

*As built (M11-A2)*: the list view's pages (one type, by last edit or title, with or without a status and a locale)
cost the page plus an index range over `entries.find`'s sort keys, and in a changeset's view plus the
changeset's own entries ([06](06-api.md#finding-entries)); untitled entries sort
last in both directions; `locale` means a variant there with every status, `scheduled` included. *#497*: the title
order is the language sort key's byte order on both storages (docs/plans/sorting.md), and old title cursors are
`badInput`.

*As built (M11-C)*: `sites.tree`, `entries.search`, `entries.duplicate`, `entries.diff`, `entries.events`,
`drafts.list`, `drafts.discard`, `changesets.addEntry`'s `move`, `changesets.list`'s `sort=publishAt` and
`uploads.file` ([06](06-api.md#the-operation-catalog), [Searching entries and the authoring
tree](06-api.md#searching-entries-and-the-authoring-tree)). Choices the table leaves open:

- **Duplicating** copies every part as the layer has it into a new entry written as a draft (`entries.create`, then
  `entries.addLocale` per variant, so the copy is validated like any new entry), never published. A page's slug is the
  first of `{slug}-copy`, `{slug}-copy-2`, … whose path (the original's path with its last segment replaced) no page
  holds, published or drafted in the shared drafts or the layer, checked in each locale for a slug that isn't
  localized. While a draft moves what the path hangs off (a parent, a mount page, a reference prefix), the path is
  checked both as drafted and as it would publish now, so the copy and the move can publish in either order. The copy
  goes right after the original, in a changeset as a recorded place and in the shared drafts as its draft place
  (M14-A2). The title is copied as it is. A singleton isn't duplicated.
- **Discarding** writes a checkpoint of each part's draft first (`reason: discard`), because it is the one draft write
  that loses work: every other write keeps the draft as it stood through the autosave history, and a person who
  discards by mistake gets it back the way they get any earlier state back, with `entries.restoreVersion`. Agents
  confirm a discard (it is destructive); people aren't asked twice. `changesets.addEntry`'s `move` writes the same
  checkpoint of the shared draft it moves.
- **Events** (`entries.events`): content events for anyone who reads content, the rest with `audit.read` or to the
  actor who did it ([09](09-security.md#audit)).
- **`uploads.file`** serves with `content:read` (an asset that isn't published has no public URL), sandboxed and as an
  attachment for active types, a transform only within the unsigned policy; `@aronia-cms/client/authoring` returns the file
  as a `Blob` (routes whose success isn't JSON are marked `file` in the generated module).
- The CLI gained `search`, `tree [site] [--drafts]` (unpublished pages hidden unless `--drafts`), `duplicate` and
  `discard`; the MCP tools `search` and `diff_versions` come from the catalog.
- The verifier's M11-B findings: `editedBy` is an index range over the keys' `editor`;
  agents' changesets have empty titles with the owner's name and client on the wire; actors carry display names;
  `changesets.list` sorts by publish time; bulk seeds write the find keys (`refresh_entry_find_keys`); a site's or
  type's refresh of the keys and a writer's refresh at commit exclude each other through an advisory lock; and the
  admin items above.

*As built (M11-D)*: `drafts.lease` and `drafts.releaseLease`, leases on `entries.get` (`sys.leases`), `entries.find`'s
rows and `sites.tree`'s pages ([Edit leases](#edit-leases)); `entries.duplicate`'s summary names the `[Unique]` fields it
leaves empty. With this, everything in the table is built.

## Later

The first cut keeps room for these; none of them is in it.

- **Admin extensions**, starting with plugin field editors. A model names an editor with `[Editor("key")]`; a module or
  the host registers its script, which the host serves under the admin's CSP (`/admin/static/ext/{name}/`, `'self'`)
  and loads into the editor registry. Built-in editors use the same registry, so a plugin is one more entry in it.
  The same mechanism can later give modules pages and navigation entries, panels in the editor and palette actions.
  It needs a public, versioned API (`@aronia-cms/admin-extensions`: the registration, the session's typed client,
  i18n, the tokens and a few components) and one React shared through an import map, whose hash the host adds to the
  CSP; that is an ADR of its own when it is built. The assistant (M22) doesn't wait for it: its UI is the admin's own.
  Extensions are code deployed with the host, never written in the admin.
- More UI languages, cropping per preset, asset folders, grant limits in the UI, and real-time co-editing on top of
  patches (a CRDT per rich-text field while a session is open; TipTap's Yjs binding is the likely path; open question 1
  in [12](12-roadmap.md#open-questions)).
