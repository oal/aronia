import { createFileRoute } from "@tanstack/react-router";
import { PageTemplate, AroniaPreview, AroniaStatistics, pageHead, seoHead } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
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
  validateSearch: ({ page }: Record<string, unknown>): { page?: string } => (typeof page === "string" ? { page } : {}),
  loaderDeps: ({ search }) => ({ page: search.page }),
  loader: ({ location, deps }) => resolvePage({ data: { path: location.pathname, page: deps.page } }),
  head: ({ loaderData }) => {
    if (!loaderData) return {};
    const { page, site, preview, beside } = loaderData;
    const siteName = page.entry.type === "frontPage" ? page.entry.fields.name : null; // search engines read it on the front page
    // An older page of a list (components/PostPages.tsx) is no copy of the first: its canonical URL and title name its page.
    const current = beside.posts.page;
    const own = pageHead<Schema>(templates, page);
    const title = current > 1 && own.title ? wordsOf(page.entry.locale).pageTitle(own.title, current) : undefined;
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
  const { page, preview } = Route.useLoaderData();
  return (
    <AroniaPreview session={preview}>
      <AroniaStatistics page={page} preview={preview} />
      <PageTemplate<Schema> templates={templates} page={page} />
    </AroniaPreview>
  );
}
