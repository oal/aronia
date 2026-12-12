import { createFileRoute } from "@tanstack/react-router";
import { PageTemplate, AroniaPreview, pageHead, seoHead } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { articleDetails } from "../server/articleDetails";
import { latestArticles } from "../server/articles";
import { resolvePage } from "../server/page";
import { templates } from "../templates";
import { ArticleDetailsContext } from "../templates/ArticlePage";
import { LatestArticles } from "../templates/NewsPage";

/**
 * The one catch-all route (docs/spec/07-frontend.md#routing-one-catch-all-route): resolve the path through the
 * Query API (the preview stack in preview), then render the template for the entry's type. Nothing here knows a page
 * type's fields; the journal and the front page also get the newest articles (a listing through the query engine), and
 * an article its author and tags through GraphQL.
 */
export const Route = createFileRoute("/$")({
  loader: async ({ location }) => {
    const { page, preview, site } = await resolvePage({ data: location.pathname });
    const listsArticles = page.entry.type === "newsPage" || (page.entry.type === "landingPage" && page.breadcrumbs.length === 0);
    const latest = listsArticles ? (await latestArticles({ data: page.entry.locale })).items : [];
    // The article page's author and tags come through GraphQL (a trusted document in production).
    const details = page.entry.type === "article" ? await articleDetails({ data: { id: page.entry.id, locale: page.entry.locale } }) : null;
    return { page, preview, site, latest, details };
  },
  head: ({ loaderData }) => {
    if (!loaderData) return {};
    const { page, preview, site } = loaderData;
    const { title, description } = pageHead<Schema>(templates, page);
    // An article an editor hid from search engines is `noindex`, as is every page in preview.
    const hidden = page.entry.type === "article" && page.entry.fields.seo.noIndex;
    return seoHead(page, { title, description, site, noIndex: preview !== null || hidden });
  },
  component: CatchAll,
});

function CatchAll() {
  const { page, preview, latest, details } = Route.useLoaderData();
  return (
    <AroniaPreview session={preview}>
      <LatestArticles.Provider value={latest}>
        <ArticleDetailsContext.Provider value={details}>
          <PageTemplate<Schema> templates={templates} page={page} />
        </ArticleDetailsContext.Provider>
      </LatestArticles.Provider>
    </AroniaPreview>
  );
}
