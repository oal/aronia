import { Link, useLoaderData } from "@tanstack/react-router";
import { PostList } from "./PostList";

/**
 * The page's posts, newest first, a page at a time: ?after= holds the cursor of the page before. Cursors stay right while posts
 * are published; one that isn't valid is the site's 404 page. `lead` shows the newest one larger, on the first page.
 */
export function PostPages({ lead = false }: { lead?: boolean }) {
  const { items, next, first } = useLoaderData({ from: "/$" }).beside.posts;
  if (items.length === 0) return <p className="wrap muted empty">Nothing here yet.</p>;
  return (
    <>
      <PostList posts={items} lead={lead && first} />
      {(!first || next !== null) && (
        <nav className="wrap row pager" aria-label="Pages">
          {!first && (
            <Link from="/$" to="." search={{}} activeOptions={{ exact: true }}>
              Newest posts
            </Link>
          )}
          {next !== null && (
            <Link className="next" from="/$" to="." search={{ after: next }}>
              Older posts
            </Link>
          )}
        </nav>
      )}
    </>
  );
}
