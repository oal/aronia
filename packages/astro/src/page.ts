import { ENTRY_HEADER, ORIGIN_HEADER, isAroniaError, isRestrictedError, type RestrictedError, type LocaleOf, type PageEntry, type PageKeyOf, type AroniaClient, type ResolvedEntry, type SchemaShape, type Select, type Selected, type Site } from "@aronia-cms/client";
import { addressLocale, redirectOfRequest, resolveOfRequest, type PreviewSession } from "@aronia-cms/preview";
import { aroniaOf, setGone, type AroniaLocals } from "./locals.js";
import { startShell, type Shell, type ShellQueries } from "./shell.js";

/** The page `resolvePage` resolved with the select `X`: what a layout or component that takes the page declares. */
export type ResolvedPage<S extends SchemaShape, X = undefined> = ResolvedEntry<Selected<S, PageKeyOf<S>, X, LocaleOf<S>>, LocaleOf<S>>;

/**
 * The catch-all page's result: the page with the preview session and the site (`cms.site()`, for `seoHead`; null when
 * it couldn't be read, which `seoHead` renders `noindex`), or the response to return (a redirect, a 404 or a 410).
 */
export type PageResult<S extends SchemaShape, X = undefined> =
  | { kind: "page"; page: ResolvedPage<S, X>; preview: PreviewSession | null; site: Site | null; client: AroniaClient<S> }
  | { kind: "redirect"; response: Response }
  | { kind: "notFound"; response: Response }
  /**
   * A live page the visitor isn't admitted to (docs/spec/07-frontend.md#members-only-content): `error.signedIn` false
   * asks them to sign in (401), true says they may not read it (403). `response` is the bare status; the starter renders
   * its "sign in to read this" page with it instead.
   */
  | { kind: "restricted"; error: RestrictedError; response: Response };

let siteWarned = false;

/** The site for the head (`cms.site()`), or null with a warning (once per process) when the host can't say. */
async function readSite<S extends SchemaShape>(client: AroniaClient<S>): Promise<Site | null> {
  try {
    return await client.site();
  } catch (error) {
    if (!siteWarned) {
      siteWarned = true;
      (globalThis as { console?: { warn(...data: unknown[]): void } }).console?.warn(
        "Aronia: the site couldn't be read (GET /sites/{site}), so pages are rendered noindex and without absolute URLs until it can.",
        error,
      );
    }
    return null;
  }
}

/** What `resolvePage` needs of `Astro`: its locals (set by the middleware), URL and request (for its headers). */
export interface PageContext<S extends SchemaShape> {
  locals: { aronia?: AroniaLocals<S> };
  url: URL;
  request?: { headers: { get(name: string): string | null } };
}

/**
 * Resolves the request's path for the catch-all page, `src/pages/[...path].astro` (docs/spec/07-frontend.md#per-framework),
 * through the request's client (the preview stack in preview; its cache tags reach the response):
 *
 * ```astro
 * ---
 * const result = await resolvePage(Astro);
 * if (result.kind !== "page") return result.response;
 * const { page, preview } = result;
 * ---
 * ```
 *
 * On a site with a host per locale the request's host picks the locale (in the admin's pane, the locale its link named);
 * a host that is no locale's origin is resolved by its full URL, so an alias redirects to its origin and an unknown host
 * is a 404 on an indexable site (the default locale's page otherwise), and a redirect to another locale goes to its origin.
 * A redirect comes back as its response (its status and `Location`, absolute or not); a path with nothing published as an empty 404,
 * which Astro renders with `src/pages/404.astro`; a path gone for good (410) as an empty 410 marked in the locals, which the
 * middleware renders with that same page and status 410 when it is on-demand, or a short plain HTML body when it is prerendered.
 * `select` picks what comes back, per page type where a template needs
 * more than the page's own fields: `{ "*": true, "...post": { authors: { name: true } } }` returns every field of every
 * page, and a post with its authors expanded, in the one request.
 */
export async function resolvePage<S extends SchemaShape, const X extends Select<S, PageKeyOf<S>> | undefined = undefined>(
  astro: PageContext<S>,
  options: { path?: string; select?: X; shell?: Shell<S, ShellQueries> } = {},
): Promise<PageResult<S, X>> {
  const aronia = aroniaOf(astro.locals);
  aronia.page = null;
  aronia.gone = false;
  if (aronia.unknownHost) return { kind: "notFound", response: new Response(null, { status: 404, headers: { "Cache-Control": "no-store" } }) };
  try {
    // The site is for the head (a host that can't say leaves the page without absolute URLs and `noindex`: seoHead
    // fails closed on a null site) and, with a host per locale, for the request's locale. It is kept a minute
    // (cms.site()), so reading it first costs a round trip only then.
    const site = await readSite(aronia.client);
    const inPreview = aronia.preview !== null;
    const url = aronia.url ?? astro.url;
    const path = options.path ?? url.pathname;
    const request = { url: url.href, headers: astro.request?.headers ?? { get: () => null } };
    if (options.shell !== undefined && site !== null) {
      const shellLocale = addressLocale(site, request, { path, preview: inPreview });
      if (shellLocale !== null) startShell(astro, aronia, options.shell, shellLocale);
    }
    const { result, locale, offOrigin } = await resolveOfRequest(site, request, { path, preview: inPreview }, {
      byPath: (locale) =>
        aronia.client.resolve(path, {
          ...(options.select === undefined ? {} : { select: options.select }),
          ...(locale === undefined ? {} : { locale: locale as LocaleOf<S> }),
        }),
      byUrl: (url) =>
        aronia.client.resolveUrl(url, {
          ...(options.select === undefined ? {} : { select: options.select }),
        }),
    });
    // With a host per locale the page depends on the host (the page cache keys it by host only then), and a page for a
    // host that is no origin of the site (a health check's IP, a staging copy's dev server) is noindex and kept out of
    // caches, so made-up hosts never take a cached page's place. The middleware applies the headers.
    if (site?.urlStrategy === "hostPerLocale") aronia.responseHeaders?.set("Vary", "Host");
    // A page rendered without the site (noindex, no absolute URLs) or for a host that is no origin of the site is never
    // kept: a cached noindex page would outlive the blip that made it.
    if (offOrigin || (site === null && !inPreview)) aronia.responseHeaders?.set("Cache-Control", "no-store");
    // On any other site the page names its origin, so the page cache serves it on that host only and an alias's request
    // reaches resolve and its redirect.
    if (site !== null && site.urlStrategy !== "hostPerLocale" && site.origin !== null) aronia.responseHeaders?.set(ORIGIN_HEADER, site.origin);
    if (result.kind === "redirect") {
      const location = redirectOfRequest(result, site, locale, inPreview);
      return { kind: "redirect", response: new Response(null, { status: result.status, headers: { Location: location } }) };
    }
    if (result.kind === "gone") {
      setGone(astro.locals);
      return { kind: "notFound", response: new Response(null, { status: 410 }) };
    }
    const page = result as ResolvedEntry<Selected<S, PageKeyOf<S>, X, LocaleOf<S>>, LocaleOf<S>>;
    // Which page this is, for the count of what bots fetch: the middleware takes it off again.
    aronia.responseHeaders?.set(ENTRY_HEADER, `${result.entry.id};${result.entry.locale}`);
    aronia.page = page as unknown as ResolvedEntry<PageEntry<S>, LocaleOf<S>>;
    return {
      kind: "page",
      page,
      preview: aronia.preview,
      site: offOrigin && site !== null ? { ...site, indexable: false } : site,
      client: aronia.client,
    };
  } catch (error) {
    if (isAroniaError(error, "not_found")) {
      // A host that is no origin of the site is never kept: a proxy that rewrites Host shows up as a 404, not a cache entry.
      const unknownHost = error.reason === "host";
      return { kind: "notFound", response: new Response(null, { status: 404, ...(unknownHost ? { headers: { "Cache-Control": "no-store" } } : {}) }) };
    }
    if (isRestrictedError(error)) {
      aronia.responseHeaders?.set("Cache-Control", "private, no-store");
      return { kind: "restricted", error, response: new Response(null, { status: error.status, headers: { "Cache-Control": "private, no-store" } }) };
    }
    throw error;
  }
}
