import { createFileRoute } from "@tanstack/react-router";
import { robotsResponse } from "../server/seo";

/** /robots.txt: a server route (no page) from the site's indexability and origin (see robotsResponse). */
export const Route = createFileRoute("/robots.txt")({
  server: { handlers: { GET: ({ request }) => robotsResponse(request) } },
});
