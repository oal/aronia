import { isAroniaError, localeFromHost, siteOrigin } from "@aronia-cms/client";
import { escapeText } from "@aronia-cms/richtext";
import { stegaClean } from "@aronia-cms/tanstack-start";
import { setResponseHeader } from "@tanstack/react-start/server";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { endpointUrl, localeOfRequest, type Locale } from "../words";
import { cms } from "./cms";

/** A front page's feed: the twenty newest posts in its language. Its links are absolute, as feed readers need them. */
export function feedResponse(request: Request): Promise<Response> {
  const path = new URL(request.url).pathname;
  const parent = path.lastIndexOf("/") > 0 ? path.slice(0, path.lastIndexOf("/")) : "/";
  return withRequest(cms, async (client, preview) => {
    const site = await client.site();
    if (site.urlStrategy === "hostPerLocale") setResponseHeader("Vary", "Host");
    // Without an origin (Sites in the host's configuration), or on a host that isn't one of the site's origins, links follow the address asked for, which no other visitor may be given.
    const origins = { ...site.origins, ...(site.origin === null ? {} : { "": site.origin }) };
    if (localeFromHost(request.url, { origins }) === null) setResponseHeader("Cache-Control", "no-store");
    const requestLocale = localeOfRequest(site, request, parent, preview !== null);
    let resolved;
    try {
      resolved = await client.resolve(parent, { locale: requestLocale });
    } catch (error) {
      if (isAroniaError(error, "not_found")) return new Response("Not found", { status: 404 });
      throw error;
    }
    if (resolved.kind === "redirect") {
      const location = endpointUrl(resolved.location, "feed.xml") ?? resolved.location;
      return new Response(null, { status: resolved.status, headers: { Location: location } });
    }
    if (resolved.kind !== "entry" || resolved.entry.type !== "frontPage") return new Response("Not found", { status: 404 });
    const front = stegaClean(resolved.entry);
    const locale = resolved.route.locale as Locale;
    const { items } = await client.entries("post", {
      sort: ["-publishedOn"],
      limit: 20,
      select: { heading: true, summary: true, publishedOn: true, category: true },
      locale,
      where: { locale },
    });
    const origin = siteOrigin(site, locale) ?? request.url;
    const link = (to: string | null) => tag("link", new URL(to ?? "/", origin).href);
    const posts = stegaClean(items).map(
      ({ id, sys, fields }) =>
        `\n<item>${tag("title", fields.heading)}${link(sys.url)}<guid isPermaLink="false">${id}</guid>` +
        `${tag("pubDate", new Date(fields.publishedOn).toUTCString())}${tag("category", fields.category?.sys.title)}${tag("description", fields.summary)}</item>`,
    );
    const feed = `<rss version="2.0"><channel>${tag("title", front.fields.name)}${link(front.sys.url)}${tag("description", front.fields.intro)}${posts.join("")}\n</channel></rss>`;
    return new Response(feed, { headers: { "Content-Type": "application/rss+xml; charset=utf-8" } });
  });
}

function tag(name: string, text: string | null | undefined): string {
  return `<${name}>${escapeText(text ?? "")}</${name}>`;
}
