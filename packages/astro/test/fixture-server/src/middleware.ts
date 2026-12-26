import { createClient, createTagCache } from "@aronia-cms/client";
import type { MiddlewareHandler } from "astro";
import { sequence } from "astro:middleware";
import { aroniaMiddleware } from "../../../src/index.js";

/** The site's own middleware, which gives one page a policy of its own. */
const own: MiddlewareHandler = async (context, next) => {
  const response = await next();
  if (context.url.pathname === "/from-middleware") response.headers.set("Content-Security-Policy", "default-src https:; frame-ancestors 'none'");
  return response;
};

// The CMS's address from a setting of the site's own: only the client is given it.
const cms = createClient({ baseUrl: process.env["CMS_ADDRESS"]!, site: "main" });
export const onRequest = sequence(aroniaMiddleware(cms, { cache: process.env["PAGE_CACHE"] ? createTagCache() : null, frameAncestors: ["https://partner.example.com"] }), own);
