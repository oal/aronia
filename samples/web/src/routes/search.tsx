import { countSearches } from "@aronia-cms/client/statistics";
import { AroniaPreview } from "@aronia-cms/tanstack-start";
import { createFileRoute } from "@tanstack/react-router";
import { useEffect, useState } from "react";
import { maxQueryLength, searchPages } from "../server/search";

/**
 * Search, at /search?q=, on both sites: a page of the front end's own rather than an entry, kept out of search engines.
 * Its address has no locale prefix, so it is in the default locale, as every other such address.
 */
export const Route = createFileRoute("/search")({
  // The router reads ?q=2027 as a number: kept as one, so that the address stays as it was asked for.
  validateSearch: ({ q }: Record<string, unknown>): { q?: string | number } => (typeof q === "string" || typeof q === "number" ? { q } : {}),
  loaderDeps: ({ search }) => ({ q: String(search.q ?? "").trim() }),
  loader: ({ deps }) => searchPages({ data: deps.q }),
  head: () => ({ meta: [{ title: "Search" }, { name: "robots", content: "noindex" }] }),
  component: SearchPage,
});

function SearchPage() {
  const { q } = Route.useLoaderDeps();
  const { pages, more, preview } = Route.useLoaderData();
  // What people search for, how much they find and what they open (docs/spec/07-frontend.md#statistics).
  const [searches] = useState(() => countSearches());
  const count = preview === null ? pages?.length : undefined;
  useEffect(() => {
    if (count !== undefined) searches.results({ term: q, locale: "en", results: count, settled: true });
  }, [searches, q, count]);
  return (
    <AroniaPreview session={preview}>
      <div className="search-page">
        <header className="page-header">
          <h1>Search</h1>
          {/* A plain form: it works before, and without, JavaScript. The key empties the field when the address loses its q. */}
          <form className="search-form" action="/search" role="search">
            <input key={q} type="search" name="q" defaultValue={q} maxLength={maxQueryLength} aria-label="Search the site" />
            <button className="button">Search</button>
          </form>
          {pages !== null && <p role="status">{more ? `The ${pages.length} best matches.` : found(pages.length)}</p>}
        </header>
        {pages !== null && pages.length > 0 && (
          <ul className="search-results">
            {pages.map((page) => (
              <li key={page.id}>
                <a href={page.url} onClick={() => searches.clicked(page.id)}>
                  {page.title}
                </a>
              </li>
            ))}
          </ul>
        )}
      </div>
    </AroniaPreview>
  );
}

function found(count: number): string {
  if (count === 0) return "Nothing matches that. Try another word.";
  return count === 1 ? "1 page found." : `${count} pages found.`;
}
