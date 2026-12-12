import { useRouterState, type ErrorComponentProps } from "@tanstack/react-router";
import { homeOf, localeOfPath, wordsOf } from "../i18n";

/** The locale of the address being shown: its prefix, since there is no page to ask. */
function useLocale() {
  return localeOfPath(useRouterState({ select: (state) => state.location.pathname }));
}

export function NotFoundPage() {
  const locale = useLocale();
  const words = wordsOf(locale);
  return (
    <article className="status-page">
      {/* React hoists <title> into the head. */}
      <title>{words.notFoundTitle}</title>
      <h1>{words.notFoundTitle}</h1>
      <p>{words.notFoundText}</p>
      <p>
        <a href={homeOf(locale)}>{words.goHome}</a>
      </p>
    </article>
  );
}

export function ErrorPage({ error }: ErrorComponentProps) {
  const words = wordsOf(useLocale());
  return (
    <article className="status-page">
      <title>{words.errorTitle}</title>
      <h1>{words.errorTitle}</h1>
      <p>{words.errorText}</p>
      {/* The details name the CMS host, so they are shown in development only. */}
      {import.meta.env.DEV && error instanceof Error && <pre>{error.message}</pre>}
    </article>
  );
}
