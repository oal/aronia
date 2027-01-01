# @aronia-cms/admin-extensions

The API and Vite build helper for Aronia admin extensions: field editors that run in the admin's page with the admin's React, components, language, messages and Authoring API client ([ADR 0047](../../docs/adr/0047-admin-extensions-run-in-the-admins-page.md), [docs/spec/13-admin.md#extensions](../../docs/spec/13-admin.md#extensions)).

An extension is a small ES module the host serves and the admin loads when a form first shows one of its editors. The host registers the extension and names its editors; a model field names one with `[Editor("{extension}/{editor}")]`; the host passes `{ api, base, script, styles, editors }` in `aronia-config`. The admin's import map provides `react`, `react-dom`, `react/jsx-runtime` and `@aronia-cms/admin-extensions` from the admin's own build, so there is one React and one set of contexts.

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

`EditorProps<V>` has `id`, `label`, `describedBy`, `value`, `onChange`, `readOnly`, `invalid`, `placeholder`, `problems` (the core's messages at or inside the field with paths relative to it) and `field` (`key`, `kind`, `required`). `value` is `V | null`, never `undefined`. `onChange` gives back the field's whole value; the form writes, saves, claims, conflicts and undoes it. `null` clears the field. A field that can't be empty goes back to having no value, so one with a default shows its default again.

An editor for an object draws the whole object. Problems inside it show only if the editor draws them with `FieldProblems`. `[ReadOnly]` and `[Hidden]` on an object's inner fields are not passed on: the editor decides.

`useAuthoring()` is the whole Authoring API client, and it follows the Authoring API's version, not this package's. The extension's script can do everything the signed-in person may.

The admin also provides: `useAdminLanguage()`, `useMessages({ en: {...}, nb: {...} })` (English where the language has no text), `useAuthoring()` (the `@aronia-cms/client/authoring` client), and `Button`, `TextInputField`, `TimeField` (a time of day as the admin's language writes it), `SelectField`, `CheckboxField`, `FieldProblems` (the core's messages, for the place inside your editor they are about) and `Notice`.

`TextInputField`, `SelectField` and `TimeField` take `id`, `hideLabel`, `describedBy`, `isReadOnly` and `isInvalid`. With `labelling: "input"`, pass `id` and `hideLabel` so the row's own label points at the one control.

Style the rest with CSS modules and the admin's own custom properties, which follow dark mode: `--text`, `--text-2`, `--surface`, `--surface-2`, `--border`, `--control-border`, `--accent`, `--focus`, `--danger`, `--radius`, `--text-sm` and `--space-1` to `--space-4`. The admin's content security policy allows no `style` attributes. An editor is as wide as its form, which can be 320 px: use container queries.

Outside the admin, the package provides types and constants only: using a function throws an error saying it can only be used inside the Aronia admin.

## Adding a section

An extension may also declare one section in C# with `.Section(s => s.Title("en", "Opening hours").Icon("clock").ShownFor("entries.find"))` (English title required, plus the admin's icon and operations). It is served at `/admin/{extension}` and listed in the panel, Find and the trail for people who have one of its operations.

```tsx
import { SectionLink, useMessages, type SectionProps } from "@aronia-cms/admin-extensions";

function HoursSection({ path, search }: SectionProps) {
  const t = useMessages({ en: { weekdays: "See weekdays" }, nb: { weekdays: "Se ukedagene" } });
  return (
    <div>
      <h1>Opening hours</h1>
      <SectionLink path={["weekdays"]} search={{ day: "monday" }}>{t("weekdays")}</SectionLink>
    </div>
  );
}

export default defineExtension({
  editors: { week: { component: WeekEditor, labelling: "group" } },
  section: { component: HoursSection },
});
```

`path` is the decoded path after the section's name (`["weekdays"]` at `/admin/opening-hours/weekdays`), and `search` has the address's values as text: `?page=2` gives `"2"`, and a key written twice gives a JSON list. `SectionLink` writes `"2"` as `?page=2`. `SectionLink` and `useSectionNavigate` move inside the same section; `EntryLink` opens an entry page, with an optional `locale` and `changeset`. `useLeaveQuestion(unsaved, texts)` asks in the admin's dialog before unsaved work is left, and on closing the tab; a search change alone does not ask.

A section has no built-in page to fall back to. While its script loads (up to 10 seconds), the admin shows the section's title as the focused heading, then moves focus to the extension's `h1` unless the person moved it, so start every page with one. The admin styles it, and it stays in the same place when it is first in your page. A missing script after an upgrade reloads the admin once per build; otherwise the failure page says what happened and offers Reload. Another API version, or a script without a section, gets a failure page that says to ask an administrator. A throw while drawing or in an effect gets the failure page, and the rest of the admin stays usable. Another address in the section tries again. The technical reason is only in the browser's console. A throw in an event handler goes only to the console.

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

Build against the oldest Aronia you support. A name added in a later Aronia does not exist in an older admin, and the extension then falls back to the built-in editor.

## What the admin does

- Imports the extension on first show, once for every field that uses it, and waits for its stylesheets before showing the editor.
- Keeps a box in the field's place while it loads, as high as the editor was last time in this browser.
- Falls back to the built-in editor, with a short hint over it and a `console.error` with the reason, when the extension is built for another API version, fails to import, does not load within 10 seconds, has no such editor, or throws. The fallback stays for as long as the field is shown, with the form's latest value, and the next form tries again.
- Never patches an extension field onto the preview page or edits it in place.

This package is experimental and its API may change between releases.
