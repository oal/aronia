# @aronia-cms/tanstack-start

The [TanStack Start](https://tanstack.com/start) adapter for [Aronia](https://github.com/oal/aronia), an open-source CMS
for people and agents on .NET: preview-aware page loading for one catch-all route, the template registry,
the preview routes and bridge, the revalidate endpoint with a page cache that a publish purges by tag, and SEO head
helpers. It re-exports `@aronia-cms/react`.

```sh
npm install @aronia-cms/tanstack-start @aronia-cms/client
```

```ts
// src/server.ts: the preview routes, the revalidate endpoint and the page cache around TanStack Start's handler
import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";

const aronia = aroniaHandler({ contentSecurity: { scripts: [] } }); // what pages may load beyond the site: its Content-Security-Policy
export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
```

With `contentSecurity`, give the router its nonce: `createRouter({ routeTree, ssr: routerNonce() })` (`routerNonce` from `@aronia-cms/tanstack-start`).
Who may show the site in a frame is `frameAncestors: ["https://partner.example.com"]`, with or without `contentSecurity`.
Outside development the server starts only with `ARONIA_URL`, the CMS's address, or with `aroniaHandler({ baseUrl })`.

One time limit covers a whole page view: `aroniaHandler({ deadlineMs: 10_000 })` is the default (10 seconds, `0` turns it off) and shares one deadline between every `loadPage` and `withRequest` of that request, retries included. A read that runs out throws a `DeadlineError` (`unavailable`/`deadline`), late reads fail at once, and the error answer is `no-store` and never cached. Preview's routes and stream, statistics, the revalidate endpoint and change feeds are not limited.

For members-only content, `aroniaHandler({ visitor: (request) => … })` is the hook Astro has: it returns `{ groups }` for a signed-in visitor or `null` otherwise. A signed-in visitor's request neither reads from nor fills the shared page cache, its final answer is `private, max-age=0` unless already `private` or `no-store` (errors are `no-store`), and `loadPage`/`withRequest` read for that visitor unless they name one themselves. The hook is always asked, also with a preview cookie; any answer to a request carrying one is never public: `private, no-store` in a valid preview, at least `private, max-age=0` otherwise. A hook that throws answers 500 with `no-store` and the security headers, never the cached public page. `client.withDeadline(null)` drops the page limit for a server function's own client.

Forms: `aroniaHandler({ forms: { visitorAddress } })` mounts `POST /__aronia/form`, which forwards each submission to the CMS with the service token `ARONIA_FORMS_TOKEN` (or `forms.token`) and waits at most ten seconds. `visitorAddress(request)` has no default: it returns the visitor's address from the site's own request, after whatever proxy the site trusts, for the rate limit only. The site is `forms.site`, else the handler's `site`, else `main` (in preview the session's site). A page reads a form's state with `formStateOf(formId, instance)` from `@aronia-cms/tanstack-start/server` and draws it with `<Form>` from `@aronia-cms/forms/react` (re-exported here). A plain post with problems is drawn again with status `422`, outside the page cache and `no-store`; a request with the sent cookie or the form's query parameter never reads from or fills the page cache. See [`@aronia-cms/forms`](../forms/README.md) for the components, replacing an input or the whole form, and adding languages.

The quickest start is the project template, which sets up the catch-all route, templates and preview:
`dotnet new install Aronia.Templates` and `dotnet new aronia --frontend tanstack`.

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
