import type { AroniaClient, Selected } from "@aronia-cms/client";
import type { Schema } from "../aronia.gen";
import type { Locale } from "../words";

/** What a post shows in a list. Only these fields are read: `select` narrows the answer and its type. */
export const cardFields = { heading: true, summary: true, hero: true, publishedOn: true, category: true } as const;

export type PostCard = Selected<Schema, "post", typeof cardFields>;

/** Which posts: `where` takes the model's [Filterable] fields, here one of these. */
export type PostFilter = { category: string } | { tags: { contains: string } };

/**
 * Posts, newest first, starting at `offset`. `count` asks for the total as well (one more query), which a list needs
 * to know how many pages it has; "Read next" doesn't.
 */
export async function newestPosts(
  client: AroniaClient<Schema>,
  { where, limit, offset = 0, count = false, locale }: { where?: PostFilter; limit: number; offset?: number; count?: boolean; locale?: Locale },
) {
  const { items, total } = await client.entries("post", {
    sort: ["-publishedOn"],
    select: cardFields,
    limit,
    offset,
    ...(count ? { count: "exact" as const } : {}),
    ...(where ? { where } : {}),
    ...(locale ? { locale } : {}),
  });
  return { items, total: total ?? 0 };
}

/** The 50 most used tags, in alphabetical order, each with how many posts have it. One query counts them all. */
export async function countTags(client: AroniaClient<Schema>, locale?: Locale, onlyLocale = false) {
  const { items } = await client.counts(
    "post",
    "tags",
    locale === undefined ? undefined : { locale, ...(onlyLocale ? { where: { locale } } : {}) },
  );
  return items
    .map(({ value, count }) => ({ tag: value, count }))
    .sort((a, b) => (a.tag.sys.title ?? "").localeCompare(b.tag.sys.title ?? ""));
}

export type CountedTag = Awaited<ReturnType<typeof countTags>>[number];
