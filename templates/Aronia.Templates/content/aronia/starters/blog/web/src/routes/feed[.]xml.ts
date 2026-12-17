import { createFileRoute } from "@tanstack/react-router";
import { feedResponse } from "../server/feed";

/** /feed.xml: a server route, with no page. */
export const Route = createFileRoute("/feed.xml")({
  server: { handlers: { GET: ({ request }) => feedResponse(request) } },
});
