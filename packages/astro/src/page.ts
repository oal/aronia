import { isAroniaError, type PageKeyOf, type AroniaClient, type ResolvedEntry, type SchemaShape, type Select, type Selected, type Site } from "@aronia-cms/client";
import type { PreviewSession } from "@aronia-cms/preview";
import { aroniaOf, type AroniaLocals } from "./locals.js";

/** The page `resolvePage` resolved with the select `X`: what a layout or component that takes the page declares. */
export type ResolvedPage<S extends SchemaShape, X = undefined> = ResolvedEntry<Selected<S, PageKeyOf<S>, X>>;

/**
 * The catch-all page's result: the page with the preview session and the site (`cms.site()`, for `seoHead`; null when
 * it couldn't be read, which `seoHead` renders `noindex`), or the response to return (a redirect, a 404).
 */
export type PageResult<S extends SchemaShape, X = undefined> =
  | { kind: "page"; page: ResolvedPage<S, X>; preview: PreviewSession | null; site: Site | null; client: AroniaClient<S> }
  | { kind: "redirect"; response: Response }
  | { kind: "notFound"; response: Response };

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

/** What `resolvePage` needs of `Astro`: its locals (set by the middleware) and URL. */
export interface PageContext<S extends SchemaShape> {
  locals: { aronia?: AroniaLocals<S> };
  url: URL;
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
 * A redirect comes back as its response (its status and `Location`, absolute or not); a path with nothing published as an empty 404,
 * which Astro renders with `src/pages/404.astro`. `select` picks what comes back, per page type where a template needs
 * more than the page's own fields: `{ "*": true, "...post": { authors: { name: true } } }` returns every field of every
 * page, and a post with its authors expanded, in the one request.
 */
export async function resolvePage<S extends SchemaShape, const X extends Select<S, PageKeyOf<S>> | undefined = undefined>(
  astro: PageContext<S>,
  options: { path?: string; select?: X } = {},
): Promise<PageResult<S, X>> {
  const aronia = aroniaOf(astro.locals);
  try {
    // The site is only for the head: a host that can't say leaves the page without absolute URLs and `noindex`
    // (seoHead fails closed on a null site), not broken.
    const [result, site] = await Promise.all([
      aronia.client.resolve(options.path ?? astro.url.pathname, options.select === undefined ? undefined : { select: options.select }),
      readSite(aronia.client),
    ]);
    if (result.kind === "redirect") {
      return { kind: "redirect", response: new Response(null, { status: result.status, headers: { Location: result.location } }) };
    }
    return { kind: "page", page: result as ResolvedEntry<Selected<S, PageKeyOf<S>, X>>, preview: aronia.preview, site, client: aronia.client };
  } catch (error) {
    if (isAroniaError(error, "not_found")) return { kind: "notFound", response: new Response(null, { status: 404 }) };
    throw error;
  }
}
