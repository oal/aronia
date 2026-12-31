import { AroniaPreview } from "@aronia-cms/tanstack-start";
import { createFileRoute, redirect } from "@tanstack/react-router";
import { SearchPage } from "../components/SearchPage";
import { searchPosts } from "../server/search";
import { localeOfPath, wordsOf } from "../words";

/** Search, at /search?q=: the default locale's search page, kept out of search engines. */
export const Route = createFileRoute("/search")({
  validateSearch: ({ q }: Record<string, unknown>): { q?: string } => (typeof q === "string" ? { q } : {}),
  loaderDeps: ({ search }) => ({ q: (search.q ?? "").trim() }),
  loader: async ({ location, deps }) => {
    const result = await searchPosts({ data: { q: deps.q, path: location.pathname } });
    if ("redirect" in result) throw redirect({ href: result.redirect + location.searchStr, statusCode: 307 });
    return result;
  },
  head: ({ loaderData }) => ({ meta: [{ title: wordsOf(loaderData?.locale ?? localeOfPath("/search")).search }, { name: "robots", content: "noindex" }] }),
  component: SearchRoute,
});

function SearchRoute() {
  const { q } = Route.useLoaderDeps();
  const { posts, more, tags, preview, locale } = Route.useLoaderData();
  return (
    <AroniaPreview session={preview}>
      <SearchPage q={q} posts={posts} more={more} tags={tags} preview={preview} locale={locale} />
    </AroniaPreview>
  );
}
