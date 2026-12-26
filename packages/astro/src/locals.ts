import type { AnyEntry, AroniaClient, AroniaError, LocaleOf, PageEntry, ResolvedEntry, SchemaShape, TagCollector } from "@aronia-cms/client";
import type { PreviewSession } from "@aronia-cms/preview";

/**
 * What the middleware puts in `Astro.locals.aronia` for each request: the client bound to the request (its site, the
 * preview token from the HttpOnly cookie in preview, else the visitor, and the request's tag collector), the preview session (null
 * outside preview), and the page being rendered (`resolvePage` and `PageTemplate` set it). Declare it in `src/env.d.ts`:
 *
 * ```ts
 * declare namespace App {
 *   interface Locals { aronia: import("@aronia-cms/astro").AroniaLocals<import("./aronia.gen").Schema> }
 * }
 * ```
 */
export interface AroniaLocals<S extends SchemaShape> {
  client: AroniaClient<S>;
  preview: PreviewSession | null;
  /**
   * The page being rendered: its entry, route and breadcrumbs; null on a page that resolved none (a 404, a redirect, a
   * restricted page) or before one has resolved. `resolvePage` sets it for the layout, and `PageTemplate.astro` sets it
   * from the page prop on a prerendered page. Read it with `pageOf`. In preview the entry's text carries stega marks
   * like any other: `id`, `type` and `locale` are safe to compare, but a text value needs `stegaClean`.
   */
  page: ResolvedEntry<PageEntry<S>, LocaleOf<S>> | null;
  /** Whether the request's path is gone for good (410): its 404 page mustn't count it as a missing address. */
  gone?: boolean;
  /** The request's tag collector: every read through `client` adds its cache tags. */
  tags: TagCollector & { readonly tags: readonly string[] };
  /**
   * Limits how long any shared cache may keep this page, in seconds (docs/spec/07-frontend.md#cache-limits). The
   * shortest limit set by the page, its layout or any component wins; it caps the site's `cacheControl`, never
   * lengthens it, and `private` and `no-store` win over it. Zero, a negative number and less than a second mean
   * `no-store`. In development the answer's
   * `X-Aronia-Cache-Limit` names the limit and what set it. A prerendered page is a file, which no limit reaches: the
   * build warns.
   */
  cacheAtMost: (seconds: number, by?: string) => void;
  /**
   * Headers the page adds to its response, which the middleware applies: `resolvePage` adds `Vary: Host` on a site with
   * a host per locale, and `Cache-Control: no-store` for a host that is no origin of the site.
   */
  responseHeaders?: Headers;
  /**
   * The request's public URL, when the middleware worked it out from the `Host` header (the Node adapter's URL can be a
   * probe host such as `localhost` when `security.allowedDomains` doesn't match): `resolvePage` uses it in place of
   * `Astro.url`, which Astro still decides. Optional since apps' tests build these locals by hand.
   */
  url?: URL;
  /**
   * Set when the request's host is no site's (an app serving several sites, on an indexable site): `client` isn't bound
   * to a site then, and `resolvePage` answers 404.
   */
  unknownHost?: AroniaError;
}

/** The request's Aronia locals, or a TypeError naming the missing middleware. */
export function aroniaOf<S extends SchemaShape>(locals: { aronia?: AroniaLocals<S> }): AroniaLocals<S> {
  const aronia = locals.aronia;
  if (!aronia) {
    throw new TypeError("Astro.locals.aronia isn't set: export aroniaMiddleware(cms) as onRequest from src/middleware.ts.");
  }
  return aronia;
}

/** Sets the request's Aronia locals (the middleware does). */
export function setAronia<S extends SchemaShape>(locals: object, aronia: AroniaLocals<S>): void {
  (locals as { aronia?: AroniaLocals<S> }).aronia = aronia;
}

/**
 * The page the request's locals are rendering, or null on a page that resolved none (a 404) or where the middleware
 * didn't run. In preview the entry's text carries stega marks like any other: its `id`, `type` and `locale` are safe to
 * compare, but a text value needs `stegaClean` before comparing, cutting or using it as a key.
 */
export function pageOf<S extends SchemaShape>(locals: { aronia?: AroniaLocals<S> }): ResolvedEntry<PageEntry<S>, LocaleOf<S>> | null {
  return locals.aronia?.page ?? null;
}

/** Sets the page on the request's locals, when they exist (a prerendered page renders without the middleware too). */
export function setPage(locals: object, page: ResolvedEntry<AnyEntry> | null): void {
  const aronia = (locals as { aronia?: { page?: ResolvedEntry<AnyEntry> | null } }).aronia;
  if (aronia) aronia.page = page;
}

/** Marks the request's path as gone for good (410), so the not-found page doesn't count it as missing. */
export function setGone(locals: object): void {
  const aronia = (locals as { aronia?: { gone?: boolean } }).aronia;
  if (aronia) aronia.gone = true;
}

/** Whether `resolvePage` marked the request's path as gone for good (410). */
export function isGone(locals: object): boolean {
  return (locals as { aronia?: { gone?: boolean } }).aronia?.gone === true;
}
