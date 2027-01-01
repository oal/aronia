# Admin extensions package

Props, hooks, components, build options, and host registration for @aronia-cms/admin-extensions.

## `@aronia-cms/admin-extensions`

An admin extension is a script that adds editors for fields to the admin. This page covers the npm package and the registration on the host. Follow [Give a field its own editor](/docs/how-to/field-editor) to make one.

> **Warning: The API is experimental**
>
> It may change in any release. Build against the oldest version of Aronia you support, since a name added later doesn't exist in an older admin.

| Entry | For |
| --- | --- |
| `@aronia-cms/admin-extensions` | `defineExtension`, the editor's types, hooks, and components. They work only inside the admin. |
| `@aronia-cms/admin-extensions/vite` | The build configuration. Needs `vite` 8 or later. |

### `defineExtension`

The entry module's default export is `defineExtension({ editors })`. `editors` maps an editor's name to:

- `component`: a React component that takes `EditorProps<V>`, where `V` is the value's type.
- `labelling`: `"input"` for one control, which the field's label points at through `id`, or `"group"` for several. Without it, the built-in editor's is used.

### `EditorProps<V>`

| Prop | Type | What it is |
| --- | --- | --- |
| `value` | `V | null` | The field's value, `null` when it is empty |
| `onChange` | `(value: V | null) => void` | Gives back the whole value. `null` clears the field. A field that can't be empty goes back to having no value, so one with a default shows its default again. |
| `readOnly` | `boolean` | The person can't change the field now. Changes are ignored. |
| `id`, `label`, `describedBy` | `string` | The control's id, its label, and the ids of the texts that describe it (`describedBy` may be `undefined`) |
| `placeholder` | `string | null` | The hint for an empty field |
| `invalid` | `boolean` | The core has a problem with the field or something in it |
| `problems` | `EditorProblem[]` | The problems, each with `path` (relative to the field, `""` for the field itself), `code`, and `message` |
| `field` | `EditorField` | The field's `key`, `kind`, and whether it is `required` |

An editor for a plain object draws the whole object. Show problems inside it with `FieldProblems`. `[ReadOnly]` and `[Hidden]` on the object's own fields aren't passed on.

### Hooks

- `useMessages({ en, nb, … })` returns `t(key, params)` with your texts in the admin's language, or in English where the language has none. Write a parameter as `{name}`. Declare the texts with `as const` when they are outside the call, or TypeScript doesn't see the parameters.
- `useAdminLanguage()` returns the admin's language code.
- `useAuthoring()` returns the signed-in person's [Authoring API client](/docs/ref/js/client). It follows the Authoring API's version, not this package's.

### Components

`Button`, `TextInputField`, `SelectField`, `TimeField`, `CheckboxField`, `FieldProblems`, and `Notice` look and behave like the admin's own.

`TextInputField`, `SelectField`, and `TimeField` take `id`, `hideLabel`, `describedBy`, `isReadOnly`, and `isInvalid`. With `labelling: "input"`, pass the editor's `id` and `hideLabel`.

### Styles

Import a CSS module. TypeScript needs `"types": ["vite/client"]` in `tsconfig.json` for it. These custom properties follow the admin's light and dark mode: `--text`, `--text-2`, `--surface`, `--surface-2`, `--border`, `--control-border`, `--accent`, `--focus`, `--danger`, `--radius`, `--text-sm`, and `--space-1` to `--space-4`.

The form can be as narrow as 320 px, so use container queries rather than media queries. The admin's content security policy refuses `style` attributes in HTML and requests to other origins. Call another service through an endpoint on your host.

### `adminExtensionViteConfig(options)`

| Option | Default | What it is |
| --- | --- | --- |
| `entry` | `src/index.tsx` | The entry module |
| `outDir` | `dist` | Where the files are written |
| `root` | The current folder | The folder the others are relative to |
| `sourcemap` | `false` | Whether to write source maps |

The build writes the script, its styles, and `extension.json`, which names them and the version of the API. React and this package come from the admin. Every other dependency is bundled.

## `AddAdminExtension`

```csharp
cms.AddAdminExtension("rating", extension => extension
    .Files(typeof(RatingExtensions).Assembly, "rating")
    .Editor("stars"));
```

- The name has lowercase letters, digits, and hyphens, and starts with a letter. At most 64 characters.
- `Files(assembly, prefix)` takes the embedded resources whose logical names start with `{prefix}/`. `extension.json` must be at the root.
- `Editor(name)` adds an editor, which a field names as `[Editor("rating/stars")]`. Letters and digits, starting with a lowercase letter. At most 64 characters.

Without `AddAdmin()`, it does nothing.

| At startup | What the host does |
| --- | --- |
| A name or an editor registered twice, or an invalid name | Doesn't start |
| No files, no valid `extension.json`, or a file it names is missing | Doesn't start |
| An extension built for another version of the API | Logs a warning. The admin uses the built-in editor. |
| A field names an editor that no extension has | Logs a warning. The admin uses the built-in editor. |

## When the built-in editor takes over

The admin loads an extension the first time a form shows one of its editors. It uses the built-in editor, with a line above it that says so, when the script:

- was built for another version of the API
- can't be loaded, or takes more than 10 seconds
- has no editor of that name
- throws while it draws

The value is kept. The next form tries the extension again. The reason is in the browser's console.

Source: https://getaronia.com/docs/ref/js/admin-extensions
