---
name: Aronia admin
description: The editor's surface for an Aronia site (/admin), in the Enamel look (Berry palette): calm, few colours, the content leading.
colors:
  ground: "#f3f3f9"
  surface: "#ffffff"
  surface-2: "#f7f7fc"
  surface-3: "#eaeaf4"
  hover: "#efeff7"
  border: "#e1e1ee"
  border-strong: "#cfcfe1"
  control-border: "#7a7a98"
  ink: "#1b1838"
  ink-2: "#4b4969"
  ink-3: "#5c5a7b"
  canvas: "#e5e5f0"
  accent: "#4a40b4"
  accent-hover: "#3b3395"
  on-accent: "#ffffff"
  accent-soft: "#ebebfa"
  accent-soft-ink: "#33298b"
  bar: "#0b0920"
  bar-2: "#252050"
  bar-line: "#6c66a6"
  bar-ink: "#f1f2fb"
  bar-dim: "#b6badc"
  bar-changeset: "#5cc2b9"
  bar-changeset-soft: "#0f4a48"
  bar-changeset-ink: "#c9efeb"
  bar-attention: "#f3cf8d"
  bar-attention-soft: "#4a3310"
  bar-attention-ink: "#fbe6bf"
  changeset: "#0f6b66"
  changeset-soft: "#e1efed"
  changeset-ink: "#0b4f4b"
  on-changeset: "#ffffff"
  agent-spark: "#9a2a60"
  agent-soft: "#f8e7ef"
  agent-ink: "#7c1c4a"
  person-caret: "#1f6aa6"
  chart-people: "#4a40b4"
  chart-ai: "#6a688a"
  site-1: "#e3edf9"
  site-1-ink: "#1d4f86"
  site-2: "#e6f0dc"
  site-2-ink: "#3d5a1e"
  site-3: "#f6eccb"
  site-3-ink: "#6b5200"
  site-4: "#e4e7ee"
  site-4-ink: "#364156"
  site-5: "#f8e6dc"
  site-5-ink: "#8a3b17"
  site-6: "#f1e4f5"
  site-6-ink: "#6a2c80"
  site-7: "#fbe3e6"
  site-7-ink: "#8f2436"
  site-8: "#f1e7dd"
  site-8-ink: "#69401f"
  attention: "#8f5200"
  attention-soft: "#fdf0d9"
  attention-line: "#e9c27e"
  success: "#17703f"
  success-soft: "#e6f3ea"
  danger: "#b4232b"
  danger-soft: "#fcecea"
  danger-line: "#f0bfbd"
  added: "#e6f4eb"
  removed: "#fcecec"
typography:
  headline:
    fontFamily: "Figtree, system-ui, sans-serif"
    fontSize: "1.875rem"
    fontWeight: 700
    lineHeight: 1.15
    letterSpacing: "-0.015em"
  title:
    fontFamily: "Figtree, system-ui, sans-serif"
    fontSize: "1.125rem"
    fontWeight: 600
    lineHeight: 1.25
    letterSpacing: "-0.01em"
  body:
    fontFamily: "Figtree, system-ui, sans-serif"
    fontSize: "0.9375rem"
    fontWeight: 400
    lineHeight: 1.5
  field:
    fontFamily: "Figtree, system-ui, sans-serif"
    fontSize: "1rem"
    fontWeight: 400
    lineHeight: 1.5
  label:
    fontFamily: "Figtree, system-ui, sans-serif"
    fontSize: "0.84375rem"
    fontWeight: 600
    lineHeight: 1.25
  token:
    fontFamily: "Figtree, system-ui, sans-serif"
    fontSize: "0.75rem"
    fontWeight: 600
    lineHeight: 1
  code:
    fontFamily: "ui-monospace, SF Mono, Cascadia Code, Noto Sans Mono, Menlo, Consolas, monospace"
    fontSize: "0.85em"
rounded:
  sm: "4px"
  md: "6px"
  lg: "10px"
  pill: "999px"
spacing:
  "1": "4px"
  "2": "8px"
  "3": "12px"
  "4": "16px"
  "5": "20px"
  "6": "24px"
  "7": "32px"
  "8": "40px"
  "9": "56px"
components:
  button-primary:
    backgroundColor: "{colors.accent}"
    textColor: "{colors.on-accent}"
    rounded: "{rounded.md}"
    padding: "0 14px"
    height: "38px"
  button-primary-hover:
    backgroundColor: "{colors.accent-hover}"
  button-secondary:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
    rounded: "{rounded.md}"
    padding: "0 14px"
    height: "38px"
  button-quiet:
    textColor: "{colors.ink-2}"
    rounded: "{rounded.md}"
    padding: "0 14px"
    height: "38px"
  button-danger:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.danger}"
    rounded: "{rounded.md}"
  input:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
    typography: "{typography.field}"
    rounded: "{rounded.md}"
    padding: "8px 12px"
    height: "40px"
  badge:
    backgroundColor: "{colors.surface-3}"
    textColor: "{colors.ink-2}"
    typography: "{typography.token}"
    rounded: "{rounded.sm}"
    padding: "0 7px"
    height: "22px"
  badge-changeset:
    backgroundColor: "{colors.changeset-soft}"
    textColor: "{colors.changeset-ink}"
    rounded: "{rounded.sm}"
  working-in-changeset:
    backgroundColor: "{colors.bar-changeset-soft}"
    textColor: "{colors.bar-changeset-ink}"
    rounded: "{rounded.md}"
    height: "40px"
  panel:
    backgroundColor: "{colors.surface}"
    rounded: "{rounded.lg}"
  nav-link-current:
    backgroundColor: "{colors.accent}"
    textColor: "{colors.on-accent}"
    rounded: "{rounded.md}"
    height: "40px"
---

# Design System: Aronia admin

The source of truth is `src/styles.css` (tokens on `:root`, then every component, built only from them). The host's own
pages (`src/Aronia.Identity/Assets/pages.css`) carry the same token values; `test/tokens.test.ts` keeps them equal. The
values above are the light theme; the dark ones are in `styles.css` and in the sidecar (`.impeccable/design.json`).
The rules behind it are in [13, Look and layout](../../docs/spec/13-admin.md#look-and-layout).

## Overview

**Creative North Star: "Enamel"**

Calm, the content leading. A cool off-white ground, white panels with hairline borders, ink greys, and a few colours
that each have one job, all in the marketing site's midnight berry (getaronia.com, the site's `DESIGN.md`): blue-violet
neutrals, the site's night for the frame, the berry for the mark. The frame is a light panel on the left and a midnight bar along the foot of the window; pages are quiet lists and
forms. An entry's page has the whole **stage**, on the real site, and the form is a drawer the person opens when they want
it, so they work with the page they will publish rather than a form about it.

Density is that of a working tool: 15 px body text, 16 px in fields, 38–44 px targets, 4 px grid. Nothing decorates;
state is said in words, with colour as a second channel.

**Key Characteristics:**
- Few colours, one job each: violet acts, teal means "in a changeset", amber asks for attention.
- Where edits go is always visible in the frame, never only in a banner.
- Agents are named, with a spark; they get no colour.
- White panels with hairlines on a cool ground; never cards inside cards.
- Figtree for everything but code; sentence case everywhere.
- Light and dark, AA in both; no inline styles (the CSP).

## Colors

The "Berry" palette (the product is named Aronia, after the chokeberry): neutrals with a slight blue-violet cast, one indigo-violet for actions, one teal for changesets, a magenta for agents, and state colours used sparingly.

### Primary
- **Aronia Violet** (`--accent` #4a40b4, hover #3b3395; dark #aeb3f7 / #c3c9f2, the site's periwinkle, `--on-accent` #0b0920; soft `#ebebfa`, ink `#33298b`): actions, links, focus rings, selected checkboxes, the current
  tab's underline. One primary button per view.
- **Midnight Bar** (`--bar` #0b0920, the site's night, `--bar-2` #252050 for what is hovered or open on it; dark #080716 / #1f1b40): the
  bar, and the person's initials in the panel. `--bar-ink` (#f1f2fb) and `--bar-dim` (#b6badc, the site's ink and ink-2) are its text,
  `--bar-line` (#6c66a6) its controls' edges and `--bar-focus` (white) its focus ring.
- **The mark** is the Aronia berry itself (`src/brand/aronia-berry.webp`, the "midnight" render the site's header shows, with its dark-ground rim light so
  its outline holds on the bar): the
  button that opens the panel. It is a picture, so no token colours it.

### Secondary
- **Changeset Teal** (`--cs` #0f6b66, `--cs-soft` #e1efed, `--cs-ink` #0b4f4b, `--on-cs`; dark #5cc2b9): where edits go. The
  working-in switch filled and the bar's 3 px edge (`--bar-cs`, `--bar-cs-soft`, `--bar-cs-ink`: the teal for the bar's dark ground), changeset badges with their dot, "Changed in
  {changeset}" on fields, the locale tokens in a changeset's view.

### Tertiary
- **Agent Magenta** (`--agent` #9a2a60, toward the site's wine #8a1a4e; dark #ee8fbd, `--agent-soft`, `--agent-ink`): only the spark mark beside an agent's name.
- **Caret Blue** (`--person`, #1f6aa6): other people's carets and presence.

### Sites
- **Site Tints** (`--site-1-…` to `--site-8-…`: blue, green, ochre, slate, orange, purple, rose, brown; each a `-soft`
  tile and an `-ink` for its letters at 4.5:1 or more;
  dark values for `-soft` and `-ink`): a site's letter tile when its favicon doesn't load (`components/SiteMark.tsx`),
  picked from the site's id. Never teal or magenta. `test/tokens.test.ts` holds each pair at AA in both themes.

### Charts
- **People Violet** (`--chart-people`, #4a40b4; dark #aeb3f7) and **AI Grey** (`--chart-ai`, #6a688a; dark #9496b6): the
  marks of a chart in Statistics, 3:1 or more on every ground they are drawn on. One series per chart: the two are never in the
  same chart or total, and each chart's heading says whose numbers it holds.

### State
- **Attention Amber** (`--attn` #8f5200, `--attn-soft`, `--attn-line`; `--warning*` name the same): a conflict to
  decide, problems before review, a changeset that no longer takes edits.
- **Danger Red** (`--danger` #b4232b, soft and line): errors, refusals, destructive actions.
- **Success Green** (`--success` #17703f): published, done; sparingly.
- **Diff** (`--added`/`--added-line`, `--removed`/`--removed-line`): before and after in diffs only.

### Neutral
- **Mist Ground** (`--bg`, #f3f3f9; dark #0f0d1f): the page.
- **Raised** (`--raised`, #ffffff; dark #37325a): the chosen part of a joined control, lighter than `--surface-3` in both themes.
- **Panel White** (`--surface`, #ffffff; dark #17152b), with `--surface-2`/`--surface-3` for quiet fills and tokens and
  `--hover` for hovered rows and buttons.
- **Hairlines** (`--border` #e1e1ee, `--border-strong` #cfcfe1): panel and row lines; **Control Edge**
  (`--control-border`, #7a7a98) for inputs and checkboxes, 3:1 on every ground.
- **Ink** (`--text` #1b1838, the site's paper ink, `--text-2` #4b4969, `--text-3` #5c5a7b): text, secondary text, hints and quiet labels.
- **Canvas** (`--canvas`, #e5e5f0): behind the preview.

### Named Rules
**The One Changeset Colour Rule.** Every changeset is teal; a changeset has no colour of its own, and the shared draft
is neutral (`--cs-shared*`). Teal means "edits go to a changeset" and nothing else.

**The Named Agent Rule.** An agent is always shown by its name with the spark beside it (on a neutral disc as an
avatar). It never gets a colour, a tinted box or a badge tone of its own.

**The Site Mark Rule.** A site is shown by its name with its mark before it: its favicon, else its letters on its
tint. The tint marks the site and nothing else: never a site's panels, rows or badges, and never a state.

**The Words First Rule.** Colour never carries a state alone: the switch says "Edits go to …", tokens carry text, a
closed changeset adds an alert with words.

## Typography

**Font:** Figtree (variable, 300–900, SIL OFL 1.1; `src/fonts/`, Latin and Latin Extended `woff2`), falling back to
`system-ui`. **Code:** the system monospace stack (`--font-mono`), for slugs, paths, hashes and JSON.

**Character:** a friendly geometric sans at working sizes; weight, not size, carries most of the hierarchy.

### Hierarchy
- **Headline** (700, 1.875rem/30 px, 1.15, -0.015em): the page's `h1`, and the entry's title in the editor header.
- **Title** (600, 1.125rem, -0.01em): `h2`, panel and dialog titles; `h3` 1rem/600, `h4` 0.9375rem/600.
- **Body** (400, 0.9375rem/15 px, 1.5): everything else; ledes at 1rem in `--text-2`, at most 74ch.
- **Field** (400, 1rem/16 px): text in inputs (also keeps iOS from zooming); field labels 15 px/600.
- **Label** (600–700, 0.84375rem): section titles, table headers and `h5`, in `--text-2`/`--text-3`.
- **Token** (600, 0.75rem): badges, chips and locale tokens.

### Named Rules
**The Sentence Case Rule.** No label is set in capitals: table headers, section and group headings, the diff's sides.

## Layout

A 4 px grid (`--space-1`…`--space-9`: 4, 8, 12, 16, 20, 24, 32, 40, 56). Gaps inside a control 8 px, between fields
16–20 px, page padding 32 px, panel padding 16 × 20 px.

- **The frame** (`components/Shell.tsx`) is three parts. **The panel** (`FramePanel.tsx`, `.side-panel`) is 340 px (`--panel-width`)
  on `--surface` with a hairline: its tabs, the chosen one's content, and a foot with the other sections and the person. **The stage**
  (`Stage`, `.stage`) holds the page, whose column is at most 1160 px (`--content-width`). **The bar** (`Bar.tsx`, `.bar`) is 60 px
  (`--bar-row`) along the foot of the window: the panel's button, the address, the page's modes, its save state, the working-in
  switch and its main action. `--bar-height` is the height the bar has now, which `Bar.tsx` measures, without the safe area. The window scrolls; the panel and the bar are fixed, because the browser scrolls the page to a sticky
  control that gets the focus. `.app[data-layer]` is `shared`, `changeset` (a 3 px teal edge on the bar) or `closed` (a 3 px amber edge,
  and an alert line over the bar).
- **The panel's place:** beside the page from 1180 px (`PANEL_BESIDE`), over it with a scrim below that,
  and over all of it at 820 px. From 1180 to 1339 px with the panel open, pages have 840 to 1000 px and take the smaller window's
  spacing. A page's own two-column layouts go by the room they have (container queries), not by the window.
- **A page that fills the window** ends at the bar: `100vh` less `--bar-height`. What floats over a page (a menu that opens
  downwards, a popover) asks `stageBottom()` in `frame.tsx` where the page ends.
- **What a page puts in the bar:** `<BarSlot place="modes">`, `<BarSlot place="state">` (a `.bar-state`: a 16 px icon and a word) and
  `<BarSlot place="action">`, at most one main action. **The bar's size follows its own room in rem** (`data-size`: wide, medium, rows, small,
  phone, narrow, tight), so larger text makes it smaller. At `rows` the modes are a row over the rest. The page's name gives way before the
  layer's.
- **What a page puts in the panel:** `<PanelSlot place="site">` or `<PanelSlot place="today">`, at the top of that tab.
- **A low window** (560 px high or lower): the panel scrolls as one, its tabs staying at the top. Above that the assistant's
  conversation is at least 180 px high, and its tab scrolls when the rest doesn't fit.
- **A notice about the person** (`.roles-notice`: roles that don't count now) sits above the page and scrolls
  away with it, since what stays in view takes the page's room in a small window. Where the entry fills the window,
  it keeps that height under the notice and the window scrolls past it.
- **Focus stays clear of what stays:** `scroll-padding` on `html` covers the bar, by `--bar-height`.
- **A phone's bar** (`small` and below) is one line: the panel's button, the page's name over where edits go (one press for both, the
  "Edits go to" hidden visually), **Edit** as one button (`.bar-mode`, filled while on), the main action and "…" with the rest. Words have a
  short form (`.bar-short`), and a save state is its icon. On the narrowest, the name has a row of its own.
- **Phone (820 px and below, or a coarse pointer):** targets are 44 px and inputs 16 px, or iOS zooms the page. The page is first, with the
  panel closed. A dialog's buttons stay at its foot. `index.html` asks for the whole screen (`viewport-fit=cover`), so the bar, the
  panel and the stage keep clear of the safe areas.
- **Room for the keyboard:** `components/keyboard.ts` puts `--keyboard`, `--visible-top` and `data-keyboard` on the root element. What is fixed
  at the window's foot stands on `--bar-top`, never on 0. The panel's foot is hidden while something is typed.
- **Low windows** (`data-low`: under 360 px in sight): heads and tools scroll away with the content instead of staying, so what is written has the room.
- **The Site tab** (`pages/content/SiteTab.tsx`): the switcher and New content on one 40 px line, a small heading with **Organise** at its
  end, the page tree, a hairline, then **Also on the site** as 36 px links. On the stage the same tree has column headers (Page, Locales,
  On the site, Edited by) in one hairline panel.
- **The entry on the stage** (`editor/EditorStage.tsx`, `EditorDrawer.tsx`, `EditorBar.tsx`): the page fills the window down to the
  bar, with no border, header or toolbar. `data-stage` says what is there:
  - **page**: the site's own page on `--canvas`.
  - **file**: an asset's file on `--canvas`, its focal point's controls under it.
  - **document**: write mode on `--surface`, centred, with lines of at most 640 px and text of 1.125rem.
  - **form**: a centred column of 780 px (1080 px beside another language) under the page's `h1`.
- **The drawer** (`.editor-drawer`) is `clamp(380px, 36%, 460px)` on `--surface` with a hairline, beside the stage from 821 px and over it
  below. It scrolls on its own; its head (name, type, close, tabs) stays.
- **The bar's joined control** (`.bar-segments`): one edge around the modes, the chosen one filled with
  `--bar-ink`, the words in the bar's own colour, so it is the lightest part in dark too. Beside it stand icon buttons of 40 px. The main action is the one filled button; a problem is amber
  (`.bar-fix`), and nothing to do is a text with a check mark, never a disabled button.
- **The strip** (`.editor-strip`) over the bar holds what the person must know now, one notice per line. The note about approval (`.approval-note`) has its icon in `--cs`.
- **The text's tools** (`.editor-tools`) are a row of one height under it, right over the bar: 47 px, 53 px under a finger. It keeps its room without tools and then holds a hint in `--text-2`. On a phone it is
  52 px in the bar's own colours, and there only with the tools.
- **An earlier version** covers the stage, which stays loaded behind it. A line over the bar (`.version-note`) says which it is, and the bar has the steps, the view
  (Page, Text), **Back to the draft** and **Bring back**.
- **The preview at real widths:** desktop 1280, tablet 768, phone 390 px, scaled to fit and saying so ("1,280 px · shown
  at 68%"), never an in-between width.
- At 820 px a list's table becomes one panel of stacked rows (each row its labelled values, apart by hairlines); at
  760 px the `h1` drops to 1.375rem; at 560 px the conflict boxes stack. Other steps in use: 1080/1100 and 860 px.

## Elevation & Depth

Mostly flat, with a hairline lift. Depth is a white panel on the cool ground plus a border; shadows are faint and grow
only for what floats.

### Shadow Vocabulary
- **Hairline lift** (`--shadow-sm`: `0 1px 2px rgb(27 24 36 / .06), 0 1px 1px rgb(27 24 36 / .03)`): buttons.
- **Panel** (`--shadow`: `0 2px 6px rgb(27 24 36 / .06), 0 8px 24px rgb(27 24 36 / .06)`): panels and cards.
- **Float** (`--shadow-lg`: `0 12px 40px rgb(27 24 36 / .18), 0 2px 8px rgb(27 24 36 / .08)`): popovers, menus and dialogs. Under it, `--overlay` (`rgb(23 18 31 / .45)`, dark `rgb(0 0 0 / .6)`) as the scrim.

### Named Rules
**The One Layer Rule.** Never a card inside a card: a section inside a panel is a hairline divider (the editor's form
sections are flat, divided by `--border`).

## Shapes

Gently rounded, never pill-shaped except for people.

- **4 px** (`--radius-sm`): badges, chips, locale tokens, checkboxes, menu items, inline code.
- **6 px** (`--radius`): buttons, inputs, selects, the working-in switch, notices, nav links.
- **10 px** (`--radius-lg`): panels, popovers, dialogs.
- **Round**: avatars and the mark (the berry); the changeset badge's 7 px dot.
- Borders are 1 px hairlines; a notice has a 3 px edge in its tone on its start side; the bar a 3 px
  inset edge in a changeset.

## Components

Built on React Aria Components behind the admin's own building blocks (`components/ui.tsx`), styled through React
Aria's `data-*` states (`data-hovered`, `data-pressed`, `data-focus-visible`, `data-selected`, `data-invalid`).
Icons are stroke drawings in inline SVG (`components/icons.tsx`, the toolbar's in `editor/richtext/icons.tsx`), sized
by the text, `spark` among them.

### Buttons
- **Shape:** 6 px, 38 px tall (32 px `button-sm`), 14 px sides, 600 weight.
- **Primary:** violet fill, white text; one per view.
- **Secondary:** white with `--border-strong` and the hairline lift. **Quiet:** no frame until hovered, `--text-2`.
  **Danger:** red text on white with `--danger-line`, `--danger-soft` on hover.
- **States:** hover `--hover` (primary `--accent-solid-hover`), pressed `--surface-3`, disabled at 0.55 opacity,
  pending with a spinner. Colour transitions 120 ms.

### Badges, chips and tokens
- 22 px, 4 px corners, a soft fill and the tone's ink, 12 px/600; tones accent, changeset (with its dot), success,
  warning (amber with its line), danger. No pills.
- **A matched list** (`.matched-hint`, `.matched-limit`, `.matched-undo-texts`): one list in every language, each with its own texts. Another language's text sits under an empty field in `--text-2`, with the language's name in `--text-3` 600; the reason a language-limited grant cannot add, move or remove items and Undo's note about texts gone empty sit in an attention wash (`--attn-soft`, 3 px `--attn` edge). The locale menu marks a language with missing texts by an amber badge (`.locale-missing`) and the switcher by an alert icon in `--attn` (`.locale-missing-mark`); the publish dialog's language choice is a fieldset (`.publish-languages`) with a checkbox per language and the left-out ones' reason beside them. Colour never carries it alone: every state has its words.
- Restricted: a 14 px lock in `--text-2` (`.restricted-mark`) where a row is tight (the tree; its words are
  visually hidden and its title), a neutral badge with the lock and who reads it (`.badge-restricted`) where there is
  room (the media library), and the lock with "Only Members" beside a field's label (`.field-visibility`). A visibility
  change in a review is amber like a move (`.badge-visibility`); a widening sits in a warning notice.
- **A role's limits** (`.role-limits`): after the role in a People chip (`.role-chip[data-limited]`), in
  `--text-2`; the roles dialog lists limited grants as `.grant-item` rows (role, limits, Remove) above `.grant-form`, a
  fieldset with the role, site and page selects in one wrapping row and the type and language checkboxes in columns.
- **A site's mark** (`.site-mark`, `SiteMark.tsx`): the site's favicon on a `--surface-2` tile with a hairline, else its
  letters (one, or two for a name of two words; bold) on its tint, in the same box, so nothing moves when the favicon
  loads; decorative (the name is beside it). 44 px on a site card (`-lg`, 6 px radius), 28 px in the switcher (`-sm`,
  4 px), 15 px in a chip (`-chip`, 19 px wide with two letters). All sites has a neutral tile with the `site` icon.
- **A site** (multi-site, `.chip-site` in `.changeset-sites`): the plain chip with the site's mark before the site's name,
  one per site a changeset touches (4 px apart; in a row's meta line it is as quiet as the type); "Shared" for an entry
  of no site, without a mark. Only with more than one site. A changeset whose sites have no preview address says so
  in Preview's place as small muted text (`.review-no-preview`).

### Panels
- White, 1 px `--border`, 10 px, `--shadow`; a header row with a 28 px icon tile and a hairline under it.
- **A site card** (Content under All sites, `.site-card` in `.site-cards`, a grid of cards at least 320 px wide): a
  panel with 20 px padding; the site's 44 px mark before the name (18 px bold) and host
  (`--text-2`), the locales as `.locale-status` tokens on the right; the root page in a `--surface-2` well with a 30 px
  icon tile; a badge for what waits for review (accent with the review icon, else neutral); the primary Open in a footer
  under a hairline, pinned to the card's foot so cards in a row line up. In the panel, a `.side-panel-note` says
  where the site's own items went.

### The page tree
`PageTree.tsx`, `.content-tree-panel` in the panel and `.content-tree-stage` on the stage.
- **A row** is 36 px in the panel, 40 px on the stage and 46 px at 820 px and below or with a coarse pointer. It never wraps in the panel. A
  level steps in 20 px (24 px on the stage).
- **Telling rows apart:** a 1 px line in `--control-border` (3:1) runs down from each page to those under it. A page that holds others has a
  folder icon in `--accent` and a 600 title; a page that holds none has a page icon and a 400 title. A page that isn't on the site is
  in italics with a crossed ring. No row is told by colour alone.
- **The open page** is filled with `--accent-solid`, its text, marks and actions in the ink on it. Only one row is filled.
- **Marks** (`.tree-mark`) are 22 px squares at the row's end: a pencil on the amber of a shared draft, layers on the changeset's teal, and
  plain locks and rings. Their words are visually hidden and in the title.
- **Actions** (`.tree-act`, 28 px, 34 × 44 px on touch) take their room when the row is hovered, focused or open. With no hover only the
  "…" menu shows, always.
- **A folded page with the open one under it** has the `--accent-soft` fill and a 1 px `--accent` line around it, weaker than the open page's own.
- **The rest of a level** is one line in `--accent` with the list icon ("All 2,140"), and under it a 12 px line in `--text-2` while part of
  the level isn't read.
- **The foot** (`.tree-foot`) sticks to the lower edge of what scrolls. It holds a notice (a refused move, a move recorded in a new
  changeset) with Close, at most 40 % of the window high, and the line of help (`.tree-help`) while a page is cut or dragged.

### A list's filters (`ListPanel`)
In the Site tab under Find, in the place of the pages: the way back to them in `--accent`, the list's name (`--text-lg`), then its filters 16 px apart with their labels above, the search first.

- **The main filter** (`PanelChoice`) has every choice in sight as 36 px rows (44 px under a finger). A known count follows in `--text-3`. The chosen one is on `--accent-soft`, 600, with a check mark: the full
  `--accent-solid` is for what is on the stage. The others are as wide as the panel.
- **Right under the name** is how many the list shows, a live region, then how many filters are set (600) with Clear filters. They are never below the filters, where a low window hides them.
- **Over the page**, the search is the first control and has the focus, the way back to the pages comes last, and Show the list sticks to the panel's foot. On the stage, a secondary **Search and filter** button (**Filters** without a search) has the number set while the panel doesn't show them.
- **Nothing matches** (`NothingMatches`) has Clear filters, and Find “…” everywhere for a searched entry list.

### The asset library and its picker
- **Cards** (`.asset-card`) are 196 px or wider, two in a row on a phone: a 4:3 thumbnail, name, facts, status.
- **The picker** (`.asset-picker`) covers the window with the library, filters and a bar: what the asset is for over what is chosen, Upload, Cancel, and
  **Use picture**, the one filled button. While the field can't be written the bar says why, and it is off. A chosen card has a 2 px `--accent` line and its text on `--accent-soft`.

### A document (`DocumentPage`)
- People, Statistics, System, the person's settings and the schema plan: the section's tabs (`DocumentSection`), then one `h1` with its state as a badge beside it, a lede in
  `--text-2`, and the parts as cards (`DocumentPart`, an `h2` in each, with its state and its own buttons on that row) or a table card, never a card in a card, `--space-5` apart. A name that leads to its page is a link in `--accent`, underlined. Tabs and page are at most `--document-width` (960 px).
- The main action is a `BarAction` in the bar. Buttons on the page are secondary, and danger ones come last.
- `Read` shows what loads, failed or is there; `EmptyDocument` and `NoAccess` say why there is nothing, in a card with an icon.

### Inputs / Fields
- **Style:** 40 px, 6 px, 1 px `--control-border`, white, 16 px text; label 15 px/600 above, description in `--text-2`,
  a red `*` after a required field's label and a 16 px grey globe after a shared (invariant) one's, explained by
  `.form-legend` above the form and said in the field's `aria-describedby`; in a language other than the site's first,
  a writable shared field has "Shared by all languages" beside its globe (`.field-shared-text`, 12 px, `--text-3`),
  always, so focus changes nothing. It stays on the head's one line: in a head too narrow for it, and in write mode's
  empty picture place, the globe is alone. The full sentence is the globe's title. No "Optional".
- **Focus:** violet border, a 2 px violet outline and a 4 px `--accent-soft` halo. Focus never changes what takes room:
  a message or hint that shows on focus or on leaving a field has its room beforehand (the rich text's `.rt-hint` at
  `opacity: 0`, the slug's `.field-local-error-held`).
- **Reached field** (from the preview or Go to field, `.form-field[data-target]`): a 3 px `--accent` edge in the
  panel's gutter and a 7 % `--accent` wash across the field to the panel's edges (to a list item's edges inside one),
  until focus or a click leaves it. A group editor's group takes the focus, without a ring of its own. A list item reached
  for a problem of its own (`.item-card[data-target]`) has the edge on its card, and its toggle takes the focus.
- **Edited on the page** (M17-C, `.form-field[data-on-page]`): the reached field's edge and wash while the preview's page
  edits the field in place, and `.field-on-page` beside the label (the preview icon and "Being edited on the page" in
  `--accent`, `--text-xs`, medium).
- **A list item's own problem** (a component of a type its list doesn't take): the core's words under the card's head
  (`FieldProblems`, `.field-problems`), in sight while the card is collapsed, the card's border in `--danger`
  (`.item-card-invalid`), and the toggle described by it.
- **Error:** red border and halo, the message under it (`FieldError`). **Disabled:** `--surface-2`, `--text-3`.
- **Rows render when their own value or shared state changes:** `FieldRow` and list items compare their value, place and
  `sameFormShared` before rendering, so a key press never repaints the whole form. An editor that reads another field's
  value subscribes with `useFormValueAt` (the slug reads its title, the blob editor reads its alt text). A folded list
  item stays mounted, hidden, so half-typed text, uploads and nested folds survive.

### Notices
- A tinted box in its tone (success, warning, danger, info) with a 3 px edge; words stay in ink, the title takes the
  tone.
- A problem list puts problems 16 px apart, each problem's hint 4 px under its own message (`--space-1`, `--space-4`).

### Navigation
- **The panel's tabs** (`.panel-tabs`): one control on `--surface-3`, the chosen tab raised on `--raised`; the drawer's `TabBar`
  with the same keys.
- **The assistant's mark** (`.waits-mark`): on its tab, and on the panel's button while the panel is closed. 18 px round and amber
  with "?" for a question or "!" for a turn that didn't finish; a 10 px dot for an answer, violet on the tab and `--bar-ink` on the bar.
- **The panel's links** (`.nav-link`): 40 px (44 px on a phone), hover `--hover`, the current one filled `--accent-solid` with
  `--on-accent` and 600; smaller and in one row in the foot.
- **The bar's address:** steps in `--bar-dim`, the current one in `--bar-ink` 600, cut with an ellipsis.
- **The drawer's tabs** are the panel's control; a problem count is an amber token.

### The working-in switch (signature)
- "Edits go to **{layer}**" in the bar, 40 px, 6 px. Shared draft: a `--bar-line` edge. A changeset: `--bar-cs-soft` with a
  `--bar-cs` edge, an agent's changeset with the spark. Closed: `--bar-attn-soft` with the alert icon. Its menu opens upwards. Its words are its
  accessible description. A document has no switch and no teal edge (`data-plain`): what is changed there is changed at once.

### Popovers, menus and dialogs
- White, 10 px, `--shadow-lg`; items 36 px with 4 px corners, focused on `--hover`, a violet outline when focus is
  visible. Modals over `--overlay`.
- **A long dialog** (`.dialog-long`, Publish… for a changeset): its list scrolls and its buttons stay at the dialog's foot,
  over a hairline.
- **The publish dialog** (`.publish-dialog`, wide and long): rows (`.publish-row`) between hairlines, each a tick with the
  title at `--weight-medium`, then its type, state and last editor in `--text-3` under it, past the tick. What publishing a
  ticked row does is a `.publish-facts` box, and its problems a warning notice in the row. The opened entry is first; the
  lists under it have a 600 heading. A row that stops the publish stays
  ticked, with "Untick it to publish the rest" last in its notice. An entry that needs another one says which, linked, with a
  small **Tick both**, as wide as its words, where ticking that one would do. What stopped a step is at the top. The primary button is last and counts what is
  ticked; on a phone the buttons widen to fill their lines. Schedule and Ask for approval replace the list, with Back in
  Cancel's place.
- **A date to schedule for** (`.schedule-date`) has its weekday in `--text-2` beside it.
- **A page is never wider than the window.** A grid that holds a person's content gives its columns `minmax(0, 1fr)`, and code in
  a change wraps: a phone widens the whole page to the widest line, and a dialog then opens in the middle of that, out of sight.
- **A link handed to you** (`HandedLink`, People's invitation and recovery links): shown once in the dialog that made
  it, in place of its form. The URL in a read-only `.input` (mono, `--text-sm`; focusing selects it) beside a secondary
  Copy button that turns to Copied with a check; a status line under it says Copied, or that the field is selected to
  copy by hand when the clipboard refuses. Then until when it works, and a warning notice that whoever opens it signs in
  as the person. The dialog's only action is then Done.
- **A secret shown once** (`SecretDialog`, a new webhook's signing secret): `HandedLink`'s field, Copy and status line,
  with one action, "I have copied it".
- **The System section's dialogs** (`SystemDialog` in `pages/system/Webhooks.tsx`): the People dialogs' frame; a
  destructive one (a job that removes data, Skip, Forget) is an alert dialog with a danger action. Wide (`.modal-wide`)
  for the webhook form and a job with input. A JSON editor is the plain textarea in `--font-mono`, its refusal under it
  as any field's.
- **The event picker** (`.event-picker`): one fieldset; each group (`.event-group`, a hairline box) titled in `--text-2`
  600, its prefix's `*` pattern first, then the types in a grid of columns at least 16 rem, each with its name after it.
- **A choice of how something reaches a person** (`DeliveryChoice`): compact radio cards (`.radio-card.radio-compact`)
  under a field label, each with its consequence as the description.

### The assistant's panel
- **The tab** (`.assistant[data-variant="tab"]`): it fills the panel's Assistant tab, the conversation scrolling and the box under it.
  Its head is New conversation (quiet) alone, since the tab names it and the panel closes it.
- **The changeset card** (`.assistant-changeset`): a 3 px edge in the changeset's colour (`--cs`, as the working-in
  switch), its title in ink 600, the count in `--text-2`, Open and Preview as small buttons.
- **The log** (`.assistant-log`, `role="log"`): the person's messages right-aligned on `--accent-soft`; the assistant's
  text as rich text, flush left, an external link's host after its text (`.link-note`); tool rows (`.assistant-tool`) in `--text-sm` with an outcome icon, the entry as a link;
  a refusal or an expired confirmation in `--attn`.
- **The confirmation card** (`.assistant-confirm`): `--attn`'s edge, the dry run as a short list, Apply (primary) and
  Don't.
- **The box** (`.assistant-compose`): a textarea in a bordered box that takes the focus ring, the keys and the budget
  left under it in `--text-3`, Send or Stop at its end.

### Pointing for the assistant
- **Pointing** (`.assistant-pointing`): a dashed `--accent` line on `--accent-soft` with the `point` icon, the hint and
  Stop pointing. On a phone the panel gives way to the page and keeps this line alone; **Point** is a small quiet button with the `point` icon above the box.
- **The pointed chip** (`.chip.assistant-pointed`): `--surface-2` with `--border-strong`, the `point` icon in `--agent`,
  "*Field* on *Title*" and a 28 px remove button. The person's message
  repeats it above its text (`.assistant-person-pointed`, `--text-xs`, `--text-2`).
- **Work in** (`.assistant-work-in`): a select under the welcome, its consequence under it in `--text-xs`.

### A field over the page
One surface in three places, over the stage (`editor/surface/FieldSurface.tsx`). Its parts are always the same:
the name (`.field-surface-title`, `--text-md` bold) with **All of {list}** (`.field-surface-crumb`, `--accent`) above it and
**All fields** as an icon at its end; the form's own rows; a foot with the save state, **Undo changes** (quiet, only
once something changed) and **Done** (primary). A single field's label isn't repeated under the name.
- **The popover** (`.field-popover`): `--surface`, `--border-strong`, `--radius-lg`, `--shadow-lg`, 360 px, 520 px for
  formatted text and lists (`.field-popover-wide`), 14 px from its region with an arrow at it, 12 px from the window's edge.
  z-index 40, under modals (50).
- **The dialog** (`.field-dialog`): the modal overlay and frame with the same parts, for a region with no room beside it.
- **The drawer** (`.field-drawer`): under 760 px, and on a phone on its side. 16 px top corners, a 28 px handle that is a
  button across the width, and Done in its head, where a thumb reaches it over the keyboard. The page ends where the drawer starts
  (`--field-drawer`), and the bar waits under it. At most half of what can be seen, more by its handle. It slides in 0.2 s, not when it takes
  another field's place, and not with reduced motion.
- **The question** (`.field-surface-question`): takes the foot's place, never a second dialog; the safe answer is primary and
  has the focus: Keep changes after Escape, Continue editing where what was typed isn't finished.

### Write mode
One document straight from the model (`editor/write/WriteDocument.tsx`): it reads as a page, not a form.
- **The title** is a borderless input at 2rem semibold, **the subtitle** 1.1875rem in `--text-2`; both show their
  placeholder in `--text-3` and focus as a ring a little way out, never a box. Neither shows its label (it stays for
  screen readers).
- **Chips** (`.write-chip`) under them: pills at least 32 px high, `--text-sm`, the label in `--text-2` and the value in
  `--text`; empty, the label alone with a plus. A 1 px `--border-strong` line between groups. Open, `--accent-soft`. A
  field with a problem shows the warning mark. The popover reuses the field surface (`.field-surface.field-popover`),
  420 px, with the name and Done.
- **Places** after the first long one carry a quiet label (`--text-sm`, `--text-2`). Rich text sits on the page, its
  toolbar without a box, at full contrast (never dimmed: its labels would fail AA). A component list's items are blocks with their type in `--accent`, and the
  list ends in a line with a dashed underline (**Add to {label}**). An empty picture is a dashed `--radius-lg` box on
  `--surface-2` saying what it is. A chosen one has its name and facts under it, never beside it.
- **Back to where you were**: a pill in `--text` on `--surface` at the document's foot, sticky, with **Esc** as a `kbd`,
  only while there is somewhere to go back to.
- **The `/` and `@` menus** (`.slash-menu`, every layout): one listbox at the caret, `min(340px, 100vw - 16px)` wide and
  at most 380 px high, the popover's surface, shadow and radius; groups with a small heading ("In the text", "Elsewhere
  in this article"; for `@`, "Entries"), each item an icon in a 28 px tile, its name and, quieter, its shortcut or where
  it lands (for an entry, its type and address); the active one on
  `--accent-soft`. A shared-draft-only entry carries the "Shared draft only" chip and why it is added on choosing. A failed search or refused add is in `--danger`. z-index 60, over a chip's popover.
- **The link picker** (`.link-picker-place`, every layout): the popover's surface, border, radius and shadow, 400 px, under the chosen
  words or over them where there is no room. Its heading (`--text-md`) names the words, or where the link leads in bold.
  Then one box, the pages found (rows of at least 44 px, the active one on `--accent-soft`) and **Options**, closed at first. Where the
  field over the page is a drawer, it is a sheet from the bottom like it: 16 px top corners, 44 px controls, inputs
  16 px. The page scrolls the words to just over the sheet, and what is under the box scrolls inside it. Under 400 px (the keyboard is up,
  or the screen is low) the sheet is compact (`data-compact`): a heading of one line with **Remove link** in it, no label to be seen, and the box and two
  results in view. When someone else changed the words, a message and **Close** take the box's place. z-index 50.
- **The chosen words** (`.rt-chosen`) keep a mark while the picker is open and has the focus; a bare caret shows as a line.
- **The text's tools** (`.rt-toolbar`) are in the strip over the bar, where undo stays at the end (`.rt-group-history`), or in the text's field in a drawer or a dialog. **Same as on the site** (`.tools-on-site`) is
  `--text-2`, and **Changed** is `--cs-ink`. On a phone, or under a finger, they are 44 px on one
  row that scrolls sideways.
- **Insert points** between list items: a hairline with a round plus at its middle, shown on hover only; from the
  keyboard, the item's More menu (Add above, Add below).

### The review
A changeset on the stage (`pages/review`), in the same frame as everything else. **Before is amber and dashed, After is teal and solid**: the labels
(`.compare-frame-before`, `--attn`; `.compare-frame-after`, `--cs-ink`) match the outlines the site's overlay draws, so the pair reads the
same in the frame and around it.
- **The panel** (`.review-panel`) has the Today tab to itself: the way back, the title with its badges, the problems, then the entries (`.review-entry-row`: a tick, a
  600 title, its type and badges). The open entry lists its changes, 32 px each (44 px under a finger), the current one on `--accent-soft`. The foot stays in
  view with **Reviewed, next entry** and a switch for the wording of the changes.
- **The bar** has the steps (`.review-steps`: previous, *2 of 5*, next), how the entry shows (Page, Side by side, Text and page, Text), a **Display** menu, the
  main action with at most one beside it, and "…".
- **Two pages** (`.compare-frames`) are `--radius-lg` cards with their label and address in a head of one line, so both frames are as high. Below
  1100 px there is **one page at a time**, which fills the stage under a line with Before and After.
- **On a phone** the steps and Before, After and Text are a strip over the bar, and the bar says how far the review has come where edits otherwise go.
- **The text** (`.review-text`) is a column of 88 characters. Every field has padding, so the 2 px `--accent` ring on the current change moves nothing. A
  table row is outlined, never filled, so its red and green stay.
- **A missing side** is a dashed `--surface-2` box with its reason (`.compare-placeholder`).

### An address's way (Redirects)

`AddressTrace` is a panel with the answer as its heading and an ordered list of steps: a 30 px dot per address, joined by a hairline, with
the address in the monospace face and what happens there in `--text-2`. The last dot carries the outcome in shape and colour: a check on `--success-soft`,
a warning on `--danger-soft`, neutral for another site. What can be done about it sits under a hairline at the end. A form that adds a
row opens inside the table's card, on `--surface-2`, never in a dialog; addresses are monospace wherever they stand (`.redirect-path`).

### Charts (Statistics)
`components/Charts.tsx`, drawn as SVG attributes and classes (never a `style`), in one tone (`.chart-people`, `.chart-ai`).
- **The line** (`LineChart`): a 2 px line over a faint fill, three hairline gridlines with whole numbers in `--text-3`, three or four
  dates, the last day a dot. A day a page was published is a dashed upright with its word above. The pointer or the arrow keys
  choose a day, read out in words; **Show as table** under it swaps the drawing for the days in a table.
- **The spark** (`Spark`): the same line without axes, in a list's row; `aria-hidden`, with the change in words beside it.
- **The bars** (`Bars`): a name, what it means in `--text-3`, its number at the end, and an 8 px bar on `--surface-3`.
- **A figure** (`.stats-figure`): one large number in tabular figures, its unit in words, and the change under or beside it, neutral
  whichever way it goes: a fall isn't an error.
- **A finding** (`.stats-finding`): its count with the unit under it, what it is and why, then one secondary button and a quiet **Dismiss**; on
  a phone the buttons go under the words.

### The toast
`components/Toast.tsx`, `--surface` with `--shadow-lg` at the foot of the page, over the bar and the notes on it: what was just done, one action, and a
close button. It never leaves by itself and there is one at a time. Use it where there is something to take back (**Undo**), and where
the publish dialog is done: that it is live, or which changeset the work went to (**Open the changeset**).

### Diffs
- **Rich text inline** (`.rich-diff`): one column on `--surface`. Inserted words are `<ins>` on `--added`, underlined in
  `--added-line`; deleted words `<del>` on `--removed` in `--text-2`, struck through in `--removed-line`; each announces
  "inserted:"/"deleted:" from `data-mark` out of sight. A block added or removed whole keeps the diff's 3 px edge
  (`.block-added`, `.block-removed`); an edited block shows its words in its own element (`.block-edited`); runs of unchanged
  blocks fold into a quiet `<details>` (`.block-same`). An inserted or deleted hard break shows `↵` in its inset box and
  names "line break" for assistive technology; newlines inside changed code show the same `↵` and hidden words while keeping
  the newline, and an edited code block is one `<pre><code>` without inline-code chips on its lines. Laid-out tables and
  lists pair changed cells/items: tables use auto layout with a 9 rem minimum column width inside a keyboard-reachable
  `.diff-table-scroll` region (a 2 px `--focus` ring on focus), so words aren't broken and the box scrolls instead of the
  page at 320 px. Kept words whose formatting changed get
  `.diff-mark-change` (dotted underline and 1 px amber box, in shape as well as colour) and a `.diff-change-note` label in
  `--text-2` ("Formatting changed").
- **Where a link goes** (`.link-note`, `ReviewText`; after an internal link field's entry too): in parentheses after the link's text, `--text-sm` in `--text-2`, upright and
  regular whatever the text's marks; inside `<ins>` or `<del>` when the link went or came whole (a changed link target is
  deleted and inserted with both addresses), and shown in paired cells and list items and on whole blocks, rows and items too.
- **Thumbnails** (`.diff-thumb`): 96 px beside a file's facts (`.diff-file`) or an asset's title, file name and size
  (`.diff-asset`).

## Do's and Don'ts

### Do:
- **Do** take every colour, space, radius and shadow from the tokens in `styles.css`; add a token (in both dark blocks,
  and in `pages.css` if the host's pages draw it) before using a new value.
- **Do** add a new ink/ground pair to `test/tokens.test.ts` (text 4.5:1; control edges and focus 3:1, both themes).
- **Do** show focus with the 2 px `--focus` outline at 2 px offset (`--bar-focus` on the bar); every Tab stop shows
  a ring and is on screen.
- **Do** keep targets at least 24 px (WCAG 2.5.8); the whole label of a checkbox is its target.
- **Do** give motion a reduced form: `prefers-reduced-motion` cuts every transition and animation to 0.01 ms and stops
  the spinners.
- **Do** set computed geometry from JS as custom properties through the CSSOM (`el.style.setProperty("--fx", …)`, as the
  focal point and the preview's scale do), read by rules in `styles.css`.
- **Do** take every word from `src/i18n/en.ts` and `nb.ts` and lay out for Norwegian, which runs longer: let labels
  wrap or ellipsize, never fix widths to English.
- **Do** write request (forespørsel) for a changeset and draft (utkast) for the shared draft. What is in a request is its
  edits, never a draft, and Draft is never an entry's status (Not published).
- **Do** give every new component stories in a `*.stories.tsx` in its own folder (every variant and state, long
  Norwegian text); `test/story-coverage.test.ts` fails otherwise, and the `test/stories*.test.tsx` files run axe on each story
  in English/light and Norwegian/dark.

### Don't:
- **Don't** give a changeset, an agent or a person a colour of their own (a site's tint is only its mark's).
- **Don't** write a `style` attribute or inline `<style>` (the CSP blocks them; TipTap is made with `injectCSS: false`).
- **Don't** put a card inside a card, or set labels in capitals.
- **Don't** use the berry anywhere but the mark, or teal for anything but where edits go.
- **Don't** show the preview at a width the site wasn't designed for.
- **Don't** use emoji or icon fonts for icons; draw them in `icons.tsx`.
