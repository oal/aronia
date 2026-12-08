import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";

/**
 * The server entry: the preview routes (/__aronia/preview, …/exit, …/stream), the revalidate endpoint
 * (/__aronia/revalidate, signed with ARONIA_REVALIDATE_SECRET), and a page cache that a publish purges by tag, around
 * TanStack Start's own handler.
 */
const aronia = aroniaHandler();

export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
