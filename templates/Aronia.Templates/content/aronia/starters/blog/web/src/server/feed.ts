import { unwrap } from "@aronia-cms/client";
import { escapeText } from "@aronia-cms/richtext";
import { stegaClean } from "@aronia-cms/tanstack-start";
import { setResponseHeader } from "@tanstack/react-start/server";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";

/** The front page's feed: the twenty newest posts. Its links are absolute, as feed readers need them. */
export function feedResponse(request: Request): Promise<Response> {
  return withRequest(cms, async (client) => {
    const site = await client.site();
    // Without an origin (Sites in the host's configuration) links follow the address asked for, which no other visitor may be given.
    if (site.origin === null) setResponseHeader("Cache-Control", "no-store");
    const read = await client.batch({
      front: client.q.entries("frontPage", { limit: 1 }),
      posts: client.q.entries("post", { sort: ["-publishedOn"], limit: 20, select: { heading: true, summary: true, publishedOn: true, category: true } }),
    });
    const front = stegaClean(unwrap(read.front).items[0]);
    if (!front) return new Response("Not found", { status: 404 });

    const link = (path: string | null) => tag("link", new URL(path ?? "/", site.origin ?? request.url).href);
    const items = stegaClean(unwrap(read.posts).items).map(
      ({ id, sys, fields }) =>
        `\n<item>${tag("title", fields.heading)}${link(sys.url)}<guid isPermaLink="false">${id}</guid>` +
        `${tag("pubDate", new Date(fields.publishedOn).toUTCString())}${tag("category", fields.category?.sys.title)}${tag("description", fields.summary)}</item>`,
    );
    const feed = `<rss version="2.0"><channel>${tag("title", front.fields.name)}${link(front.sys.url)}${tag("description", front.fields.intro)}${items.join("")}\n</channel></rss>`;
    return new Response(feed, { headers: { "Content-Type": "application/rss+xml; charset=utf-8" } });
  });
}

function tag(name: string, text: string | null | undefined): string {
  return `<${name}>${escapeText(text ?? "")}</${name}>`;
}
