import type { AroniaClient } from "@aronia-cms/client";
import type { PreviewSession } from "@aronia-cms/preview";
import { getRequestHeader, getRequestUrl } from "@tanstack/react-start/server";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import type { Schema } from "../aronia.gen";
import { maxQueryLength } from "../search";
import { endpointUrl, localeOfRequest, mayBeSearchPath, wordsOf, type Locale } from "../words";
import { cardFields, countTags, type CountedTag, type PostCard } from "./posts";

export interface SearchResult {
  posts: PostCard[] | null;
  more: boolean;
  tags: CountedTag[];
  preview: PreviewSession | null;
  locale: Locale;
}

export async function searchAddress(
  client: AroniaClient<Schema>,
  path: string,
  preview: PreviewSession | null,
): Promise<{ locale: Locale; searchUrl: string | null }> {
  const url = getRequestUrl();
  const site = await client.site();
  const locale = localeOfRequest(site, { url: url.href, headers: { get: (name) => getRequestHeader(name) ?? null } }, path, preview !== null);
  const tree = await client.run(client.q.tree({ depth: 1, limit: 100, select: { sys: true }, locale }));
  return { locale, searchUrl: endpointUrl(tree.items[0]?.sys.url, wordsOf(locale).searchPath) };
}

/** The search page's posts (null before a search), the tag cloud, and the locale. */
export async function readSearch(
  client: AroniaClient<Schema>,
  q: string,
  locale: Locale,
): Promise<Omit<SearchResult, "preview" | "locale">> {
  const tags = await countTags(client, locale);
  let posts: PostCard[] | null = q === "" ? null : [];
  let more = false;
  // Nothing the form sends is longer or has a NUL, but an address can: those find nothing.
  if (q !== "" && q.length <= maxQueryLength && !q.includes("\0")) {
    // Best match first: headings weigh more than the [Searchable] fields.
    const found = await client.search(q, { type: "post", select: cardFields, limit: 12, locale, where: { locale } });
    posts = found.items;
    more = found.next !== null;
  }
  return { posts, more, tags };
}

/** The search page at a path, or null when the path isn't a locale's search page. */
export async function searchAt(client: AroniaClient<Schema>, path: string, q: string | undefined): Promise<SearchResult | null> {
  if (!mayBeSearchPath(path)) return null;
  return withRequest(client, async (from, preview) => {
    const { locale, searchUrl } = await searchAddress(from, path, preview);
    if (searchUrl !== path) return null;
    return { ...(await readSearch(from, (q ?? "").trim(), locale)), preview, locale };
  });
}
