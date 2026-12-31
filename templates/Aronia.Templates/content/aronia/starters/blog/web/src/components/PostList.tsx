import { Image, useEditable } from "@aronia-cms/tanstack-start";
import { useLocale } from "../locale";
import { presets } from "../presets";
import type { PostCard } from "../server/posts";
import { EntryLink } from "./EntryLink";
import { PostDate } from "./PostDate";

interface Props {
  posts: readonly PostCard[];
  /** Whether the first post is shown larger. */
  lead?: boolean;
  /** Gets the id of a post whose link is opened. */
  onOpen?: (id: string) => void;
}

/** Posts as cards: in the newest-first lists, under "Read next" and on the search page. */
export function PostList({ posts, lead = false, onOpen }: Props) {
  const locale = useLocale();
  return (
    <div className="wrap posts">
      {posts.map((post, index) => (
        <Card key={post.id} post={post} lead={lead && index === 0} onOpen={onOpen} locale={locale} />
      ))}
    </div>
  );
}

function Card({ post, lead, onOpen, locale }: { post: PostCard; lead: boolean; onOpen: Props["onOpen"]; locale: string }) {
  const { heading, summary, hero, publishedOn, category } = post.fields;
  const editable = useEditable();
  return (
    <article className={lead ? "post lead" : "post"}>
      {hero == null ? (
        <p className="no-image" {...editable(post, "summary")}>
          {summary}
        </p>
      ) : (
        // Decorative here: the heading beside it is the link, and says what the post is.
        <Image
          asset={hero}
          preset={presets.photo}
          sizes={lead ? "(min-width: 72rem) 41rem, (min-width: 40rem) 60vw, 100vw" : "(min-width: 72rem) 22rem, (min-width: 40rem) 45vw, 100vw"}
          alt=""
          priority={lead}
        />
      )}
      <div>
        <p className="meta">
          <EntryLink to={category} /> · <PostDate value={publishedOn} locale={locale} />
        </p>
        <h2 {...editable(post, "heading")}>
          <EntryLink to={post} onClick={() => onOpen?.(post.id)}>
            {heading}
          </EntryLink>
        </h2>
        {hero != null && (
          <p className="muted" {...editable(post, "summary")}>
            {summary}
          </p>
        )}
      </div>
    </article>
  );
}
