import { createFileRoute } from "@tanstack/react-router";
import { PageTemplate, AroniaPreview, AroniaStatistics } from "@aronia-cms/tanstack-start";
import type { Schema } from "../aronia.gen";
import { isLocale } from "../i18n";
import { headOf } from "../seo";
import { articleDetails } from "../server/articleDetails";
import { latestArticles } from "../server/articles";
import { loadForm, readFormState } from "../server/forms";
import { sectionNav } from "../server/navigation";
import { resolvePage } from "../server/page";
import { templates } from "../templates";
import { ArticleDetailsContext } from "../templates/ArticlePage";
import { ContactFormContext, SectionNavContext } from "../templates/LandingPage";
import { LatestArticles } from "../templates/NewsPage";

/**
 * The one catch-all route (docs/spec/07-frontend.md#routing-one-catch-all-route): resolve the path through the
 * Query API (the preview stack in preview), then render the template for the entry's type. A redirect (a moved page, or
 * one of the old site's addresses) comes back as the router's redirect with its status, and a path nothing holds as its
 * not-found page (404). The site is the request's host name's (the shop, or its help centre), or the preview's. Nothing here knows a page type's fields; the journal and the front page also get the newest
 * articles (a listing through the query engine), an article its author and tags through GraphQL, and a page below the
 * front page its section's pages from the tree.
 */
export const Route = createFileRoute("/$")({
  loader: async ({ location }) => {
    const { page, preview, site } = await resolvePage({ data: location.pathname });
    const { type, locale } = page.entry;
    // The journal is the shop's (articles are allowed in the main site only): its front page lists them, the help
    // centre's doesn't.
    const listsArticles = page.entry.sys.site === "main" && (type === "newsPage" || (type === "landingPage" && page.breadcrumbs.length === 0));
    // A landing page's section: the page itself just below the front page, else its ancestor there.
    const section = type === "landingPage" && page.breadcrumbs.length > 0 ? (page.breadcrumbs[1]?.id ?? page.entry.id) : null;
    // A page's form is read whole; a form that isn't live in the page's language is null and draws nothing.
    const formRef = type === "landingPage" ? page.entry.fields.form : null;
    // The sample draws one copy of the form; a page with more copies numbers them 0, 1, ... with `instance`.
    const formInstance = "0";
    const [latest, details, nav, form] = await Promise.all([
      listsArticles ? latestArticles({ data: locale }).then((list) => list.items) : [],
      // The article page's author and tags come through GraphQL (a trusted document in production).
      type === "article" ? articleDetails({ data: { id: page.entry.id, locale } }) : null,
      section !== null && isLocale(locale) ? sectionNav({ data: { root: section, locale } }) : null,
      formRef ? loadForm({ data: { id: formRef.id, locale } }) : null,
    ]);
    const formState = form ? await readFormState({ data: { formId: form.id, instance: formInstance } }) : null;
    return { page, preview, site, latest, details, nav, form, formState, formInstance };
  },
  // An article an editor hid from search engines is `noindex`, as is every page in preview and every page of a site
  // that isn't indexable here.
  head: ({ loaderData }) => (loaderData ? headOf(loaderData.page, loaderData) : {}),
  component: CatchAll,
});

function CatchAll() {
  const { page, preview, latest, details, nav, form, formState, formInstance } = Route.useLoaderData();
  return (
    <AroniaPreview session={preview}>
      <AroniaStatistics page={page} preview={preview} />
      <LatestArticles.Provider value={latest}>
        <ArticleDetailsContext.Provider value={details}>
          <SectionNavContext.Provider value={nav}>
            <ContactFormContext.Provider value={{ form, state: formState, instance: formInstance }}>
              <PageTemplate<Schema> templates={templates} page={page} />
            </ContactFormContext.Provider>
          </SectionNavContext.Provider>
        </ArticleDetailsContext.Provider>
      </LatestArticles.Provider>
    </AroniaPreview>
  );
}
