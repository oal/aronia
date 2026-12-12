import { createFileRoute } from "@tanstack/react-router";
import { sitemapResponse } from "../server/seo";

/** /sitemap.xml: a server route (no page), from the routes listing (see sitemapResponse). */
export const Route = createFileRoute("/sitemap.xml")({
  server: { handlers: { GET: ({ request }) => sitemapResponse(request) } },
});
