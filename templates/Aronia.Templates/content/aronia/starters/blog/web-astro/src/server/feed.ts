import { resolvePage, stegaClean } from "@aronia-cms/astro";
import { siteOrigin } from "@aronia-cms/client";
import type { APIRoute } from "astro";
import { cardSelect, requestLocale } from "../blog";
import { isFeedCacheable } from "../feedCache";
import { endpointUrl, type Locale } from "../words";

/** A text in XML, without the marks it carries in the admin's preview pane. */
const text = (value: string | null | undefined) => stegaClean(value ?? "").replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");

/** The front page's feed: the twenty newest posts in its language. Its links are absolute, as feed readers need them. */
export const GET: APIRoute = async (context) => {
  const path = new URL(context.request.url).pathname;
  const parent = path.lastIndexOf("/") > 0 ? path.slice(0, path.lastIndexOf("/")) : "/";
  await requestLocale(context, null);
  const front = await resolvePage(context, { path: parent, select: { name: true, intro: true } });
  if (front.kind === "redirect") {
    const location = front.response.headers.get("Location");
    return location === null
      ? front.response
      : new Response(null, { status: front.response.status, headers: { Location: endpointUrl(location, "feed.xml") ?? location } });
  }
  if (front.kind !== "page") return front.response;
  const { page, site, client } = front;
  if (page.entry.type !== "frontPage") return new Response(null, { status: 404 });
  const { name, intro } = page.entry.fields;
  const locale = page.route.locale as Locale;
  // The middleware's public URL comes from the Host header (Astro's own URL can be a probe host when allowedDomains
  // doesn't match).
  const url = context.locals.aronia?.url ?? context.url;
  const origin = (site ? siteOrigin(site, locale) : null) ?? url;
  const link = (to: string | null) => text(new URL(to ?? "/", origin).href);
  // Without an origin (Sites in the host's configuration), or on a host that isn't one of the site's origins, links follow the address asked for, which no other visitor may be given.
  const cacheable = isFeedCacheable(site, url);

  const { items } = await client.entries("post", { sort: ["-publishedOn"], limit: 20, select: cardSelect, locale, where: { locale } });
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
      ...(cacheable ? {} : { "Cache-Control": "no-store" }),
    },
  });
};
