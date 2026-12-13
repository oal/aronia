# @aronia-cms/tanstack-start

The [TanStack Start](https://tanstack.com/start) adapter for [Aronia](https://github.com/oal/aronia), an open-source CMS
for people and agents on .NET and PostgreSQL: preview-aware page loading for one catch-all route, the template registry,
the preview routes and bridge, the revalidate endpoint with a page cache that a publish purges by tag, and SEO head
helpers. It re-exports `@aronia-cms/react`.

```sh
npm install @aronia-cms/tanstack-start @aronia-cms/client
```

```ts
// src/server.ts: the preview routes, the revalidate endpoint and the page cache around TanStack Start's handler
import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";

const aronia = aroniaHandler();
export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
```

The quickest start is the project template, which sets up the catch-all route, templates and preview:
`dotnet new install Aronia.Templates` and `dotnet new aronia --frontend tanstack`.

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
