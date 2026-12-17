import { presetOf } from "@aronia-cms/client";
import { Image, useEditable } from "@aronia-cms/tanstack-start";
import { schema } from "../aronia.gen";
import type { PostCard } from "../server/posts";
import { EntryLink } from "./EntryLink";
import { PostDate } from "./PostDate";

/** Posts as cards: in the newest-first lists, under "Read next" and on the search page. `lead` shows the first one larger. */
export function PostList({ posts, lead = false }: { posts: readonly PostCard[]; lead?: boolean }) {
  return (
    <div className="wrap posts">
      {posts.map((post, index) => (
        <Card key={post.id} post={post} lead={lead && index === 0} />
      ))}
    </div>
  );
}

function Card({ post, lead }: { post: PostCard; lead: boolean }) {
  const { heading, summary, hero, publishedOn, category } = post.fields;
  const editable = useEditable();
  return (
    <article className={lead ? "post lead" : "post"}>
      {hero === null ? (
        <p className="no-image" {...editable(post, "summary")}>
          {summary}
        </p>
      ) : (
        // Decorative here: the heading beside it is the link, and says what the post is.
        <Image
          asset={hero}
          preset={presetOf(schema, "photo")}
          sizes={lead ? "(min-width: 72rem) 41rem, (min-width: 40rem) 60vw, 100vw" : "(min-width: 72rem) 22rem, (min-width: 40rem) 45vw, 100vw"}
          alt=""
          priority={lead}
        />
      )}
      <div>
        <p className="meta">
          <EntryLink to={category} /> · <PostDate value={publishedOn} locale={post.locale} />
        </p>
        <h2 {...editable(post, "heading")}>
          <EntryLink to={post}>{heading}</EntryLink>
        </h2>
        {hero !== null && (
          <p className="muted" {...editable(post, "summary")}>
            {summary}
          </p>
        )}
      </div>
    </article>
  );
}
