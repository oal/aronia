import { isAroniaError, type AroniaClient, type PageEntry } from "@aronia-cms/client";
import { notFound } from "@tanstack/react-router";
import { createServerFn } from "@tanstack/react-start";
import { loadPage, pathInput, withRequest } from "@aronia-cms/tanstack-start/server";
import type { Schema } from "../aronia.gen";
import { cms } from "./cms";
import { countTags, newestPosts, type CountedTag, type PostCard, type PostFilter } from "./posts";

/** What a template shows beside its own entry. */
export interface Beside {
  /** A list's posts; `next` is the cursor of the page after, `first` whether this is the first page. */
  posts: { items: PostCard[]; next: string | null; first: boolean };
  /** The front page's tag cloud. */
  tags: CountedTag[];
  /** A post's "Read next". */
  readNext: PostCard[];
  /** A post's author's bio. */
  bio: string | null;
  /** Who took its photo. */
  credit: string | null;
}

/**
 * Resolves a path on the server: the page (from the preview stack in preview) and what its template shows beside it, with the
 * cache tags of both, so that publishing either purges the page. A redirect and a missing route are thrown as the router's own.
 */
export const resolvePage = createServerFn({ method: "GET" })
  // Checked, as it arrives over the wire when a visitor follows a link.
  .validator((input: { path: string; after?: string | undefined }) => ({
    path: pathInput(input.path),
    after: typeof input.after === "string" ? input.after : undefined,
  }))
  .handler(async ({ data: { path, after } }) => {
    const loaded = await loadPage(cms, path);
    try {
      return { ...loaded, beside: await withRequest(cms, (client) => readBeside(client, loaded.page.entry, after)) };
    } catch (error) {
      // An ?after= that isn't a cursor of this list: the 404 page.
      if (isAroniaError(error, "usage") && error.reason === "badCursor") throw notFound();
      throw error;
    }
  });

const nothing: Beside = { posts: { items: [], next: null, first: true }, tags: [], readNext: [], bio: null, credit: null };

async function readBeside(client: AroniaClient<Schema>, entry: PageEntry<Schema>, after: string | undefined): Promise<Beside> {
  const list = async (options: { where?: PostFilter; limit: number }) => ({ ...(await newestPosts(client, { ...options, after })), first: after === undefined });
  switch (entry.type) {
    case "frontPage": {
      // Seven on the first page: the one that leads, and two rows of three.
      const [posts, tags] = await Promise.all([list({ limit: after ? 9 : 7 }), countTags(client)]);
      return { ...nothing, posts, tags };
    }
    case "category":
      return { ...nothing, posts: await list({ where: { category: entry.id }, limit: 9 }) };
    case "tag":
      return { ...nothing, posts: await list({ where: { tags: { contains: entry.id } }, limit: 9 }) };
    case "post": {
      const { category, author, hero } = entry.fields;
      const [newest, authors, photos] = await Promise.all([
        // A draft may not have its category yet, whatever its type says.
        category && newestPosts(client, { where: { category: category.id }, limit: 4 }),
        // The post's own reference has the author's name only.
        author && client.entries("author", { where: { id: author.id }, select: { bio: true } }),
        // As it has what an image needs of the photo: the credit is read from the photo itself.
        hero && client.entries("photo", { where: { id: hero.id }, select: { credit: true } }),
      ]);
      // The newest others in the category.
      const readNext = (newest?.items ?? []).filter((post) => post.id !== entry.id).slice(0, 3);
      return { ...nothing, readNext, bio: authors?.items[0]?.fields.bio ?? null, credit: photos?.items[0]?.fields.credit ?? null };
    }
    case "page":
      return nothing;
  }
}
