import { useEffect, useState } from "react";
import { createFileRoute } from "@tanstack/react-router";
import { countSearches } from "@aronia-cms/client/statistics";
import { AroniaPreview } from "@aronia-cms/tanstack-start";
import { PostList } from "../components/PostList";
import { TagCloud } from "../components/TagCloud";
import { maxQueryLength, searchPosts } from "../server/search";

/** Search, at /search?q=: a page of the site's own rather than an entry, kept out of search engines. */
export const Route = createFileRoute("/search")({
  validateSearch: ({ q }: Record<string, unknown>): { q?: string } => (typeof q === "string" ? { q } : {}),
  loaderDeps: ({ search }) => ({ q: search.q?.trim() ?? "" }),
  loader: ({ deps }) => searchPosts({ data: deps.q }),
  head: () => ({ meta: [{ title: "Search" }, { name: "robots", content: "noindex" }] }),
  component: SearchPage,
});

function SearchPage() {
  const { q } = Route.useLoaderDeps();
  const { posts, more, tags, preview } = Route.useLoaderData();
  // What people search for, how much they find and what they open, for the CMS's statistics.
  const [searches] = useState(() => countSearches());
  const count = preview === null ? posts?.length : undefined;
  useEffect(() => {
    if (count !== undefined) searches.results({ term: q, locale: "en", results: count, settled: true });
  }, [searches, q, count]);
  return (
    <AroniaPreview session={preview}>
      <header className="wrap intro">
        <h1>Search</h1>
        {/* A plain form: it works before, and without, JavaScript. The key empties the field when the address loses its q. */}
        <form action="/search" role="search">
          <input key={q} type="search" name="q" defaultValue={q} maxLength={maxQueryLength} aria-label="Search posts" />
          <button>Search</button>
        </form>
        {posts && <p role="status">{more ? `The ${posts.length} best matches.` : found(posts.length)}</p>}
      </header>
      {posts && posts.length > 0 && <PostList posts={posts} onOpen={searches.clicked} />}
      <TagCloud tags={tags} />
    </AroniaPreview>
  );
}

function found(count: number): string {
  if (count === 0) return "Nothing matches that. Try another word, or a tag.";
  return count === 1 ? "1 post found." : `${count} posts found.`;
}
