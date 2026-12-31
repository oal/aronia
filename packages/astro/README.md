# @aronia-cms/astro

The [Astro](https://astro.build) adapter for [Aronia](https://github.com/oal/aronia), an open-source CMS for people and
agents on .NET: middleware with the preview routes, the revalidate endpoint, the forms endpoint (`/__aronia/form`) and a page cache that a
publish purges by tag (with `Cache-Tag` and `Cache-Control` from what a page read), page resolution for one catch-all
route, the template registry, the `ComponentList`, `ComponentItem`, `RichText`, `Image`, `SeoHead`, `AroniaPreview` and statistics components, editable attributes,
and a content layer loader over routes and the change feed.

```sh
npm install @aronia-cms/astro @aronia-cms/client
```

```ts
// src/middleware.ts
import { aroniaMiddleware } from "@aronia-cms/astro";
import { cms } from "./cms"; // createClient<Schema>(…) from @aronia-cms/client

export const onRequest = aroniaMiddleware(cms);
```

```js
// astro.config.mjs: what pages may load beyond the site (their Content-Security-Policy), and a server that starts only with ARONIA_URL
import { aronia } from "@aronia-cms/astro/integration";

export default defineConfig({ output: "server", integrations: [aronia({ contentSecurity: { scripts: [] } })] });
```

The middleware uses the client's address for the CMS. Who may show the site in a frame is its option too: `aroniaMiddleware(cms, { frameAncestors: ["https://partner.example.com"] })`. Forms are mounted with `aroniaMiddleware(cms, { forms: {} })`: `POST /__aronia/form` forwards each submission to the CMS with the service token `ARONIA_FORMS_TOKEN` (or `forms.token`), the site `forms.site`, else the middleware's `site`, else `main`, and the visitor's address from Astro's `clientAddress` (never a header Aronia reads). A plain post with problems is drawn again as the posted page with status `422`, outside the page cache and `no-store`; a request with the sent cookie or the form's query parameter never reads from or fills the page cache, and its answer has no cache tag. The posted page is rendered as a `GET` through the site's whole middleware chain. Astro has no public API to tell a page route from an endpoint before rendering, so an endpoint at a posted page address runs as a `GET` of that address. See [`@aronia-cms/forms`](../forms/README.md) for the Astro `<Form>` component from `@aronia-cms/forms/astro`; give each copy of a form on one page its own `instance` (`0`, `1`, ...), as on React.

Behind a proxy that ends TLS, list the site's public host in Astro's `security.allowedDomains` and have the proxy send `X-Forwarded-Proto: https` (and `X-Forwarded-Host` when it changes the host). Astro's own `security.checkOrigin` stays on: without the public host allowed, it refuses a plain form post that has no `Sec-Fetch-Site` before the middleware runs. Astro also trusts `X-Forwarded-For` for `clientAddress` only for hosts in `allowedDomains`.
One time limit covers a whole page view: `aroniaMiddleware(cms, { deadlineMs: 10_000 })` is the default (10 seconds, `0` turns it off) and shares one deadline between every read the page, its layout, its error page and the site's own endpoints make. A read that runs out throws a `DeadlineError` (`unavailable`/`deadline`), late reads fail at once, and the 500 answer is `no-store`, never cached, with the security headers. An endpoint that needs longer calls `Astro.locals.aronia.client.withDeadline(null)`. The `visitor` hook is always asked, also with a preview cookie; any answer to a request carrying one is never public: `private, no-store` in a valid preview, at least `private, max-age=0` otherwise. A throwing `visitor` hook gives the 500 page with `no-store` and the security headers, never the cached public page. Static (prerendered) builds, preview's routes and stream, statistics and change feeds are not limited.
With `contentSecurity`, Astro writes its policy over one that a page sets with `Astro.response.headers`: a page that nobody may frame says
`Astro.csp?.insertDirective("frame-ancestors 'none'")` in its frontmatter. A policy on an endpoint's own `Response`, or set by a middleware after `aroniaMiddleware` in a `sequence`, wins.
A site whose client doesn't get its address from `ARONIA_URL` gives the integration `requireUrl: false`.

The quickest start is the project template, which sets up the catch-all page, templates and preview:
`dotnet new install Aronia.Templates` and `dotnet new aronia --frontend astro`.

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
