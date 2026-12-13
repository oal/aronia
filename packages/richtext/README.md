# @aronia-cms/richtext

Rich text for [Aronia](https://github.com/oal/aronia), an open-source CMS for people and agents on .NET and PostgreSQL:
the types of the ProseMirror-shaped document format, pure renderers and Markdown in both directions. No dependencies,
and it runs anywhere.

```sh
npm install @aronia-cms/richtext
```

```ts
import { toHtml, toPlainText } from "@aronia-cms/richtext";

const html = toHtml(article.fields.body);        // escaped HTML; unsafe link schemes render as text
const summary = toPlainText(article.fields.body);
```

Embedded components render through options you pass. For React, use `@aronia-cms/react`'s `RichText`.

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
