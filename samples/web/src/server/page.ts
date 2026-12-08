import { createServerFn } from "@tanstack/react-start";
import { loadPage, pathInput } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";

/**
 * Resolves a path on the server for the catch-all route: the page (from the preview stack in preview), with its
 * Cache-Tag and Cache-Control headers; a redirect and a missing route are thrown as the router's own. The input arrives
 * over the wire for client-side navigations, so it is checked.
 */
export const resolvePage = createServerFn({ method: "GET" })
  .validator(pathInput)
  .handler(({ data: path }) => loadPage(cms, path));
