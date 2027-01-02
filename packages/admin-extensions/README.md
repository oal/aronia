# @aronia-cms/admin-extensions

The API and Vite build helper for Aronia admin extensions: field editors, and the components and hooks an extension's section draws its pages with ([ADR 0047](../../docs/adr/0047-admin-extensions-run-in-the-admins-page.md), [docs/spec/13-admin.md#extensions](../../docs/spec/13-admin.md#extensions)).

An extension is a small ES module the host serves and the admin loads when it is needed. The host registers the extension and names its editors. A model field names one with `[Editor("{extension}/{editor}")]`. The admin's import map provides `react`, `react-dom`, `react/jsx-runtime` and `@aronia-cms/admin-extensions` from the admin's own build, so there is one React and one set of contexts.

## Writing an editor

```tsx
import { defineExtension, useMessages, type EditorProps } from "@aronia-cms/admin-extensions";

const messages = {
  en: { picked: "Week: {value}" },
  nb: { picked: "Uke: {value}" },
} as const;

function WeekEditor({ id, label, value, onChange, readOnly, invalid, describedBy }: EditorProps<string>) {
  const t = useMessages(messages);
  return (
    <div>
      <label htmlFor={id}>{label}</label>
      <input
        id={id}
        value={value ?? ""}
        readOnly={readOnly}
        aria-invalid={invalid || undefined}
        aria-describedby={describedBy}
        onChange={(event) => onChange(event.target.value)}
      />
      <p>{t("picked", { value: value ?? "" })}</p>
    </div>
  );
}

export default defineExtension({
  editors: { week: { component: WeekEditor, labelling: "input" } },
});
```

Write a catalog kept in a variable with `as const`: without it TypeScript widens its texts to `string` and the placeholder checks are lost. A catalog written directly in the call, `useMessages({ en: { hello: "Hello {name}" } })`, keeps its literal types because `useMessages` has a `const` type parameter.

`EditorProps<V>` has `id`, `label`, `describedBy`, `value`, `onChange`, `readOnly`, `invalid`, `placeholder`, `problems` and `field`. `value` is `V | null`, never `undefined`. `onChange` gives back the field's whole value; `null` clears the field. A field that can't be empty goes back to having no value, so one with a default shows its default again.

An editor for an object draws the whole object. `[ReadOnly]` and `[Hidden]` on an object's inner fields are not passed on: the editor decides. Problems inside the object show only if the editor draws them with `FieldProblems`.

The editor components are `TextInputField`, `TimeField`, `SelectField`, `CheckboxField`, `FieldProblems`, `Button`, `Notice`, `Badge` and `TextAreaField`. `Button` also takes `icon` (a name from `AdminIconName`), `tip` (a tooltip on hover or focus) and `testId`. An icon-only `Button` needs `tip` or `aria-label`; `tip` gives it that name when it has no `aria-label`. `Notice` takes `testId`.

## Adding a section

An extension may declare one section in C# with `.Section(s => s.Title("en", "Opening hours").Icon("clock").ShownFor("entries.find"))`. The English title is required, and the icon and operations name what the admin lists and shows it for. It is served at `/admin/{extension}`. The smallest page is one component:

```tsx
import { defineExtension, DocumentPage, SectionLink, type SectionProps } from "@aronia-cms/admin-extensions";

export function HoursSection({ path, search }: SectionProps) {
  return (
    <DocumentPage title="Opening hours">
      <p>Path: {path.join("/")}</p>
      <p>{search["open"] === "true" ? "Open days" : "All days"}</p>
      <SectionLink path={["week"]} search={{ open: "true" }}>
        The usual week
      </SectionLink>
    </DocumentPage>
  );
}

export default defineExtension({ section: { component: HoursSection } });
```

`path` is the decoded path after the section's name (`["week"]` at `/admin/opening-hours/week`), and `search` has the address's values as text: `?page=2` gives `"2"`, and a key written twice gives a JSON list. The host keeps the same rules for the section's name as the admin (`tests/fixtures/admin-sections/addresses.json`).

Here is the same section with tabs, a drawer and a leave question:

```tsx
import { useState } from "react";
import {
  Button,
  DocumentPage,
  DocumentPart,
  Drawer,
  SectionTabs,
  TextAreaField,
  useFormats,
  useLeaveQuestion,
  useMessages,
  type SectionProps,
} from "@aronia-cms/admin-extensions";

const messages = {
  en: {
    title: "Opening hours",
    week: "The usual week",
    note: "Note",
    openWeek: "Open the usual week",
    drawerText: "A page gets these hours when you add opening hours to it.",
    close: "Close",
    leaveTitle: "Leave without saving?",
    leaveText: "Your note is not saved.",
    stay: "Keep editing",
    leave: "Leave",
  },
} as const;

export function OpeningHoursSection({ path, search }: SectionProps) {
  const t = useMessages(messages);
  const formats = useFormats();
  const [note, setNote] = useState("");
  const [drawer, setDrawer] = useState(false);
  useLeaveQuestion(note.length > 0, {
    title: t("leaveTitle"),
    text: t("leaveText"),
    stay: t("stay"),
    leave: t("leave"),
  });
  const week = path[0] === "week";
  return (
    <DocumentPage title={week ? t("week") : t("title")}>
      <SectionTabs
        label={t("title")}
        tabs={[
          { label: t("title"), path: [] },
          { label: t("week"), path: ["week"], search: { open: "true" } },
        ]}
      />
      <DocumentPart title={t("title")} description={formats.day(new Date())}>
        <p>{search["open"] === "true" ? t("week") : t("title")}</p>
        <TextAreaField label={t("note")} value={note} onChange={setNote} rows={2} />
        <Button variant="primary" isDisabled={!week} onPress={() => setDrawer(true)}>
          {t("openWeek")}
        </Button>
      </DocumentPart>
      {drawer ? (
        <Drawer
          title={t("week")}
          description={formats.day(new Date())}
          onClose={() => setDrawer(false)}
          actions={<Button onPress={() => setDrawer(false)}>{t("close")}</Button>}
        >
          <p>{t("drawerText")}</p>
        </Drawer>
      ) : null}
    </DocumentPage>
  );
}
```

- **`SectionTabs`** takes the tabs' `label`, `tabs` and nothing else. Each tab has a `label`, `path` and optional `search`, `count` and `testId`. `path: []` is the section's first page. The admin draws each tab with `SectionLink` and the admin's `tab` class, and turns off the link's own `aria-current`: it marks only the tab whose `path` is the address, or the longest one the address is below. A tab with `exact: true` is current only when its `path` is the address itself. `search` never counts, so a filter keeps its tab. There is one current tab, or none when no tab matches. Tabs must differ in path: tabs that differ only in search cannot be told apart, so the first one is current. Counts are written in the admin's language, and `0` shows while `null` or `undefined` does not. A tab's `testId` gives its count the same id with `-count` after it. Tabs that don't fit scroll sideways, and the current one is brought into view.
- **`DocumentPage`** takes the page's `title`, which is its heading and its last step in the bar, `trail` for the steps before it, `description` a line under the heading, `badge` its state beside the name, `tools` the quieter buttons beside the heading, and `mainAction` the one main action, in the bar. The section's own title is the first step of the trail, linked to the section's first page; on the first page it is not repeated. A trail step has a `label` and an optional `path` and `search`: without a `path` it is only words.
- **`DocumentPart`**: a part of the document in a card, with `title`, `description`, `badge`, `tools` and children. Set `bare` when what it holds has a card of its own, such as a table. Give it an `id` only when something points at its heading.
- **`EmptyDocument`**: why there is nothing, with an `icon`, a `title` and optional children. It draws a card, or uses the card of the `DocumentPart` it is in. Its children are drawn in a `div`, so they can be blocks.
- **`ListPage`**: a `DocumentPage` with its filters in the admin's panel, only in a section and one at a time. It takes the `DocumentPage` props and `filters`, and says how many filters are set in the panel, on the page's button and in the way back to the filters. It draws `filters.search` first, then `filters.children`, and the list's rows as its children.
- **`FilterChoice`**: a list's main filter, with every choice in sight and an optional `count` for each: `label`, `value`, `options` and `onChange`.
- **`NothingMatches`**: in the place of an empty list, with `icon` and `title`. With no filters set it draws `EmptyDocument`; with filters set it has **Clear filters**. It may be used only inside a `ListPage`.

`filters` has `active` (how many filters are set, not counting the search or the sort; the admin adds one for a search with text), `onClear` (clears the search and every filter in one change of address), `count` (how many rows show and whether there are more, or null while it is read), `search` (the list's own search: its `label`, `value`, `onChange` and optional `testId`; `onChange` gets trimmed text once typing pauses, or at Enter) and `children` (the other filters and the sort last). Leave `search` out and the page's button says **Filters**, not **Search and filter**.

The extension writes the address itself, with `replace: true`, so Back leaves the list in one step and coming back keeps its filters. A search for personal data, such as names or email addresses, goes in state, never in the address, since addresses end up in browser history and logs. Filters go in `search`, not in `path`, because a new path is a new page: the focus moves to its heading and the panel closes over the page.

```tsx
import { FilterChoice, ListPage, NothingMatches, useSectionNavigate, type SectionProps } from "@aronia-cms/admin-extensions";

const branches = [
  { id: "central", label: "Central", open: true },
  { id: "north", label: "North", open: false },
] as const;

export function BranchesSection({ path, search }: SectionProps) {
  const go = useSectionNavigate();
  const shown = search["show"];
  const show: "all" | "open" | "closed" = shown === "open" || shown === "closed" ? shown : "all";
  const q = search["q"] ?? "";
  const rows = branches.filter((branch) => (show === "all" || (show === "open") === branch.open) && branch.label.toLowerCase().includes(q.toLowerCase()));
  const write = (nextQ: string, nextShow: "all" | "open" | "closed") =>
    go(path, { ...(nextQ ? { q: nextQ } : {}), ...(nextShow === "all" ? {} : { show: nextShow }) }, { replace: true });
  return (
    <ListPage
      title="Branches"
      filters={{
        active: show === "all" ? 0 : 1,
        onClear: () => write("", "all"),
        count: { shown: rows.length },
        search: { label: "Search", value: q, onChange: (next) => write(next, show) },
        children: (
          <FilterChoice
            label="Show"
            value={show}
            onChange={(next) => write(q, next)}
            options={[
              { id: "all", label: "All" },
              { id: "open", label: "Open today", count: branches.filter((branch) => branch.open).length },
              { id: "closed", label: "Closed today", count: branches.filter((branch) => !branch.open).length },
            ]}
          />
        ),
      }}
    >
      {rows.length === 0 ? (
        <NothingMatches icon="search" title="No branches match" />
      ) : (
        <ul>
          {rows.map((branch) => (
            <li key={branch.id}>{branch.label}</li>
          ))}
        </ul>
      )}
    </ListPage>
  );
}
```

A page drawn outside a section, as in a story or a test, needs `SectionNameContext` from the admin's runtime around it; extensions always run inside one.

### Other components

- `Button`: the admin's button, with `icon`, `tip` and `testId` in addition to its variants, sizes and states. `tip` also names a button that has only an icon. An icon-only button needs `tip` or `aria-label`.
- `Notice`: the admin's notice, with `tone`, `title`, `children`, `role` and `testId`.
- `Badge`: a small label with a `tone` of `neutral`, `accent`, `changeset`, `success`, `warning` or `danger`, and a `testId`.
- `TextAreaField`: the admin's text area with `label`, `value`, `onChange`, `description`, `errorMessage`, `isInvalid`, `isRequired`, `isDisabled`, `maxLength`, `rows` and `autoFocus`.
- `Loading`: a quiet status line with a `label`.
- `ProblemNotice`: `error` drawn as the admin draws a problem, with optional children for what to do.
- `NotFound`: the admin's page not found.
- `Icon`: the admin's stroke icons by `AdminIconName`, the same short list as the section's icon in C#.
- `SiteName`: `site` as an id, drawn with the site's mark and its name in the UI language. Nothing for `null` or before the sites are read.
- `Toast`: the admin's toast, with a `ToastMessage` (`id`, `text`, optional `action` and `link`), or `null` for nothing, and `onClose`. Draw it once in the section. The page's live region stays mounted and is empty while a `Drawer` is open; the toast is then also drawn in the drawer, so its button can be reached and a toast said as the drawer closes is announced. A toast with an action takes the focus instead of the opener when nothing else has the focus.

### Links that look like buttons

`SectionLink` and `EntryLink` take `variant`, `size`, `icon` and `tip` with the meaning and look they have on `Button`. Without `variant` they are plain links, as before. With `variant` they have the button look (`primary`, `secondary`, `danger` or `quiet`, and `size` `md` or `sm`). An icon goes before the words. An icon-only link needs `tip` or `aria-label`.

```tsx
import { defineExtension, DocumentPage, SectionLink, type SectionProps } from "@aronia-cms/admin-extensions";

export function HoursSection(_props: SectionProps) {
  return (
    <DocumentPage title="Opening hours">
      <SectionLink path={["week"]} variant="primary" icon="plus">
        Add the week
      </SectionLink>
      <SectionLink path={["week"]} icon="chevronRight" tip="Show the week" />
      <SectionLink path={["week"]}>Plain link to the week</SectionLink>
    </DocumentPage>
  );
}

export default defineExtension({ section: { component: HoursSection } });
```

## Dialogs and drawers

`Dialog` and `Drawer` wrap the admin's own React Aria dialogs. Never import `react-aria-components` in an extension. Both are drawn while they are mounted, and call `onClose` when Escape or a press outside dismisses them, unless `isDismissable` is false.

```tsx
import { useState } from "react";
import { Button, Dialog } from "@aronia-cms/admin-extensions";

export function DeleteSubmission() {
  const [open, setOpen] = useState(false);
  const close = () => setOpen(false);
  const remove = () => setOpen(false);
  return (
    <>
      <Button onPress={() => setOpen(true)}>Delete</Button>
      {open ? (
        <Dialog
          title="Delete the submission?"
          role="alertdialog"
          onClose={close}
          actions={
            <>
              <Button onPress={close}>Cancel</Button>
              <Button variant="danger" onPress={remove}>
                Delete
              </Button>
            </>
          }
        >
          <p>It goes away for good.</p>
        </Dialog>
      ) : null}
    </>
  );
}
```

```tsx
import { useState } from "react";
import { Button, Drawer } from "@aronia-cms/admin-extensions";

interface Submission {
  name: string;
  receivedAt: string;
  text: string;
}

export function SubmissionDrawer() {
  const [opened, setOpened] = useState<Submission | null>(null);
  const close = () => setOpened(null);
  const handle = () => setOpened(null);
  return (
    <>
      <Button onPress={() => setOpened({ name: "Ada Lovelace", receivedAt: "9 Dec 2026, 14:30", text: "We open at nine." })}>
        Open the submission
      </Button>
      {opened ? (
        <Drawer
          title={opened.name}
          description={opened.receivedAt}
          onClose={close}
          actions={
            <Button variant="primary" onPress={handle}>
              Mark as handled
            </Button>
          }
        >
          <p>{opened.text}</p>
        </Drawer>
      ) : null}
    </>
  );
}
```

| Prop | `Dialog` | `Drawer` |
|---|---|---|
| `title` | The heading, always | The heading, beside the drawer's own close button |
| `description` | | A line under the title |
| `actions` | The buttons at the foot | The buttons at the foot |
| `labelledBy` | | The id of a heading in the children, in place of `title` |
| `onClose` | Called by Escape or a press outside | Called by Escape, a press outside or the close button |
| `isDismissable` | `false` while something runs that must not be left | The same, and the close button is off |
| `role` | `alertdialog` for a question that must be answered | |
| `testId` | The dialog's test id | The drawer's. The close button has it with `-close` after it |

Put the way out first in `actions` and the main button last. The title and the buttons stay in reach while a long body scrolls.

Use `labelledBy` only for content that has its heading, close button and padding already, such as a panel that stands on the page where there is room and in a drawer where there isn't. The drawer then adds nothing of its own, and `title`, `description` and `actions` are type errors.

Focus moves into the dialog or drawer when it opens and goes back to what opened it when it closes. When something else closes or the focus is lost, it goes back to the control that had it, or to the dialog or drawer itself when that control is disabled or gone, never to `body`, so Escape and the keyboard keep working. A select's list, a toast or another dialog over it keeps its own focus. When dialogs are stacked, Escape closes the topmost one first. When a dialog's opener is removed, the extension gives the focus a place itself, such as a heading on its page.

## Hooks and helpers

- `useAuthoring()` is the whole Authoring API client (`@aronia-cms/client/authoring`), at the Authoring API's version, not this package's. It can do everything the signed-in person may.
- `useMe()` is the signed-in person as an actor (access.mine's actor), or `null` while the admin has not read them.
- `useActorName()` returns `(actor) => string`, naming an actor the way the admin does: a known person's name, `Local developer`, `Aronia`, a service's client, or the id.
- `useAdminLanguage()` is the UI language's code, such as `en` or `nb`.
- `useFormats()` gives `dateTime`, `relative`, `day`, `number` and `languageName`, all in the admin's UI language. `dateTime` is medium length, `relative` takes an optional `now`, `day` is a UTC day short or long, and `languageName` names a language such as `nb`.
- `useMessages(messages)` gives `t(key, params)`. Numbers in `params` are written in the admin's language. A text missing in the language shows in English. A plural taken from English uses English's plural rules. A key missing in English is a type error. Keys chosen at run time need a literal type, such as `"open" | "closed"`, not `string`.
- `SectionLink` links to a `path` and `search` inside the same section, with optional `variant`, `size`, `icon` and `tip`. `useSectionNavigate()` returns `(path, search, options?) => void` for the same move; `options.replace` takes the place of the current address in the browser's history (`go(path, rest, { replace: true })`). An older admin ignores `replace` and adds a step. `EntryLink` opens an entry page, with an optional `locale`, `changeset`, `variant`, `size`, `icon` and `tip`.
- `useLeaveQuestion(unsaved, texts)` asks before leaving unsaved work, as described above.
- `useChosenSite()` returns the site switcher's choice in this tab, only in a section: `{ ready, site, allSites, sites, choose }`. `ready` is false until the sites, the person's access and the choice are known: read nothing until then. `site` is the one site to work in, and is null under All sites, while not ready, when the chosen site isn't one the person reads, and when there is no site. With `site` null and `sites` not empty, let the person choose one. `allSites` says All sites is chosen. `sites` lists the sites the person reads, in the host's order and labelled in the admin's language; it is empty while not ready. `choose(id)` chooses one of `sites` for the whole admin in this tab; any other id does nothing and writes a `console.error`. All sites is chosen in the switcher only. Changing the site neither remounts nor redirects the section, so compare the site and drop what belonged to the old one yourself. With the effect below, a click that both chooses a site and navigates loses its own address. Set `before.current` to the new site in the click first.
- `useWorkingIn()` returns where the person's edits go, only in a section: `{ changeset, layerShown, layerFor }`. `changeset` is the changeset the tab works in, or null for the shared draft: use it for reading and for `EntryLink`, not for writing. `layerShown(entry)` gives the layer a write on an entry (`null` for a new one) would go to by what was read last, for words shown before the write. `layerFor(entry)` asks right before each write and resolves to a changeset's id or null for the shared draft; it rejects when the changeset can't be read, and then write nothing and show the problem. Never decide yourself whether a changeset is open or was sent for approval, whether an entry may join it, or whether the person may write: pass what `layerFor` gave, as `layer ? { changeset: layer } : { target: "shared" }`, and show the core's refusal. With a dry run, ask before it and again before the real call; if the answers differ, start again. The section's bar has no "Edits go to" switch, so the section says where its changes go.
- `useChangeCount()` returns a number that goes up when content, a changeset or what is published may have changed. It works in sections and field editors. Use it as an effect's dependency or beside kept data: with React Query, read or invalidate your queries when it changes; without React Query, keep the count beside the data you keep and read again when it differs. It starts at 0 with each page load, so never store it in the browser. Typing doesn't count. Without the live stream, colleagues' changes, library uploads and a new, empty changeset don't raise the count: read on a timer or on focus too. After a write of its own, a section can call `useRefreshAdmin()` to have the admin read again.
- `useRefreshAdmin()` returns `(changeset: string | null) => void`, only in a section. Call it after the section wrote content, with the layer it wrote to (a changeset's id, or null for the shared draft), to make the admin read what shows content again. It raises the count too, so the section's other parts read again. Never call it because the count went up.
- An import an older admin lacks fails the whole extension: the browser refuses the import, the section gets the failure page, field editors give way to the built-in ones, and the console names the export. Build against the oldest Aronia you support.
- `dryRun(api, operation, input, options?)` runs a typed call as a dry run and returns `{ result, token }`.
- `confirmed(token, options?)` gives the real call's options with the dry run's `confirmToken` when there was one.
- `dryRunOutdated(error)` says whether a confirmed call was refused because its dry run was out of date (`badConfirmToken`, `approvalStale` or `contentChanged`).
- `isSignInRequired(error)` says whether a call failed because the person is signed out, the same way the admin's own queries decide it. Give it to React Query's `retry`: `retry: (failureCount, error) => !isSignInRequired(error) && failureCount < 1`.
- `isAroniaError(error, code?)` is the admin's own copy of the client's check. Import it from this package, never from `@aronia-cms/client`.

```tsx
import { isSignInRequired } from "@aronia-cms/admin-extensions";

// Pass this as a React Query client's retry option.
export function shouldRetry(failureCount: number, error: unknown): boolean {
  return !isSignInRequired(error) && failureCount < 1;
}
```

This example drops `entry` from the address, replacing the current history entry, when the site changes:

```tsx
import { useEffect, useRef } from "react";
import { useChosenSite, useSectionNavigate, type SectionProps } from "@aronia-cms/admin-extensions";

export function HoursSection({ path, search }: SectionProps) {
  const { site } = useChosenSite();
  const go = useSectionNavigate();
  const before = useRef<string | null>(null);
  useEffect(() => {
    if (site === null) return; // All sites: the last site is kept, to compare with the next
    const was = before.current;
    before.current = site;
    if (was === null || was === site) return;
    const { entry, ...rest } = search;
    if (entry !== undefined) go(path, rest, { replace: true });
  }, [site, path, search, go]);
  return <p>{site ?? "All sites"}</p>;
}
```

### Keys chosen at run time

A key chosen at run time needs a literal type. A variable typed `string` is not a key of the catalog, and is a type error.

```tsx
import { useMessages } from "@aronia-cms/admin-extensions";

const messages = {
  en: { open: "Open", closed: "Closed" },
  nb: { open: "Åpen", closed: "Stengt" },
} as const;

export function State({ open }: { open: boolean }) {
  const t = useMessages(messages);
  const key: "open" | "closed" = open ? "open" : "closed";
  return <p>{t(key)}</p>;
}
```

### Plurals

A message catalog's values are text or plural forms. `other` is required and the rest are optional: `zero`, `one`, `two`, `few`, `many` and `other`.

```tsx
import { useMessages } from "@aronia-cms/admin-extensions";

const messages = {
  en: { submissions: { one: "{count} submission", other: "{count} submissions" } },
  nb: { submissions: { one: "{count} innsending", other: "{count} innsendinger" } },
  fr: {
    submissions: {
      one: "{count} envoi",
      many: "{count} envois",
      other: "{count} envois",
    },
  },
} as const;

export function SubmissionCount({ count }: { count: number }) {
  const t = useMessages(messages);
  return <p>{t("submissions", { count })}</p>;
}
```

The form is chosen by `Intl.PluralRules` in the language of the catalog the text came from, from the number given as `count`. A missing language text falls back to English, and then English's plural rules choose its form. A plural message requires `count: number` in the type.

## Creating entries and redirects

A section can open the admin's own dialogs for a new entry and a new redirect with values filled in. The admin decides whether the person may create, picks the layer, writes a path that was counted decoded as a redirect's `from`, and opens what was made in its editor.

```tsx
import { Button, useMessages, useNewEntry, useNewRedirect } from "@aronia-cms/admin-extensions";

const messages = {
  en: { createPage: "Create page", newPage: "New page for {term}", createRedirect: "Create redirect" },
} as const;

export function MissingPageActions({ term, path }: { term: string; path: string }) {
  const t = useMessages(messages);
  const newPage = useNewEntry("pages");
  const newRedirect = useNewRedirect();
  return (
    <>
      {newPage ? <Button onPress={() => void newPage({ heading: t("newPage", { term }), title: term })}>{t("createPage")}</Button> : null}
      {newRedirect ? <Button onPress={() => void newRedirect({ path })}>{t("createRedirect")}</Button> : null}
    </>
  );
}
```

- `useNewEntry(types)` returns a function that opens the admin's New entry dialog, or `null` where the person can't create or it isn't known yet. `types` is `"pages"` (every type with a page) or a list of type keys. Components, assets, singletons, redirect types, unknown keys and types the person can't make are left out; an unknown key is named in the console. It is null under All sites. Only in a section.
- `useNewRedirect()` is the same for a redirect, and is null too where the model has no redirect type. The redirect dialog, which brings the entry picker and every field editor, loads lazily and is warmed as soon as this hook gives a function.
- The dialog's heading and the suggestion's note are the extension's own, in the admin's language (`heading`, `note`); the other texts are the admin's.
- The promise resolves as the dialog closes to a `MadeEntry` (`id`, `type`, `locale`, `changeset`), or `null`. The admin opens what was made in its editor, in its layer and language, so don't navigate yourself. `changeset` is `null` for the shared draft. A second call while a dialog is open resolves to `null` and writes a `console.error`.
- `NewEntryValues` has `heading`, optional `title` and optional `locale` (the site's default when left out or not one of the site's). `NewRedirectValues` has `path` (decoded, from its first `/`; one without it rejects with a `TypeError`), optional `locale` and optional `suggestion` (`{ id, type, title, note? }`; dropped with a `console.error` when its type has no page on the site).
- The person can't close a dialog while it is creating. A change of the section's path, a failure or leaving the section closes it, and the promise then waits for a running create to end. Once a create fails, Cancel, Escape and a press outside work again.
- The core judges the rest: its refusal shows in the dialog with the input kept.

## Types

The package exports these public types beside the functions and components: `AdminExtension`, `AdminIconName`, `AdminActor`, `ActorLike`, `BadgeTone`, `BadgeProps`, `TextAreaFieldProps`, `LoadingProps`, `ProblemNoticeProps`, `DocumentCrumb`, `DocumentPageProps`, `ListFilters`, `ListPageProps`, `FilterChoiceProps`, `NothingMatchesProps`, `DocumentPartProps`, `EmptyDocumentProps`, `SectionTab`, `SectionTabsProps`, `SectionProps`, `SectionTarget`, `SectionLinkProps`, `SectionNavigate`, `SiteOption`, `ChosenSite`, `WorkingIn`, `EntryLinkProps`, `LeaveQuestionTexts`, `ExtensionSection`, `ToastMessage`, `ToastProps`, `DialogProps`, `DrawerProps`, `SiteNameProps`, `IconProps`, `Formats`, `DryRun`, `Plural`, `Message`, `MessageCatalogs`, `MessageKeyOf`, `Translate`, `MadeEntry`, `NewEntryValues`, `NewRedirectValues`, `OpenNewEntry`, `OpenNewRedirect`, and the Authoring API's `AuthoringClient`, `AuthoringCallOptions`, `AuthoringInput`, `AuthoringOperationName` and `AuthoringResult`.

## Styling

Style with CSS modules and the admin's own custom properties, which follow dark mode: `--text`, `--text-2`, `--text-3`, `--surface`, `--surface-2`, `--surface-3`, `--border`, `--border-strong`, `--control-border`, `--hover`, `--accent`, `--accent-soft`, `--accent-soft-text`, `--attn` (a warning), `--focus`, `--danger`, `--success`, `--radius`, `--radius-sm`, `--radius-lg`, `--text-xs`, `--text-sm`, `--text-base`, `--text-md`, `--text-xl`, `--weight-medium`, `--weight-semibold`, `--weight-bold`, `--space-1` to `--space-5` and `--shadow`. The admin's content security policy allows no `style` attributes and no inline `<style>`. An editor is as wide as its form, which can be 320 px: use container queries.

## Building with Vite

```ts
// vite.config.ts
import { defineConfig } from "vite";
import { adminExtensionViteConfig } from "@aronia-cms/admin-extensions/vite";

export default defineConfig(adminExtensionViteConfig());
```

`adminExtensionViteConfig()` builds an ES library from `src/index.tsx` to `dist/`, with hashed `index-[hash].js` and `index-[hash].css`, the shared modules external, and writes `extension.json` beside them:

```json
{
  "api": 1,
  "script": "index-abc123.js",
  "styles": ["index-def456.css"]
}
```

Options: `entry` (default `src/index.tsx`), `outDir` (default `dist`), `root` (default `process.cwd()`), `sourcemap` (default `false`). `extensionManifest(script, styles)` makes the manifest object.

The build refuses a runtime import of `@aronia-cms/client` or any of its paths, because bundling a second copy would make `isAroniaError` answer `false` for the admin's errors. Import `isAroniaError` from `@aronia-cms/admin-extensions` and get the Authoring API client from `useAuthoring()`. Use `import type { JsonValue } from "@aronia-cms/client"` for types: `import type` is erased and stays allowed, while `import { type JsonValue } from "@aronia-cms/client"` is refused under `verbatimModuleSyntax` because it is a runtime import. The check also follows an alias to a file of the package.

Build against the oldest Aronia you support. A name added in a later Aronia does not exist in an older admin.

## What the admin does

- Imports the extension on first show, once for every field that uses it, and waits for its stylesheets before showing the editor.
- Keeps a box in the field's place while it loads, as high as the editor was last time in this browser.
- Falls back to the built-in editor, with a short hint over it and a `console.error` with the reason, when the extension is built for another API version, fails to import, does not load within 10 seconds, has no such editor, or throws. The fallback stays for as long as the field is shown, with the form's latest value, and the next form tries again.
- Never patches an extension field onto the preview page or edits it in place.

The host's declaration also decides whether the section shows: the person needs one of its operations. A section has no built-in page to fall back to. While its script loads (up to 10 seconds), the admin shows the section's title as the focused heading, then moves focus to the extension's `h1` unless the person moved it, so start every page with one. A missing script after an upgrade reloads the admin once per build; otherwise the failure page says what happened and offers Reload. Another API version, or a script without a section, gets a failure page that says to ask an administrator. A throw while drawing or in an effect gets the failure page, and the rest of the admin stays usable. Another address in the section tries again. The technical reason is only in the browser's console. A throw in an event handler goes only to the console.

This package is experimental and its API may change between releases.
