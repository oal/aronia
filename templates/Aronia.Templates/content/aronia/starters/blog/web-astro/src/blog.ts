import type { TemplateProps } from "@aronia-cms/astro";
import { presetsOf, type AroniaClient, type PageEntry, type Selected, type Where } from "@aronia-cms/client";
import { schema, type Schema } from "./aronia.gen";
import { maxPages, pageCount, pageNumber, sliceOf } from "./paging";

// What the pages share. The blog has one locale; with more, pass `locale` to each read (client.entries, tree, search).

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
