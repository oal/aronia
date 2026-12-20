# Write mode, the / menu and placeholder hints

Faster creating in the admin's entry editor. Decided with the maintainer on 2026-12-20 after two rounds of prototypes; the final
prototype is a single HTML file (see "References"). This plan is the brief for the implementation; keep it in step if a
decision changes while building, and say why in the PR.

## What we're building

1. **`[Display(Placeholder = "…")]`**: a hint for an empty field, beside `Description`, translated the same way (the model's
   label files, en/nb). The admin shows it in every editor that has an empty state (inputs, textareas, rich text's empty
   paragraph, write mode's places).
2. **The `/` menu in rich text** (every arrangement, not only write mode): typing `/` at the start of a line or after a space
   opens a filtered menu of what the field's `allow` permits (headings, lists, divider, table, …) and its components;
   arrows, Enter/Tab, Escape; typing filters. Markdown input rules (`## `, `- `, `1. `, `> `, `---`) work and are said out loud
   (a hint under the field, and the menu items' hints).
3. **Insert anywhere in component lists and object lists** (every arrangement): a new item can be added between any two
   items, not only at the end. Pointer: an insert point between items (shown on hover). Keyboard: "Add before" / "Add
   after" in each item's menu, so the list doesn't gain a tab stop per gap.
4. **Write mode**, a third arrangement of the entry editor for types marked **`[WriteMode]`** (no arguments). The entry is laid
   out as one document straight from the model, with **no main field**:
   - **Every field without a `Group` is a place in the flow**, in the form's order (`[Display(Order)]`, then declaration
     order; hidden fields left out). The first place, when it is a text field, is the **title** (large); a text field right
     after it is the **subtitle** (lede style). Rich text is written in place; a `Components` field is built in place as
     blocks; a single `Component` is a block or "+ Add {label}"; an asset is a picture or "+ {label}"; any other kind is
     the field's normal editor with its label. Places after the first rich-text or component-list place carry a quiet label
     (label and description).
   - **Every field with a `Group` is a chip** under the title and subtitle, gathered by group in group order (Details, then
     SEO, …). A chip shows the label and a short value ("+ Author" when empty) and opens the field's own editor in a popover.
   - **The `/` menu reaches other places**: "In the text" (the field's own blocks) first, then **"Elsewhere in this
     {type}"**: each other component list's allowed types, an empty single component, asset places, and grouped
     reference fields (which open their chip). Each item says where it lands. Choosing one goes there (a new list item is
     added at the end of that list with the caret in its first text field) and shows **"Back to where you were" (Esc)**,
     which returns the caret to the exact spot it left (a ProseMirror bookmark for rich text).
   - **A component list place** shows its items as blocks (text fields edited in place, other fields as in the form), insert
     points between them, and a last empty line: `/` there opens the list's types (then elsewhere); plain text typed there
     creates an item of the list's **text-like type** when the list allows exactly one (a component type whose only visible
     field is rich text or multi-line text), with the typed text moved into it; otherwise typing filters the menu.
   - **Enter** in the title or subtitle moves to the next place; ArrowUp at the start of a place moves back.
   - **The build check** (a new generator diagnostic, the next free `ARN` number): `[WriteMode]` on a type with nothing
     outside a group to write in (no ungrouped text, rich-text or component-list field). Only on entry and page types.

Out of scope (file follow-up issues on oal/aronia, generic wording): placeholders for empty fields on the rendered page
(the opt-in adapter helper shown in the first prototype's demo); `[WriteMode]` in the template's blog starter; `@`
mentions; starting content per type.

## How it fits the code

Read `AGENTS.md` first; the rules there win over this plan.

### Model, generator, manifest (C#)
- `src/Aronia.Abstractions/Attributes.cs`: `WriteModeAttribute` (class, entry and page types) and
  `DisplayAttribute.Placeholder`.
- `src/Aronia.Generators` (`ModelParser`, `ModelGenerator`, `LabelFiles`, `Diagnostics`, `AnalyzerReleases.Unshipped.md`):
  the manifest gains `writeMode: true` on a type and `placeholder` on fields (entry, component and object fields alike),
  translated through the label files exactly as `description` is. Placeholder is admin metadata: it must not reach GraphQL
  SDL, the Query API's documents or codegen types unless descriptions do (follow what `description` does, and check a
  placeholder-only change makes no schema plan steps, as a description-only change makes none).
- The diagnostic above, with generator snapshot tests (`ARONIA_UPDATE_SNAPSHOTS=1`, review the `.verified.txt` diff).
- Sample model (`samples/Example.Model`): `[WriteMode]` on `Article` and `DocPage`; placeholders on their heading,
  summary and text (and nb translations in `Labels.nb.resx`); declare `Article.Hero` right after `Summary` so the lead
  image flows under the subtitle. Regenerate and commit everything derived (`aronia.schema.json`, `aronia.graphql`,
  `samples/web/src/aronia.gen.ts` with `aronia codegen`, the sample's skill and `docs/reference` if they change, the
  OpenAPI document only if it changes).
- `docs/spec/04-schema.md` (the attributes), and the manifest's description wherever the spec lists its keys.

### Admin (`packages/admin`)
- `src/model/form.ts`: `TypeDef.writeMode`, `FieldDef.placeholder` (and on object/component field defs), read from the
  manifest with the label override like `description`.
- Placeholders: the text, textarea, number and rich-text editors show `field.placeholder` (rich text through its existing
  `Placeholder` extension).
- The `/` menu: `src/editor/richtext/` with TipTap's Suggestion utility (`@tiptap/suggestion`, MIT, pinned exactly at the
  same version as the other TipTap packages; keep `test/richtext-roundtrip.test.ts` green). Items come from the same
  allowed set the toolbar uses (`allowedOf`); components insert through `insertComponent`. The menu is an ARIA listbox the
  editor drives (`aria-activedescendant`/`aria-controls`/`aria-expanded` on the editable), announced through the form's
  announcer. It takes an optional provider of "elsewhere" items for write mode. No `style` attribute (CSP): position with
  classes and CSS custom properties set through CSSOM, as other floating UI in the admin does.
- Insert anywhere: `src/editor/lists.tsx`. Writes are the existing `insert` op with an anchor (`after` the item before it;
  `before` for the first, if the patch rules take it; otherwise `after` nothing means first: check the core's patch rules
  and the editor session's `placedWithout`). Extend `test/session.properties.test.ts`'s commands with inserts at a position
  if it only inserts at the end today.
- Write mode: `editorArrangement` (`src/editor/preview/layout.tsx`) gains `write` for a type with `writeMode`, unless
  translating (translation mode keeps its narrow arrangement) or the entry is an asset. The header gets a two-way switch,
  **Write / Canvas**, remembered per person and type in `localStorage` (wrapped in try/catch), default Write. On a wide
  screen the document is the main area and the preview pane sits beside it (collapsible from the header's Preview); the
  Problems and Details panels are tabs beside Preview there (the document *is* the form, so there is no Fields tab). Below
  the canvas width the document is centred and Preview opens the sheet as today. The frame still outlives the form
  (`EditorLayout`): switching arrangement or entry never remounts the iframe.
- **Write mode renders through the form's own rows**, never a second form: the same `FieldRow` machinery (registry lookup,
  conflicts and conflict markers, held refusals, leases, read-only and permission rules, "Changed in {changeset}",
  `onPage` editing and patches to the preview, focus/outline links with the preview, `?field=` and Go to field). Add an
  `appearance` to the registry's editor props (`title`, `lede`, `place`, `block`, `chip`) that editors may honour for
  styling only; editors still hold no content rules and write only through the session (`set`, `unset`, `ops`).
- Chips open the field's editor in a popover; reuse the full screen's field surface pieces (`pages/preview/FieldPopover`,
  `fieldPlacement`) if they fit, rather than a new popover.
- Problems found by the check go to the Problems panel; "Go to field" focuses the place or opens the chip.
- Strings in `src/i18n/en.ts` and `nb.ts` (Norwegian wording follows the existing nb file). Stories for every new component
  (`test/story-coverage.test.ts`, `test/stories.test.tsx` with axe in en/light and nb/dark). Keyboard: every action reachable,
  focus rings, Escape semantics as M23 describes (an editor that takes Escape prevents its default). Tokens only from
  `styles.css`; keep `packages/admin/DESIGN.md` and its sidecar in step for new patterns (places, chips, the `/` menu).
- The admin demonstration (`packages/admin/demo`): mark its article type `writeMode` so the demo opens in write mode; keep
  `test/demo-scenes.test.ts` and the screenshot pins working (move a pin if a selector changes).
- `scripts/admin-shots.mjs` / `scripts/admin-e2e.mjs`: a `writemode` flow (`E2E_ONLY=writemode`): a new article in write mode
  (title, Enter, subtitle, Enter, text), `/` for a heading, `/ban` adding a Banner to Sections, Esc back, a chip (Author),
  the Write/Canvas switch, publish; axe on the write-mode editor in en/nb, light/dark, desktop/phone; screenshots in
  `artifacts/admin-shots/writemode/`.

### Docs
- `docs/spec/13-admin.md`: a "Write mode" section (layout rules, chips, the `/` menu and elsewhere/back, component list
  places and the text-like type, the switch, narrow widths, accessibility), the `/` menu and insert-anywhere under field
  editors and rich text, placeholders. `docs/spec/04-schema.md` for the attributes. `docs/overview.html` if what it shows
  changes. A glossary entry only if a new domain word is needed (write mode is a UI word; probably not).
- An ADR (`docs/adr/0038-…`): write mode lays an entry out from its fields' order and groups, with no main field and no
  per-field roles; the trade-off is that groups now shape write mode as well as the form.
- The website's docs (`/var/home/olav/Projects/aronia-website`, `seed/docs/`, read its AGENTS.md): how to turn on write mode,
  placeholders, the `/` menu; a separate branch and PR there, linked both ways.

## Order of work
1. Model, generator, manifest, sample model, regenerated files, generator tests.
2. Admin model reading, placeholders in editors.
3. The `/` menu in rich text; insert anywhere in lists (with the session property test).
4. Write mode (arrangement, flow, chips, elsewhere/back, list places), stories, i18n, demo.
5. E2E flow and shots; specs, ADR, DESIGN.md; website docs PR.
6. Review the whole diff against AGENTS.md and this plan; fix; gates; PR.

## Gates (the local run is the gate; CI only runs by hand)
- `dotnet build Aronia.slnx` with zero warnings; the generator, unit and integration tests the change touches (at least
  `Aronia.Generators.Tests`, manifest/schema-plan tests, `OpenApiTests`, CLI codegen tests), `aronia codegen --check` in
  `samples/`.
- `pnpm install --frozen-lockfile` (after committing the lock file), `pnpm build`, `pnpm test`, the admin's
  `build-storybook`.
- `scripts/e2e-admin.sh` with `E2E_ONLY=writemode` while iterating, then the whole script once.

## References
- Final prototype (write mode, no main field), throwaway vanilla JS approved by the maintainer:
  `/var/home/olav/Data/opencode/tmp/claude-1000/-var-home-olav-Projects-aronia/b07aa9bb-8aff-4a27-8d40-031e05702405/scratchpad/writemode/index.html`
- The first prototype (three directions and the page-placeholder demo):
  `/var/home/olav/Data/opencode/tmp/claude-1000/-var-home-olav-Projects-aronia/b07aa9bb-8aff-4a27-8d40-031e05702405/scratchpad/editing/index.html`
