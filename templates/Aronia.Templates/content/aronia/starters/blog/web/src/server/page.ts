import type { AroniaClient, PageEntry } from "@aronia-cms/client";
import { isNotFound, notFound } from "@tanstack/react-router";
import { createServerFn } from "@tanstack/react-start";
import { loadPage, pathInput, withRequest } from "@aronia-cms/tanstack-start/server";
import type { Schema } from "../aronia.gen";
import { maxPages, pageCount, pageNumber, sliceOf } from "../paging";
import type { Locale } from "../words";
import { cms } from "./cms";
import { countTags, newestPosts, type CountedTag, type PostCard, type PostFilter } from "./posts";
import { searchAt } from "./searchData";

/** What a template shows beside its own entry. */
export interface Beside {
  /** A list's posts: the page shown, how many pages there are, and whether the first post leads. */
  posts: { items: PostCard[]; page: number; pages: number; lead: boolean };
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
  .validator((input: { path: string; page?: string | undefined; q?: string | undefined }) => ({
    path: pathInput(input.path),
    page: typeof input.page === "string" ? input.page : undefined,
    q: typeof input.q === "string" ? input.q : undefined,
  }))
  .handler(async ({ data: { path, page, q } }) => {
    const search = await searchAt(cms, path, q);
    if (search !== null) return { kind: "search" as const, ...search };
    const loaded = await loadPage(cms, path);
    const locale = loaded.page.route.locale as Locale;
    return { kind: "page" as const, ...loaded, beside: await withRequest(cms, (client) => readBeside(client, loaded.page.entry, page, locale)) };
  });

const nothing: Beside = { posts: { items: [], page: 1, pages: 1, lead: false }, tags: [], readNext: [], bio: null, credit: null };

async function readBeside(client: AroniaClient<Schema>, entry: PageEntry<Schema>, pageValue: string | undefined, locale: Locale): Promise<Beside> {
  // Checked before anything is read (countTags too): an invalid value or one over the offset limit is the 404 page.
  const pageOf = (lead: boolean) => {
    const page = pageNumber(pageValue);
    if (page === null) throw notFound();
    // Over the offset limit before any read: the Query API would refuse the offset (usage/badInput).
    if (page > maxPages(lead)) throw notFound();
    return page;
  };
  const list = async (page: number, options: { where?: PostFilter; lead: boolean }) => {
    const { offset, limit } = sliceOf(page, options.lead);
    const { items, total } = await newestPosts(client, {
      ...(options.where ? { where: options.where } : {}),
      offset,
      limit,
      count: true,
      locale,
    });
    const pages = pageCount(total, options.lead);
    if (page > pages) throw notFound();
    return { items, page, pages, lead: options.lead && page === 1 };
  };
  switch (entry.type) {
    case "frontPage": {
      // Seven on the first page: the one that leads, and two rows of three.
      const page = pageOf(true);
      const [posts, tags] = await Promise.all([list(page, { lead: true }), countTags(client, locale)]);
      return { ...nothing, posts, tags };
    }
    case "category": {
      const page = pageOf(false);
      return { ...nothing, posts: await list(page, { where: { category: entry.id }, lead: false }) };
    }
    case "tag": {
      const page = pageOf(false);
      return { ...nothing, posts: await list(page, { where: { tags: { contains: entry.id } }, lead: false }) };
    }
    case "post": {
      const { category, author, hero } = entry.fields;
      const [newest, authors, photos] = await Promise.all([
        // A draft may not have its category yet, whatever its type says.
        category && newestPosts(client, { where: { category: category.id }, limit: 4, locale }),
        // The post's own reference has the author's name only.
        author && client.entries("author", { where: { id: author.id }, select: { bio: true }, locale }),
        // As it has what an image needs of the photo: the credit is read from the photo itself.
        hero && client.entries("photo", { where: { id: hero.id }, select: { credit: true }, locale }),
      ]);
      // The newest others in the category.
      const readNext = (newest?.items ?? []).filter((post) => post.id !== entry.id).slice(0, 3);
      return { ...nothing, readNext, bio: authors?.items[0]?.fields.bio ?? null, credit: photos?.items[0]?.fields.credit ?? null };
    }
    case "page":
      return nothing;
  }
}
