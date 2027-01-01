# @aronia-cms/admin-extensions

The API and Vite build helper for Aronia admin extensions: field editors, and the components and hooks an extension's section draws its pages with ([ADR 0047](../../docs/adr/0047-admin-extensions-run-in-the-admins-page.md), [docs/spec/13-admin.md#extensions](../../docs/spec/13-admin.md#extensions)).

An extension is a small ES module the host serves and the admin loads when it is needed. The host registers the extension and names its editors. A model field names one with `[Editor("{extension}/{editor}")]`. The admin's import map provides `react`, `react-dom`, `react/jsx-runtime` and `@aronia-cms/admin-extensions` from the admin's own build, so there is one React and one set of contexts.

## Writing an editor

```tsx
import { defineExtension, useMessages, type EditorProps } from "@aronia-cms/admin-extensions";

function WeekEditor({ id, label, value, onChange, readOnly, invalid, describedBy }: EditorProps<string>) {
  const t = useMessages({
    en: { picked: "Week: {value}" },
    nb: { picked: "Uke: {value}" },
  });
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

`EditorProps<V>` has `id`, `label`, `describedBy`, `value`, `onChange`, `readOnly`, `invalid`, `placeholder`, `problems` and `field`. `value` is `V | null`, never `undefined`. `onChange` gives back the field's whole value; `null` clears the field. A field that can't be empty goes back to having no value, so one with a default shows its default again.

An editor for an object draws the whole object. `[ReadOnly]` and `[Hidden]` on an object's inner fields are not passed on: the editor decides. Problems inside the object show only if the editor draws them with `FieldProblems`.

The editor components are `TextInputField`, `TimeField`, `SelectField`, `CheckboxField`, `FieldProblems`, `Button`, `Notice`, `Badge` and `TextAreaField`. `Button` also takes `icon` (a name from `AdminIconName`), `tip` (a tooltip on hover or focus) and `testId`. `Notice` takes `testId`.

## Drawing a section's page

These are the admin's own components and hooks, so a section keeps the admin's look, language, focus and dialogs.

```tsx
import {
  Badge,
  Button,
  DocumentPage,
  DocumentPart,
  EmptyDocument,
  SectionTabs,
  useMessages,
} from "@aronia-cms/admin-extensions";

function FormsPage() {
  const t = useMessages({
    en: {
      title: "Contact us",
      forms: "Forms",
      inbox: "Inbox",
      spam: "Spam",
      submissions: { one: "{count} submission", other: "{count} submissions" },
    },
    nb: {
      title: "Kontakt oss",
      forms: "Skjemaer",
      inbox: "Innboks",
      spam: "Søppelpost",
      submissions: { one: "{count} innsending", other: "{count} innsendinger" },
    },
  });
  return (
    <DocumentPage title={t("title")} trail={[{ label: t("forms") }]} description={t("submissions", { count: 12 })} badge={<Badge tone="success">Live</Badge>}>
      <SectionTabs
        label="Form sections"
        tabs={[
          { label: t("inbox"), path: ["f1"], count: 12, current: true },
          { label: t("spam"), path: ["f1", "spam"], count: 0 },
        ]}
        link={(props) => (
          <a
            href={`#${props.path.join("/")}`}
            className="tab"
            aria-current={props.current ? "page" : undefined}
            data-testid={props.testId}
          >
            {props.children}
          </a>
        )}
      />
      <DocumentPart title="Details">
        <dl>
          <dt>Submissions</dt>
          <dd>12</dd>
        </dl>
      </DocumentPart>
    </DocumentPage>
  );
}
```

`SectionTabs` takes the links of the section as a small adapter, `link`. The admin's `SectionLink` is passed there: it receives `path`, `search`, `current`, `testId` and `children`, and adds the `tab` class and `aria-current="page"` when `current` is true. Counts are written in the admin's language, and `0` shows while `null` or `undefined` does not. A tab's `testId` gives its count the same id with `-count` after it. Tabs that don't fit scroll sideways, and the current one is brought into view.

The document components are:

- `DocumentPage`: the page's `title`, which is its heading and its last step in the bar. `trail` is the steps before it, `description` a line under the heading, `badge` its state beside the name, `tools` the quieter buttons beside the heading, and `mainAction` the one main action, in the bar.
- `DocumentPart`: a part of the document in a card, with `title`, `description`, `badge`, `tools` and children. Set `bare` when what it holds has a card of its own, such as a table. Give it an `id` only when something points at its heading.
- `EmptyDocument`: why there is nothing, with an `icon`, a `title` and optional children. It draws a card, or uses the card of the `DocumentPart` it is in.

To say what was just done, draw a `Toast`. To say what went wrong, draw a `ProblemNotice` first in the page.

The other components are:

- `Badge`: a small label with a `tone` of `neutral`, `accent`, `changeset`, `success`, `warning` or `danger`, and a `testId`.
- `TextAreaField`: the admin's text area with `label`, `value`, `onChange`, `description`, `errorMessage`, `isInvalid`, `isRequired`, `isDisabled`, `maxLength`, `rows` and `autoFocus`.
- `Loading`: a quiet status line with a `label`.
- `ProblemNotice`: `error` drawn as the admin draws a problem, with optional children for what to do.
- `NotFound`: the admin's page not found.
- `Icon`: the admin's stroke icons by `AdminIconName`, the same short list as the section's icon in C#.
- `SiteName`: `site` as an id, drawn with the site's mark and its name in the UI language. Nothing for `null` or before the sites are read.
- `Toast`: the admin's toast, with a `ToastMessage` (`id`, `text`, optional `action` and `link`), or `null` for nothing, and `onClose`. Draw it once in the section. While a `Drawer` is open the toast is drawn in the drawer, so its button can be reached.
- `Button`: the admin's button, with `icon`, `tip` and `testId` in addition to its variants, sizes and states. `tip` also names a button that has only an icon.
- `Notice`: the admin's notice, with `tone`, `title`, `children`, `role` and `testId`.

### Dialogs and drawers

`Dialog` and `Drawer` wrap the admin's own React Aria dialogs. Never import `react-aria-components` in an extension. Both are drawn while they are mounted, and call `onClose` when Escape or a press outside dismisses them, unless `isDismissable` is false.

```tsx
{open ? (
  <Dialog
    title="Delete the submission?"
    role="alertdialog"
    onClose={close}
    actions={
      <>
        <Button onPress={close}>Cancel</Button>
        <Button variant="danger" onPress={remove}>Delete</Button>
      </>
    }
  >
    <p>It goes away for good.</p>
  </Dialog>
) : null}
```

```tsx
{opened ? (
  <Drawer title={opened.name} description={dateTime(opened.receivedAt)} onClose={close} actions={<Button variant="primary" onPress={handle}>Mark as handled</Button>}>
    <p>{opened.text}</p>
  </Drawer>
) : null}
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

Focus moves into the dialog or drawer when it opens and goes back to what opened it when it closes. When the focused control is disabled or taken away, focus goes to the dialog or drawer itself, never to `body`, so Escape and the keyboard keep working. A select's list, a toast or another dialog over it keeps its own focus. When dialogs are stacked, Escape closes the topmost one first.

## Hooks and helpers

- `useAuthoring()` is the whole Authoring API client (`@aronia-cms/client/authoring`), at the Authoring API's version, not this package's. It can do everything the signed-in person may.
- `useMe()` is the signed-in person as an actor (access.mine's actor), or `null` while the admin has not read them.
- `useActorName()` returns `(actor) => string`, naming an actor the way the admin does: a known person's name, `Local developer`, `Aronia`, a service's client, or the id.
- `useAdminLanguage()` is the UI language's code, such as `en` or `nb`.
- `useFormats()` gives `dateTime`, `relative`, `day`, `number` and `languageName`, all in the admin's UI language. `dateTime` is medium length, `relative` takes an optional `now`, `day` is a UTC day short or long, and `languageName` names a language such as `nb`.
- `useMessages(messages)` gives `t(key, params)`. Numbers in `params` are written in the admin's language. A text missing in the language shows in English. A key missing in English is a type error.
- `dryRun(api, operation, input, options?)` runs a typed call as a dry run and returns `{ result, token }`.
- `confirmed(token, options?)` gives the real call's options with the dry run's `confirmToken` when there was one.
- `dryRunOutdated(error)` says whether a confirmed call was refused because its dry run was out of date (`badConfirmToken`, `approvalStale` or `contentChanged`).
- `isAroniaError(error, code?)` is the admin's own copy of the client's check. Import it from this package, never from `@aronia-cms/client`.

### Plurals

A message catalog's values are text or plural forms. `other` is required and the rest are optional: `zero`, `one`, `two`, `few`, `many` and `other`.

```tsx
const t = useMessages({
  en: { submissions: { one: "{count} submission", other: "{count} submissions" } },
  nb: { submissions: { one: "{count} innsending", other: "{count} innsendinger" } },
  fr: {
    submissions: {
      one: "{count} envoi",
      many: "{count} envois",
      other: "{count} envois",
    },
  },
});
t("submissions", { count: 3 });
```

The form is chosen by `Intl.PluralRules` in the admin's language, from the number given as `count`. A plural message requires `count: number` in the type.

## Types

The package exports these public types beside the functions and components: `AdminExtension`, `AdminIconName`, `AdminActor`, `ActorLike`, `BadgeTone`, `BadgeProps`, `TextAreaFieldProps`, `LoadingProps`, `ProblemNoticeProps`, `DocumentCrumb`, `DocumentPageProps`, `DocumentPartProps`, `EmptyDocumentProps`, `SectionTab`, `SectionTabLinkProps`, `SectionTabsProps`, `ToastMessage`, `ToastProps`, `DialogProps`, `DrawerProps`, `SiteNameProps`, `IconProps`, `Formats`, `DryRun`, `Plural`, `Message`, `MessageCatalogs`, `MessageKeyOf`, `Translate`, and the Authoring API's `AuthoringClient`, `AuthoringCallOptions`, `AuthoringInput`, `AuthoringOperationName` and `AuthoringResult`.

## Styling

Style with CSS modules and the admin's own custom properties, which follow dark mode: `--text`, `--text-2`, `--surface`, `--surface-2`, `--surface-3`, `--border`, `--control-border`, `--accent`, `--accent-soft`, `--focus`, `--danger`, `--success`, `--radius`, `--text-sm`, `--space-1` to `--space-4` and `--shadow`. The admin's content security policy allows no `style` attributes and no inline `<style>`. An editor is as wide as its form, which can be 320 px: use container queries.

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

The build refuses a runtime import of `@aronia-cms/client` or any of its paths, because bundling a second copy would make `isAroniaError` answer `false` for the admin's errors. Import `isAroniaError` from `@aronia-cms/admin-extensions` and get the Authoring API client from `useAuthoring()`. Type-only imports from `@aronia-cms/client` and `@aronia-cms/client/authoring` are erased and stay allowed.

Build against the oldest Aronia you support. A name added in a later Aronia does not exist in an older admin.

## What the admin does

- Imports the extension on first show, once for every field that uses it, and waits for its stylesheets before showing the editor.
- Keeps a box in the field's place while it loads, as high as the editor was last time in this browser.
- Falls back to the built-in editor, with a short hint over it and a `console.error` with the reason, when the extension is built for another API version, fails to import, does not load within 10 seconds, has no such editor, or throws. The fallback stays for as long as the field is shown, with the form's latest value, and the next form tries again.
- Never patches an extension field onto the preview page or edits it in place.

This package is experimental and its API may change between releases.
