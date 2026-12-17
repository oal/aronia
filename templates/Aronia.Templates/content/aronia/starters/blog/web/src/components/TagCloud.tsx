import { Link } from "@tanstack/react-router";
import type { CountedTag } from "../server/posts";

/** The tags in use: the bigger the word, the more posts it has. */
export function TagCloud({ tags }: { tags: readonly CountedTag[] }) {
  if (tags.length === 0) return null;
  return (
    <section className="wrap tag-cloud">
      <h2>Tags</h2>
      <ul className="row cloud">
        {tags.map(({ tag, count }) => (
          <li key={tag.id}>
            <Link className={`s${Math.min(count, 4)}`} to={tag.sys.url ?? "/"} title={count === 1 ? "1 post" : `${count} posts`}>
              {tag.fields.label}
            </Link>
          </li>
        ))}
      </ul>
    </section>
  );
}
