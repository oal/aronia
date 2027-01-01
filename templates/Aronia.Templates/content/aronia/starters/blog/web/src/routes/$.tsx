import { createFileRoute } from "@tanstack/react-router";
import { PageTemplate, AroniaPreview, AroniaStatistics, pageHead, seoHead } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { SearchPage } from "../components/SearchPage";
import type { Menu } from "../server/menu";
import { resolvePage } from "../server/page";
import { templates } from "../templates";
import { wordsOf } from "../words";

/**
 * Every address that is an entry's (docs/spec/07-frontend.md#routing-one-catch-all-route): resolve the path through the Query
 * API, then render the template for the entry's type.
 */
export const Route = createFileRoute("/$")({
  // ?page= is a list's page number. Being in loaderDeps is what makes a new one load a new page. It is checked on the
  // server, where a list is known from another page (a page that isn't a list ignores it).
  validateSearch: ({ page, q }: Record<string, unknown>): { page?: string; q?: string } => ({
    ...(typeof page === "string" ? { page } : {}),
    ...(typeof q === "string" ? { q } : {}),
  }),
  loaderDeps: ({ search }) => ({ page: search.page, q: search.q?.trim() }),
  loader: ({ location, deps }) => resolvePage({ data: { path: location.pathname, page: deps.page, q: deps.q } }),
  head: ({ loaderData, matches }) => {
    if (!loaderData) return {};
    if (loaderData.kind === "search") {
      return { meta: [{ title: wordsOf(loaderData.locale).search }, { name: "robots", content: "noindex" }] };
    }
    const { page, site, preview, beside } = loaderData;
    // The front page names the blog (the root route's menu): search results and link previews read it on every page.
    const siteName = (matches[0]?.loaderData as Menu | undefined)?.name ?? null;
    // An older page of a list (components/PostPages.tsx) is no copy of the first: its canonical URL and title name its page.
    const current = beside.posts.page;
    const own = pageHead<Schema>(templates, page);
    const title = current > 1 && own.title ? wordsOf(page.route.locale).pageTitle(own.title, current) : undefined;
    const canonical = current > 1 ? `?page=${current}` : own.canonical;
    return seoHead(page, {
      ...own,
      ...(title ? { title } : {}),
      site,
      siteName,
      canonical,
      noIndex: preview !== null || own.noIndex === true,
    });
  },
  component: CatchAll,
});

function CatchAll() {
  const { q = "" } = Route.useLoaderDeps();
  const data = Route.useLoaderData();
  if (data.kind === "search") {
    return (
      <AroniaPreview session={data.preview}>
        <SearchPage q={q} posts={data.posts} more={data.more} tags={data.tags} preview={data.preview} locale={data.locale} />
      </AroniaPreview>
    );
  }
  const { page, preview } = data;
  return (
    <AroniaPreview session={preview}>
      <AroniaStatistics page={page} preview={preview} />
      <PageTemplate<Schema> templates={templates} page={page} />
    </AroniaPreview>
  );
}
