import { AroniaStatistics } from "@aronia-cms/tanstack-start";
import type { ErrorComponentProps } from "@tanstack/react-router";

export function NotFoundPage() {
  return (
    <article>
      {/* React hoists <title> into the head. */}
      <title>Page not found</title>
      <h1>Page not found</h1>
      <p>Nothing is published at this address.</p>
      <p>
        <a href="/">Go to the front page</a>
      </p>
      <AroniaStatistics missing />
    </article>
  );
}

export function ErrorPage({ error }: ErrorComponentProps) {
  return (
    <article>
      <title>Something went wrong</title>
      <h1>Something went wrong</h1>
      <p>The page couldn't be loaded. Please try again later.</p>
      {/* The details name the CMS host, so they are shown in development only. */}
      {import.meta.env.DEV && error instanceof Error && <pre>{error.message}</pre>}
    </article>
  );
}
