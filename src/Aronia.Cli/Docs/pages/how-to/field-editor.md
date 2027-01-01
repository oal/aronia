# Give a field its own editor

Write an editor in React for a field, build it with your host, and name it in the content model.

Replace the admin's built-in input for a field with an editor of your own. This guide gives a whole number a row of stars to pick from. You need Node 22.13 or later beside the .NET SDK.

> **Warning: The API is experimental**
>
> An extension built for one version of Aronia may need changes for the next. When it no longer fits, the admin shows the built-in editor.

## 1\. Name the editor in the model

Mark the field with `[Editor("{extension}/{editor}")]`:

```csharp
[Editor("rating/stars"), Range(1, 5), Display("Rating")]
public int? Rating { get; init; }
```

The attribute changes only the admin. Storage, the APIs, and the schema plan stay as they are, and `[Range]` still decides what can be published. [Field attributes](/docs/ref/field-types) lists the fields that can have an editor of their own.

## 2\. Write the editor

Make a class library with the editor's npm project in a folder named `admin`:

```text
Example.RatingEditor/
  Example.RatingEditor.csproj
  RatingExtensions.cs
  admin/
    package.json
    tsconfig.json
    vite.config.ts
    src/index.tsx
```

In `admin/package.json`:

```json
{
  "name": "rating-editor",
  "private": true,
  "type": "module",
  "scripts": { "build": "tsc --noEmit && vite build" }
}
```

Install the packages there. Use the version of `@aronia-cms/admin-extensions` that matches your Aronia packages:

```sh
npm install -D @aronia-cms/admin-extensions@0.1.0-preview.28 @aronia-cms/client@0.1.0-preview.28 react@19 @types/react@19 typescript vite@8
```

In `admin/tsconfig.json`:

```json
{
  "compilerOptions": {
    "target": "ES2022",
    "module": "ESNext",
    "moduleResolution": "Bundler",
    "lib": ["ES2022", "DOM"],
    "jsx": "react-jsx",
    "strict": true,
    "skipLibCheck": true,
    "types": ["vite/client"],
    "noEmit": true
  },
  "include": ["src"]
}
```

In `admin/vite.config.ts`:

```ts
import { adminExtensionViteConfig } from "@aronia-cms/admin-extensions/vite";
import { defineConfig } from "vite";

export default defineConfig(adminExtensionViteConfig());
```

In `admin/src/index.tsx`:

```tsx
import { Button, defineExtension, useMessages, type EditorProps } from "@aronia-cms/admin-extensions";

const messages = {
  en: { clear: "Clear" },
  nb: { clear: "Fjern" },
} as const;

function StarsEditor({ id, value, onChange, readOnly, describedBy }: EditorProps<number>) {
  const t = useMessages(messages);
  return (
    <div>
      {[1, 2, 3, 4, 5].map((stars) => (
        <label key={stars}>
          <input
            type="radio"
            name={id}
            aria-describedby={describedBy}
            checked={value === stars}
            disabled={readOnly}
            onChange={() => onChange(stars)}
          />
          {stars}
        </label>
      ))}
      {value !== null && !readOnly ? <Button variant="quiet" onPress={() => onChange(null)}>{t("clear")}</Button> : null}
    </div>
  );
}

export default defineExtension({
  editors: { stars: { component: StarsEditor, labelling: "group" } },
});
```

The editor gets the field's value and gives back a whole new one. `null` is an empty field. The admin saves the value, handles conflicts, and draws the label and the field's problems. See the [reference](/docs/ref/js/admin-extensions) for the other props and components.

## 3\. Build and embed it

Build the editor with the class library, and embed the files it makes. In a project made from the template, add the version to `Directory.Packages.props` unless it is there already:

```xml
<PackageVersion Include="Aronia.AspNetCore" Version="$(AroniaVersion)" />
```

In a project without central package versions, put `Version` on the `PackageReference` instead. In `Example.RatingEditor.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <DefaultItemExcludes>$(DefaultItemExcludes);admin/**</DefaultItemExcludes>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Aronia.AspNetCore" />
  </ItemGroup>
  <Target Name="BuildEditor" BeforeTargets="AssignTargetPaths" Condition="'$(DesignTimeBuild)' != 'true'">
    <Exec Command="npm ci" WorkingDirectory="admin" Condition="!Exists('admin/node_modules')" />
    <Exec Command="npm run build" WorkingDirectory="admin" />
    <ItemGroup>
      <EditorFile Include="admin/dist/**" />
      <EmbeddedResource Include="@(EditorFile)" LogicalName="rating/%(EditorFile.RecursiveDir)%(EditorFile.Filename)%(EditorFile.Extension)" WithCulture="false" />
    </ItemGroup>
  </Target>
</Project>
```

## 4\. Register it on the host

In `RatingExtensions.cs`:

```csharp
using Aronia.AspNetCore;
using Aronia.Hosting;

namespace Example.RatingEditor;

public static class RatingExtensions
{
    public static AroniaBuilder AddRatingEditor(this AroniaBuilder cms) =>
        cms.AddAdminExtension("rating", extension => extension
            .Files(typeof(RatingExtensions).Assembly, "rating")
            .Editor("stars"));
}
```

`"rating"` in `Files` is the folder name from `LogicalName`. Reference the class library from the host, and call the method beside `AddAdmin()`:

```csharp
using Example.RatingEditor;

builder.AddAronia(cms => cms
    // …
    .AddAdmin()
    .AddRatingEditor());
```

## Check that it worked

Start the host and open an entry of the type. The field shows the stars, and a choice is still there after a reload.

- **The field shows a number input, with a line saying that the usual editor isn't available.** The browser's console says why.
- **It shows a number input without that line.** The host has no extension with that name. The host's log warns about it at startup.
- **The host doesn't start.** The message names the extension and what to correct.

To share the editor with other sites, pack the class library as a NuGet package. Tell its users that the script [can do everything the signed-in person may](/docs/topics/content-model#editors-of-your-own).

Source: https://getaronia.com/docs/how-to/field-editor
