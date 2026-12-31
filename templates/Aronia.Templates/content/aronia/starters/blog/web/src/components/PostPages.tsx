import { Link, useLoaderData } from "@tanstack/react-router";
import { pageLinks } from "../paging";
import { PostList } from "./PostList";

/**
 * The page's posts, newest first, a page at a time: ?page= is the page number, absent for page 1. A value that isn't a
 * positive number without leading zeros, or a page past the end, is the site's 404 page (server/page.ts).
 */
export function PostPages() {
  const { items, page, pages, lead } = useLoaderData({ from: "/$" }).beside.posts;
  if (items.length === 0) return <p className="wrap muted empty">Nothing here yet.</p>;
  return (
    <>
      <PostList posts={items} lead={lead} />
      {pages > 1 && (
        <nav className="wrap pager" aria-label="Pages">
          {page > 1 && (
            <Link className="prev" rel="prev" from="/$" to="." search={page === 2 ? {} : { page: String(page - 1) }} activeOptions={{ exact: true }}>
              Previous
            </Link>
          )}
          <ol>
            {pageLinks(page, pages).map((link, index) =>
              link === null ? (
                <li key={`gap-${index}`}>…</li>
              ) : link === page ? (
                <li key={link}>
                  <span aria-current="page">{link}</span>
                </li>
              ) : (
                <li key={link}>
                  <Link from="/$" to="." search={link === 1 ? {} : { page: String(link) }} activeOptions={{ exact: true }}>
                    {link}
                  </Link>
                </li>
              ),
            )}
          </ol>
          {page < pages && (
            <Link className="next" rel="next" from="/$" to="." search={{ page: String(page + 1) }} activeOptions={{ exact: true }}>
              Next
            </Link>
          )}
        </nav>
      )}
    </>
  );
}
