import type { AroniaClient, Selected } from "@aronia-cms/client";
import type { Schema } from "../aronia.gen";

/** What a post shows in a list. Only these fields are read: `select` narrows the answer and its type. */
export const cardFields = { heading: true, summary: true, hero: true, publishedOn: true, category: true } as const;

export type PostCard = Selected<Schema, "post", typeof cardFields>;

/** Which posts: `where` takes the model's [Filterable] fields, here one of these. */
export type PostFilter = { category: string } | { tags: { contains: string } };

/** Posts, newest first; `after` is the `next` of the page before. */
export async function newestPosts(client: AroniaClient<Schema>, { where, limit, after }: { where?: PostFilter; limit: number; after?: string | undefined }) {
  const { items, next } = await client.entries("post", {
    sort: ["-publishedOn"],
    select: cardFields,
    limit,
    ...(where ? { where } : {}),
    ...(after ? { cursor: after } : {}),
  });
  return { items, next };
}

/** The 50 most used tags, in alphabetical order, each with how many posts have it. One query counts them all. */
export async function countTags(client: AroniaClient<Schema>) {
  const { items } = await client.counts("post", "tags");
  return items
    .map(({ value, count }) => ({ tag: value, count }))
    .sort((a, b) => (a.tag.sys.title ?? "").localeCompare(b.tag.sys.title ?? ""));
}

export type CountedTag = Awaited<ReturnType<typeof countTags>>[number];
