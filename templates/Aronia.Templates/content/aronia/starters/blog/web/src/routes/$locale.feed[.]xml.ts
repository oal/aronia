import { createFileRoute } from "@tanstack/react-router";
import { feedResponse } from "../server/feed";

/** /{locale}/feed.xml: the feed under a front page in another locale, a server route with no page. */
export const Route = createFileRoute("/$locale/feed.xml")({
  server: { handlers: { GET: ({ request }) => feedResponse(request) } },
});
