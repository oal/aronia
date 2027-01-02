# Render a site with Astro

Connect an Astro front end using the middleware, catch-all page, templates, component views, and static builds.

> **At a glance**
>
> `@aronia-cms/astro` connects an Astro site to an Aronia host using middleware, a `[...path].astro` catch-all page, and a template registry.
>
> - Create the client in a server-only module with `ARONIA_URL` and, when needed, `ARONIA_READ_TOKEN` ([Set up a project](/docs/how-to/astro-front-end#set-up-a-project)).
> - The [middleware](/docs/how-to/astro-front-end#the-middleware) handles preview, revalidation, and statistics, attaches `Astro.locals.aronia`, and sets `Cache-Tag` and `Cache-Control`. In production, set `ARONIA_ALLOWED_HOSTS` and never set `security.allowedDomains` to `[{}]`.
> - [The catch-all page](/docs/how-to/astro-front-end#the-catch-all-page) calls `resolvePage`. `404` and `410` render `src/pages/404.astro`, `500` renders `src/pages/500.astro`, and static builds use `@aronia-cms/astro/loader` ([Static builds](/docs/how-to/astro-front-end#static-builds)). Unless `404.astro` is prerendered, a `410` returns a short plain-text response.
> - Register templates with `defineTemplates` ([Templates](/docs/how-to/astro-front-end#templates)) and render components with `RichText`, `ComponentList`, and `ComponentItem` ([Component views](/docs/how-to/astro-front-end#component-views)). Missing templates and views fail TypeScript compilation unless you add a `fallback` or map a type to `null`.
> - Omit `site` to serve [several sites](/docs/how-to/astro-front-end#several-sites) by hostname, and read lists in page frontmatter ([Lists and menus](/docs/how-to/astro-front-end#lists-and-menus)). See [Astro package](/docs/ref/js/astro) for all options.

`@aronia-cms/astro` connects an Astro site to an Aronia host. Its middleware serves Aronia's endpoints and attaches a request-scoped client, a catch-all page resolves every path, and a template registry renders each page type. For how the adapter works, see [Headless front ends](/docs/topics/headless). For every option, see [Astro package](/docs/ref/js/astro).

## Set up a project

The project template ships the front end alongside the host, the model, and the tests:

```sh
aronia new Example --frontend astro --yes
```

Without the CLI installed, [Create a project](/docs/tutorial/create-a-project) shows the `dnx` command. Add `--starter blog` for a finished blog with numbered pages, search, a feed, and a component inside rich text to copy from.

The front end lives in `web/`. Running `dotnet aronia dev` or `aspire run` starts it with the database, the host, and the initial seed when the database is empty. By default, the front end runs on port 5181 and the host runs on port 5180. You can change these ports with `--web-port` and `--cms-port` when scaffolding, or through `dev.webPort` in `aronia.json`.

The front end reads from the host at `ARONIA_URL` and uses [`ARONIA_READ_TOKEN`](/docs/how-to/restrict-content#read-tokens) when configured. Only the development server and Vitest tests use a default address. Set `ARONIA_URL` when using another test runner, and always set it in production because the built server does not start without it. Run `npm run codegen` after changing the C# model to regenerate `src/aronia.gen.ts`.

The starter creates the client in a server-only module, so the host's URL and a read token never reach the browser:

```ts
// src/cms.ts
import { aroniaUrl, createClient } from "@aronia-cms/client";
import { schema, type Schema } from "./aronia.gen";

export const cms = createClient<Schema>({
  baseUrl: aroniaUrl("http://localhost:5180"), // ARONIA_URL; the address here is for development only
  schema,
  ...(process.env["ARONIA_READ_TOKEN"] ? { token: process.env["ARONIA_READ_TOKEN"] } : {}),
});
```

The built Astro starter sends a `Content-Security-Policy`, so the browser blocks scripts from other sites until you [allow them](/docs/how-to/deploy#allow-scripts-from-other-sites). Astro's development server sends no CSP header.

## The middleware

`@aronia-cms/astro` provides middleware, catch-all route resolution, and rendering components for on-demand Astro sites using `output: "server"`. The starter uses `@astrojs/node`.

```ts
// src/middleware.ts
import { aroniaMiddleware } from "@aronia-cms/astro";
import { cms } from "./cms";

export const onRequest = aroniaMiddleware(cms);
```

The middleware handles the preview routes, the revalidation endpoint, and the statistics collect endpoint (`/__aronia/collect`), and attaches a request-scoped client to `Astro.locals.aronia`. Reads made through that client automatically populate `Cache-Tag` and `Cache-Control` response headers.

By default, Astro buffers the full page before sending it so reads by components rendered after the page's frontmatter can still add cache tags. Pass `stream: true` to stream the response instead. Declare the locals type in `src/env.d.ts` with `AroniaLocals<Schema>`:

```ts
declare namespace App {
  interface Locals {
    aronia: import("@aronia-cms/astro").AroniaLocals<import("./aronia.gen").Schema>;
  }
}
```

In production, set `ARONIA_ALLOWED_HOSTS` at build time to a comma-separated list of public hostnames, including the port if it is not the scheme's default. The template's `astro.config.mjs` passes this list to Astro's `security.allowedDomains`, which stays empty by default instead of allowing every host. Your proxy must overwrite `Host` and `X-Forwarded-Host` with the public hostname.

> **Warning: Do not set security.allowedDomains to \[{}\]**
>
> Do not set `security.allowedDomains` to `[{}]`, because a bare `{}` trusts `X-Forwarded-Host` from any caller and lets a visitor poison a `Host`\-keyed cache with another host's page.

The middleware options, including `stream`, `baseUrl`, `site`, and `visitor`, are listed in [Astro package](/docs/ref/js/astro#aroniamiddleware-options).

## The catch-all page

One page, `src/pages/[...path].astro`, matches every path including `/`, resolves it, and renders the template for the entry's type:

```astro
---
import { pageHead, resolvePage, seoHead } from "@aronia-cms/astro";
import PageTemplate from "@aronia-cms/astro/PageTemplate.astro";
import Layout from "../layouts/Layout.astro";
import type { Schema } from "../aronia.gen";
import { templates } from "../templates";

const result = await resolvePage(Astro);
if (result.kind !== "page") return result.response;
const { page, preview, site } = result;
const own = pageHead<Schema>(templates, page);
const head = seoHead(page, { ...own, site, noIndex: preview !== null || own.noIndex === true });
---
<Layout head={head} preview={preview}>
  <PageTemplate templates={templates} page={page} />
</Layout>
```

`resolvePage` returns either the resolved page or a response for a redirect, a missing path (`404`), a gone path (`410`), or a members-only page (`401` or `403`). The layout puts `<SeoHead head={head} />` in `<head>` and `<AroniaPreview session={preview} />` at the end of `<body>`.

Missing and gone paths render `src/pages/404.astro` with status `404` or `410`:

- For a missing path, the middleware carries what the first pass read and its response headers into Astro's second pass, so the 404 page's `Cache-Tag` holds the tags of both passes.
- If the layout fails on the 404 page, the failure is logged and answered with a short plain `404` with `Cache-Control: no-store`, without cache tags.
- If `src/pages/404.astro` is prerendered, Astro cannot rewrite an on-demand route to it, so a gone path returns a short plain HTML `410` response with its cache headers and tags intact.

A page that fails renders `src/pages/500.astro` with status `500`, `Cache-Control: no-store`, and the security headers. Keep `src/pages/500.astro` and its layout free of CMS reads, and render it on demand rather than prerendering it. A CMS read may be what failed, and any read made on the error page shares whatever remains of the page view's deadline instead of getting a fresh wait. The starter includes a `500.astro` page.

`PageTemplate` looks up the right template from your `defineTemplates` registry automatically, so you don't need a `switch` block in your catch-all route.

### Static builds

For static builds, `@aronia-cms/astro/loader` integrates with Astro's content layer. The initial build fetches all pages, and subsequent builds pull only entries changed since the last run:

```ts
// src/content.config.ts
import { defineCollection } from "astro:content";
import { aroniaLoader } from "@aronia-cms/astro/loader";
import { cms } from "./cms";

export const collections = { pages: defineCollection({ loader: aroniaLoader({ client: cms }) }) };
```

The loader reads as an anonymous visitor. On the first build, it requests `since=latest` from the change feed to get a starting cursor without replaying history, then resolves every route. An older host that does not know `latest` falls back to draining the feed from the start. Later builds read only the changes since the saved cursor and re-resolve pages that show a changed entry. Static builds have no preview routes or revalidation endpoint because both require live requests. Trigger a rebuild on publish with an `events` [webhook](/docs/topics/webhooks) instead. See [Rebuild a static site when content is published](/docs/how-to/rebuild-a-static-site).

## Templates

`defineTemplates` declares the registry with one template per page type:

```ts
// src/templates/index.ts
import { defineTemplates } from "@aronia-cms/astro";
import type { Schema } from "../aronia.gen";
import PageTemplate from "./PageTemplate.astro";
import PostTemplate from "./PostTemplate.astro";

export const templates = defineTemplates<Schema>()({
  page: { component: PageTemplate, head: (entry) => ({ description: entry.fields.summary }) },
  post: { component: PostTemplate },
});
```

A missing template for a page type is a TypeScript error, so adding a page type to the C# model and running codegen highlights the templates left to create. You can add a `fallback` template to cover any remaining types.

A template's optional `head` sets the page's `title`, `description`, `noIndex`, `canonical`, `image` (a share image for Open Graph and Twitter cards), `type` (default `website`), and `shareTitle` (an `og:title` override). `pageHead` forwards those fields to `seoHead`, which writes the canonical link, `hreflang` alternates, robots meta tag, Open Graph tags, share image tags, and structured data.

Setting `noIndex: true` asks search engines not to index the page. A page in preview or on a non-indexable site always renders `noindex`, and a template cannot remove it. `jsonLd` provides structured data describing the page, and `componentJsonLd` adds what its component views contribute, after the template's nodes. A view gets a `jsonLd` of its own with `defineComponentView`, and `componentJsonLd` or `richTextComponentJsonLd` collects its components' nodes in render order; see [JavaScript packages](/docs/ref/js/client#aronia-cms-react). Each template receives the typed `entry`:

```astro
---
import { editableFor, type TemplateProps } from "@aronia-cms/astro";
import RichText from "@aronia-cms/astro/RichText.astro";
import type { Schema } from "../aronia.gen";

type Props = TemplateProps<Schema, "page">;

const { entry } = Astro.props;
const { heading, summary, body } = entry.fields;
const editable = editableFor(Astro.locals.aronia.preview);
---
<article>
  <h1 {...editable(entry, "heading")}>{heading}</h1>
  {summary !== null && <p class="summary" {...editable(entry, "summary")}>{summary}</p>}
  <RichText value={body} />
</article>
```

`image` is `{ url, alt?, width?, height? }` or `null`. Build it from an asset stub with [`shareImageOf(asset, preset?)`](/docs/ref/js/client#images) from `@aronia-cms/client`, which returns a JPEG or PNG transform for link previews, or `null` for an SVG, a file the host doesn't transform, or a preset that allows neither JPEG nor PNG.

`seoHead` writes `og:title`, `og:description`, `og:type` (default `website`), `og:url`, and `og:site_name`, then, with an image, `og:image` and `twitter:card` (`summary_large_image`), plus `og:image:alt`, `og:image:width`, and `og:image:height` when the image carries them. `shareTitle` overrides `og:title`; pass `defaultImage` to use a site-wide share image when the page has no `image`. Relative image URLs are made absolute on the site's origin, while absolute URLs are kept as-is. Without a site origin or `baseUrl`, `seoHead` omits the share image. All head text and image text are cleaned of stega marks.

The `defineTemplates`, `pageHead`, and `seoHead` signatures and options are in [Astro package](/docs/ref/js/astro#pages-and-templates).

## Lists and menus

A list can page with cursors or with numbered pages. Cursors are the default for "load more" links, exports, and reading every entry by following `next`. Numbered pages use `offset` with `count: "exact"`. `offset` is how many entries to skip, from `0` to `Aronia:Query:MaxOffset` (`10 000` by default), and `total` is the match count. Entries can move between pages when content changes between two reads. The [Query API reference](/docs/ref/query-api#paging) has the exact rules.

In Astro, read the list in the page frontmatter so a 404 still goes through `aroniaMiddleware` and keeps the list's cache tags:

```ts
// src/pages/[...path].astro (frontmatter)
const raw = Astro.url.searchParams.get("page") ?? "1";
const page = /^[1-9][0-9]{0,4}$/.test(raw) ? Number(raw) : null;
if (page === null) return new Response(null, { status: 404 });
const size = 9;
const list = await Astro.locals.aronia.client.entries("post", {
  offset: (page - 1) * size, limit: size, count: "exact", sort: "-publishedOn",
});
if (page > 1 && list.items.length === 0) return new Response(null, { status: 404 });
const canonical = page === 1 ? undefined : `?page=${page}`;
```

Check that the offset fits `Aronia:Query:MaxOffset` before calling the operation, or the API refuses it with `usage`/`badInput`. Use `canonicalUrl(page, { canonical })` for each page's canonical URL, and add the page number to the title. The pager should link page 1 without `?page=1`, mark the current page with `aria-current="page"`, and shorten long gaps with `…`. The blog starter's `web-shared/src/paging.ts` and `AroniaStarter.Cms/Paging.cs` hold these rules.

A menu, footer, or site settings block usually needs only the site and the locale. Because the address already gives the locale, shell queries can run beside the page's `resolve` call instead of waiting for a second round trip. Read them in a batch rather than attaching them to `resolve`. The batch starts beside `resolve` for each request, and its shared site and locale tags merge into every page that reads it so a menu publish purges every cached page carrying those tags. The options and types are in [Astro package](/docs/ref/js/astro#page-shell).

In Astro, `defineShell<Schema>()` declares the queries and `resolvePage(Astro, { select, shell })` starts their batch beside `resolve`:

```ts
// src/shell.ts
import { defineShell } from "@aronia-cms/astro";
import type { Schema } from "./aronia.gen";

export const shell = defineShell<Schema>()(({ q, site, locale }) => ({
  main: q.singleton("menu", { key: "main", locale }),
}));
```

The catch-all page passes `shell` to `resolvePage`. The layout calls `readShell(Astro, shell)` to get the answer without a second read:

```astro
---
// src/layouts/Layout.astro
import { readShell } from "@aronia-cms/astro";
import { isAroniaError, isProblem } from "@aronia-cms/client";
import { shell } from "../shell";

// In an app serving several sites, catch not_found: a host no site has reaches its 404 page
// with readShell throwing the request's unknownHost.
const answer = await readShell(Astro, shell).catch((error: unknown) => {
  if (isAroniaError(error, "not_found")) return null;
  throw error;
});
const main = answer?.main;
const items = main === undefined || isProblem(main) ? [] : main.fields.items;
---
```

In an app serving several sites, a host that matches none gets a 404 from `resolvePage` and sets `Astro.locals.aronia.unknownHost`. `readShell` throws that error, so the layout catches `not_found` to render the 404 page. You can also call `readShell` without passing `shell` to `resolvePage`, in which case it reads the batch inside the layout. On a 404 page, `readShell` reuses the batch started by the catch-all route so the page and its layout still make one batch. A 410 page's 404 view reads the batch again.

Pass the locale to the singleton when the site has several. On a site with a host per locale, get it from the request with `localeOfRequest` rather than from the path.

## Component views

Components (`ComponentList`, `ComponentItem`, `RichText`, `Image`, `FieldHint`, `SeoHead`, `AroniaPreview`, `AroniaStatistics`, `SearchStatistics`, and `PageTemplate`) are imported individually, for example `@aronia-cms/astro/RichText.astro`.

`RichText` renders a rich-text field to HTML and renders each embedded component using the matching Astro component from `components`. Each component receives `fields`, `componentKey`, `edit`, and `node`.

`components` is a plain record. If a component type is missing from it, that component is omitted from the page and a warning is logged. To require an entry for every component type the field allows, type the record with `RichTextComponents<C>`:

```astro
---
import RichText from "@aronia-cms/astro/RichText.astro";
import type { RichTextComponents } from "@aronia-cms/astro";
import type { FactBox, Quote } from "../aronia.gen";
import FactBoxView from "../components/FactBoxView.astro";
import QuoteView from "../components/QuoteView.astro";

// The body is a RichText<Quote | FactBox>: leaving either out is a type error.
const components: RichTextComponents<Quote | FactBox> = { quote: QuoteView, factBox: FactBoxView };
const { entry } = Astro.props;
---
<RichText value={entry.fields.body} of={entry} field="body" components={components} />
```

Its `nodes` option lets you override top-level blocks such as headings or code blocks. Each override receives the `node` and `html`, which is the default markup it would have rendered.

### Component lists

`ComponentList` and `ComponentItem` are imported from `@aronia-cms/astro/ComponentList.astro` and `@aronia-cms/astro/ComponentItem.astro`. A view is an `.astro` file that declares `type Props = ComponentViewProps<Hero>`, with the type from `@aronia-cms/astro`.

`ComponentList` and `ComponentItem` also accept a `props` argument, which can be an object or a function of the item. Its entries are spread onto each view after `fields`, `componentKey`, and `edit`. Passing any of those three keys in `props` is a TypeScript error. A view that needs extra props declares them on its props type (`ComponentViewProps<Hero> & { tone: string }`), and `ComponentViews<C, P>` carries `P`. The list infers `P` from `props` rather than from `components`, so a view that requires a prop the list doesn't supply is a type error.

For a loop written in the template, `@aronia-cms/astro` exports `viewOf(components, component, of, field, key, active, extra?)`, which returns the view and its props (`fields`, `componentKey`, `edit`, then `extra`) for one component.

### Inside a view

A view gets three things: the component's `fields`, its `componentKey`, and `edit`, which makes a field clickable in the [preview](/docs/topics/preview). `edit` already knows where the component is, so the same view works in a list, in its own field, in rich text, and as a shared component. For a component that holds nested components, pass its `edit` on: `<ComponentList items={fields.buttons} of={edit} field="buttons" ... />`.

In preview, a view can also render the placeholder of an empty field with `<FieldHint of={edit} field="headline" />`. See [Show placeholders on the previewed page](/docs/how-to/field-placeholders#show-placeholders-on-the-previewed-page).

A missing view is a type error. Because content can be newer than the deployed site, a component without a view is omitted at runtime and a warning is logged, rather than failing the page. To omit a type intentionally, pass `null`.

`edit` is a function, and Astro can't pass functions to a component that hydrates in the browser (`client:load`). Pass that component the result instead, such as `edit("image")`.

A component view can also read its current page without receiving a prop from the template. In Astro, call `pageOf(Astro.locals)`, which `resolvePage` and `PageTemplate.astro` set. It returns the full resolved page (`entry`, `route`, `breadcrumbs`), or `null` outside a page.

In preview, text fields on that page carry stega marks like any other value. `id`, `type`, and `locale` are safe to compare directly, while text needs [`stegaClean`](/docs/ref/js/client#stega). Because these read from Astro locals, pass needed values as props to islands that hydrate in the browser.

The props of each component are listed in [Astro package](/docs/ref/js/astro#components).

## Several sites

One Astro app can serve [several sites](/docs/topics/sites) from a single host, just as a Razor site does. Create the client without a `site` option so the middleware picks each request's site. In preview, it uses the preview token's site. Otherwise, it asks the host for the site whose origin or alias matches the request hostname.

The middleware binds the request's client with `forSite`, so a page's menus, singletons, and listings read from its own site, and a GraphQL document that declares `$site` gets it filled in. Because pages selected this way depend on the hostname, they vary on `Host` and the page cache keeps a copy per site.

For a site named under `Aronia:Sites`, host-based selection requires `Aronia:Sites:{site}:Origin` for each non-host-per-locale site, and `Aronia:Sites:{site}:Locales:{locale}:Origin` for every locale on a `HostPerLocale` site. A site-level `Origin` on a `HostPerLocale` site is a startup problem. A missing `Origin` on a non-`HostPerLocale` site only warns, outside development and when more than one site is served.

Outside development, a host serving several sites logs one warning naming each missing origin key, and API-only hosts still start. A site named under `Aronia:Sites` and missing a locale origin is refused at startup only outside development and test. An unnamed one only warns. Without origins, a multi-site front end cannot pick a site by hostname, and canonical links and sitemaps lack absolute URLs.

Server routes outside a page, such as `/sitemap.xml`, get their client from `Astro.locals.aronia.client`. To pin an app to one specific site, pass the middleware's `site` option. See [Add a second site](/docs/how-to/add-a-site) for a walkthrough.

The Astro middleware reads the `Host` header for site selection, preview routes, and the page cache when Astro's own request URL is a probe host such as `localhost`, and the site-selection order is listed in [Which site a request is for](/docs/ref/js/client#which-site-a-request-is-for).

## Check that it works

Start the project with `dotnet aronia dev` and open the front end at `http://localhost:5181`. Open the admin at `http://localhost:5180/admin` and edit a page in preview. The preview badge and click-to-edit work on the front end.

Check these pages:

- A page with a template renders that template. A missing template is a TypeScript error until you add one or define a `fallback`.
- A path that doesn't exist renders `src/pages/404.astro` with status `404`, and a gone path renders it with status `410`.
- A page that throws renders `src/pages/500.astro` with status `500`.
- `npm run codegen` after a model change updates `src/aronia.gen.ts` and flags any template you still need.

In production, the built-in page cache turns on only when you configure a revalidation secret. See [Caching](/docs/topics/caching) for the cache, its limits, and how a publish purges it. To test the front end, see [Test a front end with Playwright](/docs/how-to/test-a-front-end).

Source: https://getaronia.com/docs/how-to/astro-front-end
