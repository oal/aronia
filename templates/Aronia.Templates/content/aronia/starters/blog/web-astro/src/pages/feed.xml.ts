import { resolvePage, stegaClean } from "@aronia-cms/astro";
import type { APIRoute } from "astro";
import { cardSelect } from "../blog";

/** A text in XML, without the marks it carries in the admin's preview pane. */
const text = (value: string | null | undefined) => stegaClean(value ?? "").replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");

/** The front page's feed, at /feed.xml: the twenty newest posts. Its links are absolute, as feed readers need them. */
export const GET: APIRoute = async (context) => {
  const front = await resolvePage(context, { path: "/", select: { name: true, intro: true } });
  if (front.kind !== "page") return front.response;
  const { page, site, client } = front;
  if (page.entry.type !== "frontPage") return new Response(null, { status: 404 });
  const { name, intro } = page.entry.fields;
  const link = (path: string | null) => text(new URL(path ?? "/", site?.origin ?? context.url).href);

  const { items } = await client.entries("post", { sort: ["-publishedOn"], limit: 20, select: cardSelect });
  const posts = items.map(({ id, sys, fields }) => `
    <item>
      <title>${text(fields.heading)}</title>
      <link>${link(sys.url)}</link>
      <guid isPermaLink="false">${id}</guid>
      <pubDate>${new Date(fields.publishedOn).toUTCString()}</pubDate>
      <category>${text(fields.category?.sys.title)}</category>
      <description>${text(fields.summary)}</description>
    </item>`);

  return new Response(`<rss version="2.0">
  <channel>
    <title>${text(name)}</title>
    <link>${link(page.entry.sys.url)}</link>
    <description>${text(intro)}</description>${posts.join("")}
  </channel>
</rss>`, {
    headers: {
      "Content-Type": "application/rss+xml; charset=utf-8",
      // Without an origin (Sites in the host's configuration) links follow the address asked for, which no other visitor may be given.
      ...(site?.origin ? {} : { "Cache-Control": "no-store" }),
    },
  });
};
