import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";

/**
 * The server entry: the preview routes (/__aronia/preview, …/exit, …/stream), the revalidate endpoint
 * (/__aronia/revalidate, signed with ARONIA_REVALIDATE_SECRET) and a page cache that a publish purges by tag (none under
 * the dev server), around
 * TanStack Start's own handler. To purge a CDN too, pass `purge` (docs/spec/07-frontend.md#caching-and-revalidation).
 */
const aronia = aroniaHandler({
  // What the pages may load beyond this site: their Content-Security-Policy. The browser blocks everything else and says so in its console.
  // A script from elsewhere needs its address here, and in connect too if it sends anything home. Images over https are always allowed.
  contentSecurity: {
    scripts: [], // "https://plausible.io"
    connect: [], // "https://plausible.io"
    frames: [], // "https://www.youtube-nocookie.com"
  },
  // Who may show this site in a frame, beside the site itself.
  frameAncestors: [], // "https://partner.example.com"
});

export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
