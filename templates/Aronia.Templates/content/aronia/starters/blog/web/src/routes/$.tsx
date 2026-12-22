import { createFileRoute } from "@tanstack/react-router";
import { PageTemplate, AroniaPreview, AroniaStatistics, pageHead, seoHead } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { resolvePage } from "../server/page";
import { templates } from "../templates";

/**
 * Every address that is an entry's (docs/spec/07-frontend.md#routing-one-catch-all-route): resolve the path through the Query
 * API, then render the template for the entry's type.
 */
export const Route = createFileRoute("/$")({
  // ?after= is the cursor of a list's page before. Being in loaderDeps is what makes a new one load a new page.
  validateSearch: ({ after }: Record<string, unknown>): { after?: string } => (typeof after === "string" && after !== "" ? { after } : {}),
  loaderDeps: ({ search }) => ({ after: search.after }),
  loader: ({ location, deps }) => resolvePage({ data: { path: location.pathname, after: deps.after } }),
  head: ({ loaderData, match }) => {
    if (!loaderData) return {};
    const { page, site, preview, beside } = loaderData;
    const siteName = page.entry.type === "frontPage" ? page.entry.fields.name : null; // search engines read it on the front page
    // An older page of a list (components/PostPages.tsx) is no copy of the first: its canonical URL has its cursor.
    const after = beside.posts.first ? undefined : match.search.after;
    const own = pageHead<Schema>(templates, page);
    const canonical = after ? `?after=${encodeURIComponent(after)}` : own.canonical;
    return seoHead(page, { ...own, site, siteName, canonical, noIndex: preview !== null || own.noIndex === true });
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
