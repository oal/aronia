import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";

/**
 * The server entry: the preview routes (/__aronia/preview, …/exit, …/stream), the revalidate endpoint
 * (/__aronia/revalidate, signed with ARONIA_REVALIDATE_SECRET) and a page cache that a publish purges by tag (none under
 * the dev server), around
 * TanStack Start's own handler. To purge a CDN too, pass `purge` (docs/spec/07-frontend.md#caching-and-revalidation).
 */
const aronia = aroniaHandler();

export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
