# Render a site with TanStack Start

Connect a TanStack Start app using the server handler, catch-all route, templates, and component views.

> **At a glance**
>
> `@aronia-cms/tanstack-start` connects a TanStack Start app to an Aronia host using a server handler, a `$.tsx` catch-all route, and a template registry.
>
> - Create the client in `src/server/cms.ts` with `ARONIA_URL` and, when needed, `ARONIA_READ_TOKEN` ([Set up a project](/docs/how-to/tanstack-start-front-end#set-up-a-project)).
> - Wrap the server entry with `aroniaHandler` ([The handler](/docs/how-to/tanstack-start-front-end#the-handler)). It handles preview, revalidation, statistics, and the page cache. See [TanStack Start package](/docs/ref/js/tanstack-start) for all options.
> - Resolve paths with `loadPage` in a server function, then render templates ([The catch-all page](/docs/how-to/tanstack-start-front-end#the-catch-all-page)). Missing routes throw `notFound`, gone paths throw `notFound` with status `410`, and redirects throw `redirect`.
> - Each template defines `head` as a static property ([Templates](/docs/how-to/tanstack-start-front-end#templates)). `RichText` requires `components` whenever a field allows components, and `usePage` reads the current page ([Component views](/docs/how-to/tanstack-start-front-end#component-views)).
> - Wrap extra reads such as menus in `withRequest` ([Lists and menus](/docs/how-to/tanstack-start-front-end#lists-and-menus)). Omit `site` and use `clientForRequest` in server routes for [several sites](/docs/how-to/tanstack-start-front-end#several-sites).

`@aronia-cms/tanstack-start` connects a TanStack Start app to an Aronia host. Its handler serves Aronia's endpoints and the page cache, a server function resolves the page, and a catch-all route renders it through a template registry. For how the adapter works, see [Headless front ends](/docs/topics/headless). For every option, see [TanStack Start package](/docs/ref/js/tanstack-start).

## Set up a project

The project template ships the front end alongside the host, the model, and the tests:

```sh
dotnet new aronia -n Example --frontend tanstack   # the default
```

Add `--starter blog` for a finished blog with numbered pages, search, a feed, and a component inside rich text to copy from.

The front end lives in `web/`. Running `dotnet aronia dev` or `aspire run` starts it with the database, the host, and the initial seed when the database is empty. By default, the front end runs on port 5181 and the host runs on port 5180. You can change these ports with `--web-port` and `--cms-port` when scaffolding, or through `dev.webPort` in `aronia.json`.

The front end reads from the host at `ARONIA_URL` and uses `ARONIA_READ_TOKEN` when configured. Only the development server and Vitest tests use a default address. Set `ARONIA_URL` when using another test runner, and always set it in production because the built server does not start without it. Run `npm run codegen` after changing the C# model to regenerate `src/aronia.gen.ts`.

The starter creates the client in a server-only module, so the host's URL and a read token never reach the browser:

```ts
// src/server/cms.ts
import { aroniaUrl, createClient } from "@aronia-cms/client";
import { schema, type Schema } from "../aronia.gen";

export const cms = createClient<Schema>({
  baseUrl: aroniaUrl("http://localhost:5180"), // ARONIA_URL; the address here is for development only
  schema,
  ...(process.env["ARONIA_READ_TOKEN"] ? { token: process.env["ARONIA_READ_TOKEN"] } : {}),
});
```

The TanStack starter sends a `Content-Security-Policy`, so the browser blocks scripts from other sites until you [allow them](/docs/how-to/deploy#allow-scripts-from-other-sites).

## The handler

`@aronia-cms/react` provides React components and hooks: `ComponentList`, `ComponentItem`, `RichText`, `Image`, `FieldHint`, `PageTemplate`, `PageProvider`, `defineTemplates`, `pageHead`, `PreviewProvider`, `PreviewBridge`, `useEditable`, `usePage`, and `usePreview`.

`@aronia-cms/tanstack-start` re-exports those (except `PreviewBridge`, which `AroniaPreview` mounts automatically) along with `AroniaPreview`, `AroniaStatistics`, `seoHead`, `routerNonce`, and `Form` from `@aronia-cms/forms/react`. Its `/server` entry point adds the server helpers (`aroniaHandler`, `loadPage`, `withRequest`, `clientForRequest`, `pathInput`, `cacheAtMost`, and `formStateOf`). Import `@aronia-cms/tanstack-start/server` only from server functions and `src/server.ts`.

`aroniaHandler` wraps TanStack Start's request handler in `src/server.ts`. It handles the preview routes, the revalidation endpoint, and the statistics collect endpoint (`/__aronia/collect`), and caches everything else in the page cache. Its `visitor` hook identifies a signed-in visitor from your app's own sign-in. Requests with a signed-in visitor neither read from nor fill the shared page cache.

```ts
// src/server.ts
import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";

const aronia = aroniaHandler();

export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
```

The handler options, including `site`, `visitor`, `contentSecurity`, and `deadlineMs`, are listed in [TanStack Start package](/docs/ref/js/tanstack-start#aroniahandler-options).

## The catch-all page

A server function resolves the path with `loadPage`. It sets the response's cache headers and throws redirects as the router's `redirect`, missing routes as `notFound`, and gone paths as `notFound` with status `410`:

```ts
// src/server/page.ts
import { createServerFn } from "@tanstack/react-start";
import { loadPage, pathInput } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";

export const resolvePage = createServerFn({ method: "GET" })
  .validator(pathInput)
  .handler(({ data: path }) => loadPage(cms, path));
```

The catch-all route, `src/routes/$.tsx`, loads the page, writes its head, and renders its template inside `AroniaPreview`:

```tsx
import { createFileRoute } from "@tanstack/react-router";
import { PageTemplate, AroniaPreview, pageHead, seoHead } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { resolvePage } from "../server/page";
import { templates } from "../templates";

export const Route = createFileRoute("/$")({
  loader: ({ location }) => resolvePage({ data: location.pathname }),
  head: ({ loaderData }) => {
    if (!loaderData) return {};
    const own = pageHead<Schema>(templates, loaderData.page);
    return seoHead(loaderData.page, { ...own, site: loaderData.site, noIndex: loaderData.preview !== null || own.noIndex === true });
  },
  component: CatchAll,
});

function CatchAll() {
  const { page, preview } = Route.useLoaderData();
  return (
    <AroniaPreview session={preview}>
      <PageTemplate<Schema> templates={templates} page={page} />
    </AroniaPreview>
  );
}
```

`loadPage` is described in [TanStack Start package](/docs/ref/js/tanstack-start#server-functions).

## Templates

In React, the registry holds the components themselves, and a template's `head` and `jsonLd` are static properties of its component:

```tsx
// src/templates/PageTemplate.tsx
import { RichText, useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Page, Schema } from "../aronia.gen";

export function PageTemplate({ entry }: TemplateProps<Schema, "page">) {
  const editable = useEditable();
  return (
    <article>
      <h1 {...editable(entry, "heading")}>{entry.fields.heading}</h1>
      <RichText value={entry.fields.body} />
    </article>
  );
}

PageTemplate.head = (entry: Page): TemplateHead => ({ description: entry.fields.summary });

// src/templates/index.ts
import { defineTemplates } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { PageTemplate } from "./PageTemplate";

export const templates = defineTemplates<Schema>()({ page: PageTemplate });
```

A missing template for a page type is a TypeScript error unless the registry has a `fallback`. `pageHead` forwards the template's `head` fields (`title`, `description`, `noIndex`, `canonical`, and `image`) to `seoHead`. The template and head helpers are described in [TanStack Start package](/docs/ref/js/tanstack-start#components) and [JavaScript packages reference](/docs/ref/js/client#aronia-cms-react).

## Lists and menus

A list can page with cursors or with numbered pages. Cursors are the default for "load more" links, exports, and reading every entry by following `next`. Numbered pages use `offset` with `count: "exact"`. `offset` is how many entries to skip, from `0` to `Aronia:Query:MaxOffset` (`10 000` by default), and `total` is the match count. Entries can move between pages when content changes between two reads. The [Query API reference](/docs/ref/query-api#paging) has the exact rules.

In TanStack Start, keep `page` as a raw string in `validateSearch`, validate it in the server function inside `withRequest`, and throw `notFound()` for an invalid or past-the-end page:

```ts
// src/server/page.ts (inside withRequest)
const raw = page ?? "1";
if (!/^[1-9][0-9]{0,4}$/.test(raw)) throw notFound();
const number = Number(raw);
const size = 9;
const list = await client.entries("post", {
  offset: (number - 1) * size, limit: size, count: "exact", sort: "-publishedOn",
});
if (number > 1 && list.items.length === 0) throw notFound();
const canonical = number === 1 ? undefined : `?page=${number}`;
```

Check that the offset fits `Aronia:Query:MaxOffset` before calling the operation, or the API refuses it with `usage`/`badInput`. Pass `canonical` to your head helper for each page's canonical URL, and add the page number to the title. The pager should link page 1 without `?page=1`, mark the current page with `aria-current="page"`, and shorten long gaps with `…`. The blog starter's `web-shared/src/paging.ts` and `AroniaStarter.Cms/Paging.cs` hold these rules.

A menu, a footer, or site settings usually need only the site and the locale. The address already gives the locale, so the shell's queries can run beside the page's own `resolve` instead of one round trip after it. In TanStack Start, the root loader and the page's loader already run together. Put the shell in a server function wrapped in `withRequest`, so its tags reach the response, and call it from the root route's loader:

```ts
// src/server/shell.ts
import { createServerFn } from "@tanstack/react-start";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";

export const readShell = createServerFn({ method: "GET" }).handler(() =>
  withRequest(cms, (client) => client.batch({
    main: client.q.singleton("menu", { key: "main" }),
  })),
);
```

```tsx
// src/routes/__root.tsx
export const Route = createRootRoute({
  loader: () => readShell(),
  component: Root,
});
```

Pass the locale to the singleton when the site has several. On a site with a host per locale, get it from the request with `localeOfRequest` rather than from the path.

For reads beyond the main page, wrap them in `withRequest(cms, (client, preview) => ...)` inside a server function so their cache tags are included on the page. The server function signatures are in [TanStack Start package](/docs/ref/js/tanstack-start#server-functions).

## Component views

A component field holds components of several types, and each type has a view. `ComponentList` picks the view for each component, and `ComponentItem` does the same for a field that holds only one:

```tsx
import { ComponentItem, ComponentList, type ComponentViewProps } from "@aronia-cms/tanstack-start";
import type { Article, FactBox, Hero, Quote } from "../aronia.gen";

export function ArticleBody({ entry }: { entry: Article }) {
  return (
    <>
      <ComponentItem value={entry.fields.factBox} of={entry} field="factBox" components={{ factBox: FactBoxView }} />
      <ComponentList items={entry.fields.sections} of={entry} field="sections" components={{ hero: HeroView, quote: QuoteView }} />
    </>
  );
}

function HeroView({ fields, edit }: ComponentViewProps<Hero>) {
  return (
    <section>
      <h2 {...edit("headline")}>{fields.headline}</h2>
      {fields.text !== null && <p {...edit("text")}>{fields.text}</p>}
    </section>
  );
}
```

React's `RichText` requires the `components` prop whenever the field allows components, with an entry per allowed type.

`ComponentList` and `ComponentItem` also accept a `props` argument, which can be an object or a function of the item. Its entries are spread onto each view after `fields`, `componentKey`, and `edit`. Passing any of those three keys or React's `key` in `props` is a TypeScript error. A view that needs extra props declares them on its props type (`ComponentViewProps<Hero> & { tone: string }`), and `ComponentViews<C, P>` carries `P`. The list infers `P` from `props` rather than from `components`, so a view that requires a prop the list doesn't supply is a type error.

```tsx
<ComponentList
  items={entry.fields.sections}
  of={entry}
  field="sections"
  components={views}
  props={(item) => ({ tone: item.type === "quote" ? "quiet" : "loud" })}
/>
```

React's `ComponentList` also takes `children(view, item)` to wrap each rendered view, for example in an `<li>`. A component without a view, or mapped to `null`, is omitted and not wrapped.

A view gets three things: the component's `fields`, its `componentKey`, and `edit`, which makes a field clickable in the [preview](/docs/topics/preview). `edit` already knows where the component is, so the same view works in a list, in its own field, in rich text, and as a shared component. For a component that holds nested components, pass its `edit` on: `<ComponentList items={fields.buttons} of={edit} field="buttons" ... />`.

In preview, a view can also render the placeholder of an empty field with `<FieldHint of={edit} field="headline" />`. See [Show placeholders on the previewed page](/docs/how-to/field-placeholders#show-placeholders-on-the-previewed-page).

A missing view is a type error. Because content can be newer than the deployed site, a component without a view is omitted at runtime and a warning is logged, rather than failing the page. To omit a type intentionally, pass `null`.

A component view can also read its current page without receiving a prop from the template. In React, call `usePage<Schema>()`, which `PageTemplate` provides (or `PageProvider` when rendering templates yourself). It returns the full resolved page (`entry`, `route`, `breadcrumbs`), or `null` outside a page.

In preview, text fields on that page carry stega marks like any other value. `id`, `type`, and `locale` are safe to compare directly, while text needs `stegaClean`. Because `usePage` is a React hook, pass needed values as props to islands that hydrate in the browser.

The props of each component are listed in [TanStack Start package](/docs/ref/js/tanstack-start#components).

## Several sites

One TanStack Start app can serve [several sites](/docs/topics/sites) from a single host, just as a Razor site does. Create the client without a `site` option so the adapter picks each request's site. In preview, it uses the preview token's site. Otherwise, it asks the host for the site whose origin or alias matches the request hostname.

The handler and `withRequest` bind the request's client with `forSite`, so a page's menus, singletons, and listings read from its own site, and a GraphQL document that declares `$site` gets it filled in. Because pages selected this way depend on the hostname, they vary on `Host` and the page cache keeps a copy per site.

For a site named under `Aronia:Sites`, host-based selection requires `Aronia:Sites:{site}:Origin` for each non-host-per-locale site, and `Aronia:Sites:{site}:Locales:{locale}:Origin` for every locale on a `HostPerLocale` site. A site-level `Origin` on a `HostPerLocale` site is a startup problem. A missing `Origin` on a non-`HostPerLocale` site only warns, outside development and when more than one site is served.

Outside development, a host serving several sites logs one warning naming each missing origin key, and API-only hosts still start. A site named under `Aronia:Sites` and missing a locale origin is refused at startup only outside development and test. An unnamed one only warns. Without origins, a multi-site front end cannot pick a site by hostname, and canonical links and sitemaps lack absolute URLs.

Server routes outside a page, such as `/sitemap.xml` and `/robots.txt`, get their client from `clientForRequest`, which binds it to the request's site. To pin the app to one specific site, pass `site` in the options of `loadPage` or `withRequest`. See [Add a second site](/docs/how-to/add-a-site) for a walkthrough.

A request on a host that matches no site returns not-found in `loadPage`. The site-selection order is listed in [Which site a request is for](/docs/ref/js/client#which-site-a-request-is-for).

## Check that it works

Start the project with `dotnet aronia dev` and open the front end at `http://localhost:5181`. Open the admin at `http://localhost:5180/admin` and edit a page in preview. The preview badge and click-to-edit work on the front end.

Check these pages:

- A page with a template renders that template. A missing template is a TypeScript error until you add one or define a `fallback`.
- A path that doesn't exist renders the 404 response from `notFound()`, and a gone path renders `410`.
- A missing component view is a TypeScript error and is omitted with a warning at runtime.
- `npm run codegen` after a model change updates `src/aronia.gen.ts` and flags any template you still need.

In production, the built-in page cache turns on only when you configure a revalidation secret. See [Caching](/docs/topics/caching) for the cache, its limits, and how a publish purges it. To test the front end, see [Test a front end with Playwright](/docs/how-to/test-a-front-end).

Source: https://getaronia.com/docs/how-to/tanstack-start-front-end
