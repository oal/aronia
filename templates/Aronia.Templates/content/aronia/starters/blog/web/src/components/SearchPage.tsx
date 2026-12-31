import type { PreviewSession } from "@aronia-cms/preview";
import { countSearches } from "@aronia-cms/client/statistics";
import { useRouterState } from "@tanstack/react-router";
import { useEffect, useState } from "react";
import { maxQueryLength } from "../search";
import type { CountedTag, PostCard } from "../server/posts";
import { wordsOf, type Locale } from "../words";
import { PostList } from "./PostList";
import { TagCloud } from "./TagCloud";

interface Props {
  q: string;
  posts: PostCard[] | null;
  more: boolean;
  tags: readonly CountedTag[];
  preview: PreviewSession | null;
  locale: Locale;
}

/** The search page's form, status, results and tag cloud. */
export function SearchPage({ q, posts, more, tags, preview, locale }: Props) {
  const words = wordsOf(locale);
  const action = useRouterState({ select: (state) => state.location.pathname });
  // What people search for, how much they find and what they open, for the CMS's statistics.
  const [searches] = useState(() => countSearches());
  const count = preview === null ? posts?.length : undefined;
  useEffect(() => {
    if (count !== undefined) searches.results({ term: q, locale, results: count, settled: true });
  }, [searches, q, locale, count]);
  return (
    <>
      <header className="wrap intro">
        <h1>{words.search}</h1>
        {/* A plain form: it works before, and without, JavaScript. The key empties the field when the address loses its q. */}
        <form action={action} role="search">
          <input key={q} type="search" name="q" defaultValue={q} maxLength={maxQueryLength} aria-label={words.searchPosts} />
          <button>{words.search}</button>
        </form>
        {posts && <p role="status">{more ? words.searchBestMatches(posts.length) : words.searchFound(posts.length)}</p>}
      </header>
      {posts && posts.length > 0 && <PostList posts={posts} onOpen={searches.clicked} />}
      <TagCloud tags={tags} />
    </>
  );
}
