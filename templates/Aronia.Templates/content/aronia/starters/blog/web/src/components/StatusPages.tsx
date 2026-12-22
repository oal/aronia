import { AroniaStatistics } from "@aronia-cms/tanstack-start";
import type { ErrorComponentProps } from "@tanstack/react-router";

/** A path nothing is published at (404). */
export function NotFoundPage() {
  return (
    <article className="text intro">
      {/* React moves <title> and <meta> into the head. */}
      <title>Page not found</title>
      <meta name="robots" content="noindex" />
      <h1>Page not found</h1>
      <p>
        Nothing is published at this address. Try the <a href="/">newest posts</a> or a <a href="/search">search</a>.
      </p>
      <AroniaStatistics missing />
    </article>
  );
}

export function ErrorPage({ error }: ErrorComponentProps) {
  return (
    <article className="text intro">
      <title>Something went wrong</title>
      <meta name="robots" content="noindex" />
      <h1>Something went wrong</h1>
      <p>The page couldn't be loaded. Please try again later.</p>
      {/* The details name the CMS host, so they are shown in development only. */}
      {import.meta.env.DEV && error instanceof Error && <pre>{error.message}</pre>}
    </article>
  );
}
