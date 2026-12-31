import { Link } from "@tanstack/react-router";
import { useLocale } from "../locale";
import type { CountedTag } from "../server/posts";
import { wordsOf } from "../words";

/** The tags in use: the bigger the word, the more posts it has. */
export function TagCloud({ tags }: { tags: readonly CountedTag[] }) {
  const words = wordsOf(useLocale());
  if (tags.length === 0) return null;
  return (
    <section className="wrap tag-cloud">
      <h2>{words.tags}</h2>
      <ul className="row cloud">
        {tags.map(({ tag, count }) => (
          <li key={tag.id}>
            <Link className={`s${Math.min(count, 4)}`} to={tag.sys.url ?? "/"} title={words.tagCount(count)}>
              {tag.sys.title}
            </Link>
          </li>
        ))}
      </ul>
    </section>
  );
}
