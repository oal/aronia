# Filters and create dialogs for admin extensions

Step 2 of moving Statistics into its package. Sections get a list page with filters in the panel (pull request A) and the admin's dialogs for a new entry and a redirect (B). Paths are under `packages/admin/src` unless they say otherwise. The last of the two to merge deletes this file.

**An extension never decides** whether a person may create, which layer a write goes to, how a path is encoded or whether a redirect is valid.

The API version stays 1. An extension that imports a new name fails whole on an older admin: its section gets the failure page, its editors give way to the built-in ones.

## A. The list page

```ts
// packages/admin-extensions/src/lists.ts
/** A list's filters, which the admin draws in the panel. It says how many are set wherever that shows. */
export interface ListFilters {
  /** How many filters are set. Not the search, which the admin counts, and not the sort. */
  active: number;
  /** Clears the search and every filter, in one change of address. */
  onClear: () => void;
  /** How many rows show, and whether there are more. Null or left out while it is read, or without a list. */
  count?: { shown: number; more?: boolean | undefined } | null | undefined;
  /** The list's own search, drawn first. `onChange` gets trimmed text once typing pauses, or at Enter. */
  search?: { label: string; value: string; onChange: (value: string) => void; testId?: string | undefined } | undefined;
  /** The other filters: FilterChoice, SelectField, CheckboxField. The sort goes last. */
  children?: ReactNode;
}
/** A DocumentPage with its filters in the panel. One at a time. Only in a section. */
export interface ListPageProps extends DocumentPageProps { filters: ListFilters }
export function ListPage(props: ListPageProps): never;
/** A list's main filter: every choice in sight, with its `count` where that is known. */
export interface FilterChoiceProps<T extends string = string> {
  label: string;
  value: T;
  options: readonly { id: T; label: string; count?: number | undefined }[];
  onChange: (value: T) => void;
}
export function FilterChoice<T extends string = string>(props: FilterChoiceProps<T>): never;
/** In the place of an empty list. With filters set it has Clear filters. Only in a ListPage. */
export type NothingMatchesProps = Pick<EmptyDocumentProps, "icon" | "title">;
export function NothingMatches(props: NothingMatchesProps): never;
```

```tsx
const go = useSectionNavigate();
const { q = "", show = "all" } = search;
const write = (q: string, show: string) => go(path, { ...(q ? { q } : {}), ...(show === "all" ? {} : { show }) }, { replace: true });
const choice = <FilterChoice label="Show" value={show} onChange={(next) => write(q, next)} options={[{ id: "all", label: "All" }, { id: "open", label: "Open" }]} />;
return (
  <ListPage title="Branches" filters={{ active: show === "all" ? 0 : 1, onClear: () => write("", "all"), count: { shown: rows.length }, search: { label: "Search", value: q, onChange: (next) => write(next, show) }, children: choice }}>
    {rows.length === 0 ? <NothingMatches icon="search" title="No branches match" /> : <BranchTable rows={rows} />}
  </ListPage>
);
```

### Decisions

- **One page component.** The number set is in three places, the name in two, which `pages/statistics/StatisticsPage.tsx:49-51` joins by hand. An older admin would ignore a prop on `DocumentPage` and show no filters.
- **The count is numbers.** The admin writes "12 items" or "First 50 items" (`useListCount`, `pages/content/EntryList.tsx:94`), as in Statistics today.
- **Left out**, and can be added: date and free text fields, and **Search everywhere** (Find looks in content only).
- **The extension writes the address**, with `replace: true`, as the admin's lists do. Back leaves the list in one step, and coming back shows its filters. The search writes after 250 ms or at Enter (`components/ListPanel.tsx:216`). A search for personal data goes in state, never in the address.
- **Forms doesn't use it.** It has one row per form, and an inbox with three choices in sight (`packages/forms-admin/src/FormPage.tsx:270`). The panel would hide them below 1180 px.

### Build

- New `extensions/shared/lists.tsx`. `ListPage` calls `useSectionName`, and draws the runtime's `DocumentPage` (`tools`, then `ListFiltersButton`), `ListPanel` (`name` is the title; `PanelSearch`, then `filters.children`) and its children in a `ListPageContext` of `{ active, onClear }`. `active` there is one more when `search.value` isn't empty.
- Key `ListPanel` by `JSON.stringify(useSectionPath(section))`. Or a second list opens on the site's pages when the person went back to them on the first.
- `FilterChoice` is `PanelChoice`. `NothingMatches` throws without its context. With nothing set it is `EmptyDocument`, else the admin's `NothingMatches` in a `div.card` (no card where `InCardContext` says so; export that).
- A second mounted `ListPage` logs a `console.error` (counted in a layout effect).
- `SectionHost.tsx`: with `kind="render"`, `SectionFailure` calls the shell's `panel.picked()`, and once the panel is closed focuses its heading if `focusIsFree()`. Or the failure is in an `inert` page under the panel.
- `runtime.tsx` exports the three: in the admin's own build, they read `ShellContext` directly. Every panel has a Site tab (`components/FramePanel.tsx:77`).

### Behavior

| State | What happens |
|---|---|
| From 1180 px | Filters are in the Site tab, under the way back to the site's pages. The page's button shows only while they don't. |
| Below it, phone | The list first, with **Search and filter** (**Filters** without a search). It opens the panel with focus in the search, else on its heading. **Show list** or Enter closes it. |
| Another tab, or the site's pages | The button has the number set. The assistant is never pushed away. |
| Changes | The count is a `status` region. Clear filters focuses the list's name in the panel, the `h1` on the page. |
| Another page of the section | A `ListPage` shows its own filters. A `DocumentPage` gives the panel back. |
| Leaving, or a throw | The panel is given back. A throw in the filters gives the section's failure page. |
| In a field editor | `ListPage` and `NothingMatches` throw: the built-in editor takes over. |

## B. The create dialogs

```ts
// packages/admin-extensions/src/create.ts
/** What was made, and the changeset it is in (null: the shared draft). */
export interface MadeEntry { readonly id: string; readonly type: string; readonly locale: string | null; readonly changeset: string | null }
export interface NewEntryValues {
  /** The dialog's heading, in the admin's language. */
  heading: string;
  title?: string | undefined;
  /** The site's default when left out, or when the site doesn't have it. */
  locale?: string | null | undefined;
}
export interface NewRedirectValues {
  /** The path asked for, decoded, as statistics.missing gives it, from its first "/". Never encode it: the admin does. */
  path: string;
  /** The language the path is in, when known. */
  locale?: string | null | undefined;
  /** The page chosen to begin with. `note` says why, until another is chosen. */
  suggestion?: { id: string; type: string; title: string | null; note?: string | undefined } | null | undefined;
}
/** Resolves as the dialog closes, to what was made or null. The admin opens what was made: don't navigate. */
export type OpenNewEntry = (values: NewEntryValues) => Promise<MadeEntry | null>;
export type OpenNewRedirect = (values: NewRedirectValues) => Promise<MadeEntry | null>;
/** Makes an entry of one of these types (`"pages"`: every type with a page) in the chosen site. Null where the person can't, and until that is known. Only in a section. */
export function useNewEntry(types: "pages" | readonly string[]): OpenNewEntry | null;
/** The same for a redirect. Null too where the model has no redirect type. */
export function useNewRedirect(): OpenNewRedirect | null;
```

```tsx
const newPage = useNewEntry("pages"); // useNewRedirect() is used the same way: newRedirect({ path, locale })
return newPage ? <Button onPress={() => void newPage({ heading: t("newFor", { term }), title: term, locale })}>{t("create")}</Button> : null;
```

### Decisions

- **The site is the chosen one**: null under All sites.
- **Offered types** pass `mayRun(access, "entries.create")`, `allowedIn(type, site)` and `mayCreate(access, site, type)`, with `useAccessIn(changeset)`. `"pages"` is `contentGroups(…).pages`. From a list, components, assets, singletons and types the person can't make are dropped. An unknown key is also named in the console. None left gives null.
- **The section's host draws the dialog**, so it outlives the row that asked. It closes when the section's path changes, the section fails or is left.
- **The admin opens what was made**, in its editor, layer and language, as Statistics does now. Unsaved work still gets its leave question.
- **The layer** is chosen as today (`useNewLayer`, `useLayerFor`), and the dialog says where it goes. The extension learns it from `MadeEntry`. The admin refreshes itself.
- **`writtenPath` stays the one conversion**, called by the dialog as it creates.
- **Values that don't fit.** A `path` without its "/" rejects with a `TypeError`. A suggestion whose type has no page on the site is dropped. A second call while a dialog is open gives null. The last two log a `console.error`. The core judges the rest, and its refusal shows in the dialog with the input kept.
- **No closing during a create.** Today the dialog closes and the entry opens anyway. Escape, a press outside and Cancel wait, for every caller.
- **Texts** are the admin's, except `heading` and `note`. For those, Statistics keeps `stats.create.heading` and `stats.redirect.suggested`.

### Build

- Move `RedirectDialog.tsx` and its stories from `pages/statistics` to `pages/content`. Move `writtenPath` to `model/redirects.ts`, `redirectType` to `content/rules.ts`, `useOtherLanguage` to `content/ContentLayout.tsx`.
- Rename in six languages, words unchanged: `stats.redirect.{title,from,to,then,create}` to `redirects.dialog.*`; `{choose,change,pickerTitle}`, which `RedirectForm.tsx` uses too, to `redirects.page.*`.
- `RedirectDialog` takes `address: NewRedirectValues`. `actions.tsx` passes the note with a suggestion and is otherwise unchanged.
- `CreateStep`, `NewEntryDialog` and `RedirectDialog` get `onMade?: (made: MadeEntry) => void`, called as `entries.create` answers (beside `noteCreated`, `editor/CreateEntry.tsx:402`). `onCreated` comes after `onClose`, or not at all when reading the entry fails.
- Both dialogs are not dismissable while busy (`CreateStep` has `onBusy`). Once unmounted they refresh but don't navigate, so Back holds.
- New `extensions/sections/CreateDialogs.tsx`: a provider in `SectionErrorBoundary`, around the page, with one request and `isOpen`. `onMade` stores the result. Closing or unmounting resolves to it or null, but waits for a running create to end. If focus is lost on closing, it goes to the `h1` (`whenFocusIsLost`).
- `RedirectDialog` brings the entry picker and every field editor: load it with `lazyPage`, and `warm()` it when `useNewRedirect` gives a function.
- New `extensions/sections/create.ts`: the hooks, exported by `runtime.tsx`. They call `useSectionName`, so they throw in a field editor. A function stays the same while its site and types do (compared by content).

## Statistics, and steps 3 and 4

- `StatisticsPage` becomes `ListPage`, with period and sort as `SelectField`s. Sources has no `count`. To do is a `DocumentPage`. Statistics' two actions become the two functions.
- Step 3: each place outside sections gets its own `CreateDialogs`. No signature changes.
- Step 4 also needs `replace` on `SectionLink` (`pages/statistics/Pages.tsx:165`) and charts, both additions. Its buttons then hide from people who can't make the type, as the dialog says today.

## Tests and split

| | A | B |
|---|---|---|
| `admin/test`, new | `extension-lists.test.tsx`: number in three places, with and without search; clear and focus; typing, Enter, Back; 1440 and 800 px; two lists in turn after going back to the pages; to a `DocumentPage`; leaving; a throw, also under an open panel; two at once; outside a section | `extension-create.test.tsx`: each reason for null; limited grant; values filled in; shared draft, open and sent changeset; cancel; refusal; closed after a failed read or missing languages gives the entry; Escape while creating; row removed, path changed, section left during a create; each bad value; leave question |
| Changed | | `statistics`, `redirects` (imports; `%`, `?`, `#`, `*` through the dialog); `main-script`: `SectionHost` has no static path to `editor/Picker.tsx` |
| `admin-extensions/test` | `outside`, `types` | `outside`, `types` |
| `extensionsFlow`, served script | filter, search, reload, Back | redirect from `/a?b%`, its encoded `from` |
| Stories | `shared/lists.stories.tsx`: filters, no search, nothing matches | `sections/CreateDialogs.stories.tsx`: page, redirect, suggestion |
| Pictures | 1440, 1024 with panel, 390, dark Norwegian | both dialogs at 1440 and 390; Statistics' before and after |

- **Both can be built at once.** They share only neighboring lines in the package's `index.ts`, README and tests, `runtime.tsx`, `SectionHost.tsx`, `admin-shots.mjs`, the spec and `AGENTS.md`.
- **Docs:** the README gets each example whole (it must compile) and the types. `aronia-website` gets a pull request each (`ref/js/admin-extensions.md`, `how-to/admin-section.md`), for the next release.
- **Visual change** to existing screens: only Cancel, off during a create. `DESIGN.md` stays.
- **Spec** (`13-admin.md` is at its limit to the byte). Each adds a bullet before "A count tells an extension" and cuts:
  - A: "**A section's list has its filters in the panel**, as the admin's [lists](#lists) do. The section says what is set." Cut in Extensions "While loading, a box … takes no typing." and "The reason is only in the console."
  - B: "**A section can open the admin's dialogs for a new entry or redirect** with values filled in. The admin says whether the person may, picks the layer, writes a path that was counted decoded as a redirect's `from`, and opens what was made." Statistics' Actions becomes "**Actions** open the admin's own dialogs: Create a page with the title filled in, Create redirect with the address." Cut the parenthesis about the built-in `Redirect` type.
- **`packages/admin/AGENTS.md`:** A adds to "A list on the stage": "An extension gets these as `ListPage`." B adds to "Admin extensions": "`CreateDialogs` holds a section's create dialogs; `RedirectDialog` loads lazily there."

## For the maintainer

1. Should the admin always open what was made? Recommended: yes. `open: false` can come later.
2. May no create dialog close while it creates, in the whole admin? Recommended: yes. The entry is made either way.
