import type { AroniaClient, AroniaError, SchemaShape, TagCollector } from "@aronia-cms/client";
import type { PreviewSession } from "@aronia-cms/preview";

/**
 * What the middleware puts in `Astro.locals.aronia` for each request: the client bound to the request (its site, the
 * preview token from the HttpOnly cookie in preview, and the request's tag collector), and the preview session (null
 * outside preview). Declare it in `src/env.d.ts`:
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
  /** The request's tag collector: every read through `client` adds its cache tags. */
  tags: TagCollector & { readonly tags: readonly string[] };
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
