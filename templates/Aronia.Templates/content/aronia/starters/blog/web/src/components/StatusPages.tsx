import { AroniaStatistics } from "@aronia-cms/tanstack-start";
import { useMatch, type ErrorComponentProps } from "@tanstack/react-router";
import { useLocale } from "../locale";
import { endpointUrl, wordsOf } from "../words";

/** The front page's address in the page's language, from the root route's menu, or null when it has none. */
function useHome(): string | null {
  return useMatch({ from: "__root__", shouldThrow: false })?.loaderData?.home ?? null;
}

/** A path nothing is published at (404). */
export function NotFoundPage() {
  const words = wordsOf(useLocale());
  const home = useHome();
  const search = endpointUrl(home, words.searchPath);
  return (
    <article className="text intro">
      {/* React moves <title> and <meta> into the head. */}
      <title>{words.pageNotFound}</title>
      <meta name="robots" content="noindex" />
      <h1>{words.pageNotFound}</h1>
      <p>
        {words.notFoundLead}
        <a href={home ?? "/"}>{words.newestPosts}</a>
        {search !== null && (
          <>
            {words.notFoundOr}
            <a href={search}>{words.searchLink}</a>
          </>
        )}
        .
      </p>
      <AroniaStatistics missing />
    </article>
  );
}

export function ErrorPage({ error }: ErrorComponentProps) {
  const words = wordsOf(useLocale());
  return (
    <article className="text intro">
      <title>{words.errorTitle}</title>
      <meta name="robots" content="noindex" />
      <h1>{words.errorTitle}</h1>
      <p>{words.errorText}</p>
      {/* The details name the CMS host, so they are shown in development only. */}
      {import.meta.env.DEV && error instanceof Error && <pre>{error.message}</pre>}
    </article>
  );
}
