import { readShell, type PageContext, type TemplateProps } from "@aronia-cms/astro";
import { isAroniaError, isProblem, presetsOf, unwrap, type AroniaClient, type PageEntry, type Selected, type Where } from "@aronia-cms/client";
import { addressLocale } from "@aronia-cms/preview";
import { schema, type Schema } from "./aronia.gen";
import { maxPages, pageCount, pageNumber, sliceOf } from "./paging";
import { shell } from "./shell";
import { localeOfPath, type Locale } from "./words";

// What the pages share.

/** The blog's name: the front page's title, or null when there is no front page yet. */
export async function frontPageName(astro: PageContext<Schema>): Promise<string | null> {
  const front = await readShell(astro, shell).then(
    ({ front }) => {
      if (!isProblem(front)) return front;
      if (front.code === "not_found") return null;
      return unwrap<never>(front);
    },
    (error: unknown) => {
      if (isAroniaError(error, "not_found")) return null;
      throw error;
    },
  );
  return front?.items[0]?.sys.title ?? null;
}

/** The locale of the page being shown: the route's, else the request host's or the address's. */
export async function requestLocale(
  astro: { locals: { aronia?: { client: AroniaClient<Schema>; preview: unknown; url?: URL; responseHeaders?: Headers } }; url: URL; request?: { headers: Headers } },
  page: { entry: { locale: string }; route?: { locale: string } } | null | undefined,
): Promise<Locale> {
  if (page) return (page.route?.locale ?? page.entry.locale) as Locale;
  const aronia = astro.locals.aronia;
  if (!aronia) return localeOfPath(astro.url.pathname);
  const url = aronia.url ?? astro.url;
  try {
    const site = await aronia.client.site();
    if (site.urlStrategy === "hostPerLocale") aronia.responseHeaders?.set("Vary", "Host");
    return (
      addressLocale(site, { url: url.href, headers: astro.request?.headers ?? new Headers() }, { path: url.pathname, preview: aronia.preview !== null }) ??
      site.defaultLocale
    ) as Locale;
  } catch (error) {
    if (isAroniaError(error, "not_found")) return localeOfPath(astro.url.pathname);
    throw error;
  }
}

/** The front page's URL in a locale, or null when none is published. */
export async function frontPageUrl(client: AroniaClient<Schema>, locale: Locale): Promise<string | null> {
  try {
    const tree = await client.run(client.q.tree({ depth: 1, limit: 100, select: { sys: true }, locale }));
    return tree.items[0]?.sys.url ?? null;
  } catch (error) {
    if (isAroniaError(error, "not_found")) return null;
    throw error;
  }
}

/** What resolving a page reads: all its fields, and a post's author whole, for the bio. Other references have their title and URL without it. */
export const pageSelect = { "*": true, "...post": { author: { name: true, bio: true } } } as const;

/** What a template gets for a page type: its entry, as `pageSelect` reads it. */
export type PageProps<K extends Schema["pageTypes"]> = TemplateProps<Schema, K, typeof pageSelect>;

/** What a card in a list shows of a post. */
export const cardSelect = { heading: true, summary: true, hero: true, publishedOn: true, category: true } as const;

export type PostCard = Selected<Schema, "post", typeof cardSelect>;

/** A list's posts: the page shown, how many pages there are, and whether the first post leads. */
export interface Posts {
  items: PostCard[];
  page: number;
  pages: number;
  lead: boolean;
}

/**
 * Reads a list's page: undefined for a page that isn't a list, null for a page value that isn't a positive number without
 * leading zeros or a page past the end (the site's 404 page), otherwise its posts and page numbers.
 */
export async function readPosts(
  client: AroniaClient<Schema>,
  entry: Pick<PageEntry<Schema>, "type" | "id">,
  url: URL,
  locale: Locale,
): Promise<Posts | null | undefined> {
  let where: Where<Schema, "post">;
  let lead = false;
  switch (entry.type) {
    case "frontPage":
      where = {};
      lead = true;
      break;
    case "category":
      where = { category: entry.id };
      break;
    case "tag":
      where = { tags: { contains: entry.id } };
      break;
    default:
      return undefined;
  }
  // A repeated ?page= uses the last one, as the other front ends do.
  const values = url.searchParams.getAll("page");
  const page = pageNumber(values.length === 0 ? null : values[values.length - 1]);
  if (page === null) return null;
  // Over the offset limit before any read: the Query API would refuse the offset (usage/badInput).
  if (page > maxPages(lead)) return null;
  const { offset, limit } = sliceOf(page, lead);
  const { items, total } = await client.entries("post", {
    where,
    sort: ["-publishedOn"],
    offset,
    limit,
    select: cardSelect,
    count: "exact",
    locale,
  });
  const pages = pageCount(total ?? 0, lead);
  if (page > pages) return null;
  return { items, page, pages, lead: lead && page === 1 };
}

/** The model's presets by name: the photo crop, in the sizes browsers want. */
export const presets = presetsOf(schema);

declare global {
  namespace App {
    interface Locals {
      /** The list page's posts, read by readPosts; undefined on a page that isn't a list. */
      posts?: Posts;
    }
  }
}
