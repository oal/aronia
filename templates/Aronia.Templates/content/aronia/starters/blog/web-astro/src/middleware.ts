import { aroniaMiddleware } from "@aronia-cms/astro";
import { isAroniaError } from "@aronia-cms/client";
import { defineMiddleware, sequence } from "astro:middleware";
import { cms } from "./cms";

/** A cursor that isn't valid (?after=, in components/PostPages.astro) is the site's 404 page, as a path with nothing at it is. */
const badCursorIsNotFound = defineMiddleware(async (_, next) => {
  try {
    return await next();
  } catch (error) {
    if (isAroniaError(error, "usage") && error.reason === "badCursor") return new Response(null, { status: 404 });
    throw error;
  }
});

/**
 * The preview routes (/__aronia/preview, …/exit, …/stream), the revalidate endpoint (/__aronia/revalidate, signed with
 * ARONIA_REVALIDATE_SECRET), a page cache that a publish purges by tag (none under the dev server), and
 * Astro.locals.aronia: the client bound to the request (the preview token in preview) whose reads set the page's
 * Cache-Tag and Cache-Control. To purge a CDN too, pass `purge` (docs/spec/07-frontend.md#caching-and-revalidation).
 */
export const onRequest = sequence(badCursorIsNotFound, aroniaMiddleware(cms, {
  // Who may show this site in a frame, beside the site itself and the admin's preview.
  frameAncestors: [], // "https://partner.example.com"
}));
