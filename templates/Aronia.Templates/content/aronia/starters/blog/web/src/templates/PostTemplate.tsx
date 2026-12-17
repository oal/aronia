import { useLoaderData } from "@tanstack/react-router";
import { presetOf, type JsonLdContext, type JsonLdInput } from "@aronia-cms/client";
import { toPlainText } from "@aronia-cms/richtext";
import { Image, RichText, stegaClean, useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import { schema, type Post, type Schema } from "../aronia.gen";
import { BoxView } from "../components/BoxView";
import { EntryLink } from "../components/EntryLink";
import { PostDate } from "../components/PostDate";
import { PostList } from "../components/PostList";

/** A post. Every reference in it has its title and URL; `beside` has the rest of what the page shows. */
export function PostTemplate({ entry }: TemplateProps<Schema, "post">) {
  const { heading, summary, hero, body, publishedOn, category, tags, author } = entry.fields;
  const { site, beside } = useLoaderData({ from: "/$" });
  const editable = useEditable();
  return (
    <>
      <ShareTags post={entry} origin={site?.origin ?? null} />
      <article>
        <header className="text intro">
          <p className="meta">
            <EntryLink to={category} /> · <PostDate value={publishedOn} locale={entry.locale} />
            {author !== null && <> · {author.sys.title}</>} · {minutes(entry)} min read
          </p>
          <h1 {...editable(entry, "heading")}>{heading}</h1>
          <p {...editable(entry, "summary")}>{summary}</p>
        </header>
        {hero !== null && (
          <figure className="wrap hero" {...editable(entry, "hero")}>
            <Image asset={hero} preset={presetOf(schema, "photo")} sizes="(min-width: 60rem) 57.5rem, 100vw" priority />
            {beside.credit !== null && <figcaption>Photo: {beside.credit}</figcaption>}
          </figure>
        )}
        <RichText value={body} className="text body" components={{ box: (box) => <BoxView {...box} post={entry} /> }} />
        <footer className="text">
          {tags.length > 0 && (
            <p className="row tags">
              Tagged
              {tags.map((tag) => (
                <EntryLink key={tag.id} to={tag} />
              ))}
            </p>
          )}
          {beside.bio !== null && <p className="author">{beside.bio}</p>}
        </footer>
      </article>
      {beside.readNext.length > 0 && (
        <section>
          <h2 className="wrap next-title">Read next</h2>
          <PostList posts={beside.readNext} />
        </section>
      )}
    </>
  );
}

/** At 220 words a minute, rounded up. */
function minutes(post: Post): number {
  // In preview, text can have invisible marks in it (docs/spec/07-frontend.md#stega): clean it before counting or comparing.
  const words = stegaClean(toPlainText(post.fields.body)).split(/\s+/).filter(Boolean);
  return 1 + Math.floor(words.length / 220);
}

/** What a link to the post looks like where it is shared. React puts these in the head. */
function ShareTags({ post, origin }: { post: Post; origin: string | null }) {
  const { heading, summary, hero } = stegaClean(post.fields);
  return (
    <>
      <meta property="og:type" content="article" />
      <meta property="og:title" content={heading} />
      <meta property="og:description" content={summary} />
      {hero?.url && origin && <meta property="og:image" content={new URL(hero.url, origin).href} />}
    </>
  );
}

PostTemplate.head = (entry: Post): TemplateHead => ({ description: entry.fields.summary });

/** What the page is about, for search engines: only what it shows. Empty values are left out. */
PostTemplate.jsonLd = (entry: Post, { absolute }: JsonLdContext): JsonLdInput => {
  const { heading, summary, hero, publishedOn, category, tags, author } = entry.fields;
  return {
    "@type": "BlogPosting",
    headline: heading,
    description: summary,
    datePublished: publishedOn,
    dateModified: entry.sys.publishedAt,
    author: { "@type": "Person", name: author?.sys.title },
    image: absolute(hero?.url),
    articleSection: category?.sys.title,
    keywords: tags.map((tag) => tag.sys.title),
  };
};
