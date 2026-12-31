import { useLoaderData } from "@tanstack/react-router";
import { shareImageOf, type JsonLdContext, type JsonLdInput } from "@aronia-cms/client";
import { toPlainText } from "@aronia-cms/richtext";
import { FieldHint, Image, RichText, stegaClean, useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Post, Schema } from "../aronia.gen";
import { BoxView } from "../components/BoxView";
import { EntryLink } from "../components/EntryLink";
import { PostDate } from "../components/PostDate";
import { PostList } from "../components/PostList";
import { useLocale } from "../locale";
import { presets } from "../presets";
import { wordsOf } from "../words";

/** A post. Every reference in it has its title and URL; `beside` has the rest of what the page shows. */
export function PostTemplate({ entry }: TemplateProps<Schema, "post">) {
  const { heading, summary, hero, body, publishedOn, category, tags, author } = entry.fields;
  const data = useLoaderData({ from: "/$" });
  const editable = useEditable();
  const locale = useLocale();
  const words = wordsOf(locale);
  if (data.kind !== "page") return null;
  const { beside } = data;
  return (
    <>
      <ShareTags post={entry} />
      <article>
        <header className="text intro">
          <p className="meta">
            <EntryLink to={category} /> · <PostDate value={publishedOn} locale={locale} />
            {author != null && <> · {author.sys.title}</>} · {words.minutes(minutes(entry))}
          </p>
          <h1 {...editable(entry, "heading")}>{heading}<FieldHint of={entry} field="heading" /></h1>
          <p {...editable(entry, "summary")}>{summary}<FieldHint of={entry} field="summary" /></p>
        </header>
        {hero != null && (
          <figure className="wrap hero" {...editable(entry, "hero")}>
            <Image asset={hero} preset={presets.photo} sizes="(min-width: 60rem) 57.5rem, 100vw" priority />
            {beside.credit !== null && <figcaption>{words.photoCredit(beside.credit)}</figcaption>}
          </figure>
        )}
        <RichText value={body} of={entry} field="body" className="text body" components={{ box: BoxView }} />
        <FieldHint of={entry} field="body" />
        <footer className="text">
          {tags.length > 0 && (
            <p className="row tags">
              {words.tagged}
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
          <h2 className="wrap next-title">{words.readNext}</h2>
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

/** What a link to the post looks like where it is shared (its image comes from the head). React puts these in the head. */
function ShareTags({ post }: { post: Post }) {
  const { heading, summary } = stegaClean(post.fields);
  return (
    <>
      <meta property="og:type" content="article" />
      <meta property="og:title" content={heading} />
      <meta property="og:description" content={summary} />
    </>
  );
}

PostTemplate.head = (entry: Post): TemplateHead => ({ description: entry.fields.summary, image: shareImageOf(entry.fields.hero, presets.photo) });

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
