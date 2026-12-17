# @aronia-cms/react

React components for [Aronia](https://github.com/oal/aronia), an open-source CMS for people and agents on .NET:
`ComponentList` and `ComponentItem` (a component field, each component by its view), `RichText` (embedded components through a typed registry, internal links by their URL), `Image` (`srcset`
from presets and width buckets, focal point, intrinsic size), the template registry that picks a component per entry
type, and preview with `editable()` attributes.

```sh
npm install @aronia-cms/react
```

```tsx
import { Image, RichText } from "@aronia-cms/react";

export function Article({ entry }) {
  return (
    <article>
      <Image asset={entry.fields.hero} sizes="(min-width: 60rem) 60rem, 100vw" />
      <RichText value={entry.fields.body} />
    </article>
  );
}
```

For TanStack Start, [`@aronia-cms/tanstack-start`](https://www.npmjs.com/package/@aronia-cms/tanstack-start) builds on
this package.

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
