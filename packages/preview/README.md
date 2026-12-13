# @aronia-cms/preview

Preview for [Aronia](https://github.com/oal/aronia), an open-source CMS for people and agents on .NET and PostgreSQL,
without a framework: the preview handshake (a token in the URL fragment, swapped for an HttpOnly cookie) and exit, the
bridge that refreshes the page when a draft changes, the preview badge, the visual-editing overlay the admin's preview
pane talks to, and `editable()` attributes that tie markup to fields.

```sh
npm install @aronia-cms/preview
```

Most sites use it through an adapter, which wires it up for you:
[`@aronia-cms/tanstack-start`](https://www.npmjs.com/package/@aronia-cms/tanstack-start) or
[`@aronia-cms/astro`](https://www.npmjs.com/package/@aronia-cms/astro). Use it directly to add preview to another
server-rendered framework.

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
