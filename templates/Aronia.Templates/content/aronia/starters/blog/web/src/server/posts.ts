import { MAX_BATCH, unwrap, type AroniaClient, type Selected } from "@aronia-cms/client";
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

/** The tags in use, each with how many posts have it. */
export async function countTags(client: AroniaClient<Schema>) {
  const { items } = await client.entries("tag", { sort: ["title"], limit: 50, select: { label: true } });
  const counted = [];
  // One count per tag, as many to a request as a batch holds.
  for (let start = 0; start < items.length; start += MAX_BATCH) {
    const tags = items.slice(start, start + MAX_BATCH);
    const counts = await client.batch(
      Object.fromEntries(
        tags.map((tag, i) => [`tag${i}`, client.q.entries("post", { where: { tags: { contains: tag.id } }, select: { heading: true }, limit: 1, count: "exact" })]),
      ),
    );
    counted.push(...tags.map((tag, i) => ({ tag, count: unwrap(counts[`tag${i}`]!).total ?? 0 })));
  }
  return counted.filter(({ count }) => count > 0);
}

export type CountedTag = Awaited<ReturnType<typeof countTags>>[number];
