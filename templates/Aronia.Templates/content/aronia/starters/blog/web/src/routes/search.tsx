import { useEffect, useState } from "react";
import { createFileRoute } from "@tanstack/react-router";
import { countSearches } from "@aronia-cms/client/statistics";
import { AroniaPreview } from "@aronia-cms/tanstack-start";
import { PostList } from "../components/PostList";
import { TagCloud } from "../components/TagCloud";
import { useLocale } from "../locale";
import { maxQueryLength, searchPosts } from "../server/search";
import { localeOfPath, wordsOf } from "../words";

/** Search, at /search?q=: a page of the site's own rather than an entry, kept out of search engines. */
export const Route = createFileRoute("/search")({
  validateSearch: ({ q }: Record<string, unknown>): { q?: string } => (typeof q === "string" ? { q } : {}),
  loaderDeps: ({ search }) => ({ q: search.q?.trim() ?? "" }),
  loader: ({ deps }) => searchPosts({ data: deps.q }),
  head: () => ({ meta: [{ title: wordsOf(localeOfPath("/search")).search }, { name: "robots", content: "noindex" }] }),
  component: SearchPage,
});

function SearchPage() {
  const { q } = Route.useLoaderDeps();
  const { posts, more, tags, preview } = Route.useLoaderData();
  const locale = useLocale();
  const words = wordsOf(locale);
  // What people search for, how much they find and what they open, for the CMS's statistics.
  const [searches] = useState(() => countSearches());
  const count = preview === null ? posts?.length : undefined;
  useEffect(() => {
    if (count !== undefined) searches.results({ term: q, locale, results: count, settled: true });
  }, [searches, q, locale, count]);
  return (
    <AroniaPreview session={preview}>
      <header className="wrap intro">
        <h1>{words.search}</h1>
        {/* A plain form: it works before, and without, JavaScript. The key empties the field when the address loses its q. */}
        <form action="/search" role="search">
          <input key={q} type="search" name="q" defaultValue={q} maxLength={maxQueryLength} aria-label={words.searchPosts} />
          <button>{words.search}</button>
        </form>
        {posts && <p role="status">{more ? words.searchBestMatches(posts.length) : words.searchFound(posts.length)}</p>}
      </header>
      {posts && posts.length > 0 && <PostList posts={posts} onOpen={searches.clicked} />}
      <TagCloud tags={tags} />
    </AroniaPreview>
  );
}
