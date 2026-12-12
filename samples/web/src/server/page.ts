import { isAroniaError } from "@aronia-cms/client";
import { createServerFn } from "@tanstack/react-start";
import { setResponseStatus } from "@tanstack/react-start/server";
import { loadPage, pathInput } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";

/**
 * Resolves a path on the server for the catch-all route: the page (from the preview stack in preview), with its
 * Cache-Tag and Cache-Control headers; a redirect and a missing route are thrown as the router's own. The input arrives
 * over the wire for client-side navigations, so it is checked. A CMS that can't answer (down, restarting, overloaded)
 * makes the error page a 503 instead of a 500, so crawlers and caches come back later.
 */
export const resolvePage = createServerFn({ method: "GET" })
  .validator(pathInput)
  .handler(async ({ data: path }) => {
    try {
      return await loadPage(cms, path);
    } catch (error) {
      if (isAroniaError(error, "unavailable") || isAroniaError(error, "rate_limited")) setResponseStatus(503);
      throw error;
    }
  });
