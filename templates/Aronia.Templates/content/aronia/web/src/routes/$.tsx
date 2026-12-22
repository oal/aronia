import { createFileRoute } from "@tanstack/react-router";
import { PageTemplate, AroniaPreview, AroniaStatistics, pageHead, seoHead } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { resolvePage } from "../server/page";
import { templates } from "../templates";

/**
 * The one catch-all route (docs/spec/07-frontend.md#routing-one-catch-all-route): resolve the path through the Query
 * API, then render the template for the entry's type.
 */
export const Route = createFileRoute("/$")({
  loader: ({ location }) => resolvePage({ data: location.pathname }),
  head: ({ loaderData }) => {
    if (!loaderData) return {};
    const own = pageHead<Schema>(templates, loaderData.page);
    return seoHead(loaderData.page, { ...own, site: loaderData.site, noIndex: loaderData.preview !== null || own.noIndex === true });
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
