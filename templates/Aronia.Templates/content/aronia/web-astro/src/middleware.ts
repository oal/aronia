import { aroniaMiddleware } from "@aronia-cms/astro";
import { cms } from "./cms";

/**
 * The preview routes (/__aronia/preview, …/exit, …/stream), the revalidate endpoint (/__aronia/revalidate, signed with
 * ARONIA_REVALIDATE_SECRET), a page cache that a publish purges by tag (none under the dev server), and
 * Astro.locals.aronia: the client bound to the request (the preview token in preview) whose reads set the page's
 * Cache-Tag and Cache-Control. To purge a CDN too, pass `purge` (docs/spec/07-frontend.md#caching-and-revalidation).
 */
export const onRequest = aroniaMiddleware(cms, {
  // Who may show this site in a frame, beside the site itself and the admin's preview.
  frameAncestors: [], // "https://partner.example.com"
});
