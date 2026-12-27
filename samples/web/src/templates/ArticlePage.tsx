import { createContext, useContext } from "react";
import type { JsonLdContext, JsonLdInput } from "@aronia-cms/client";
import { toPlainText } from "@aronia-cms/richtext";
import { ComponentItem, FieldHint, Image, RichText, stegaClean, useEditable, usePreview, type ComponentViewProps, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Article, Quote, Schema } from "../aronia.gen";
import { Breadcrumbs } from "../components/Breadcrumbs";
import { FactBox } from "../components/FactBox";
import { PageLocale } from "../components/locale";
import { Sections } from "../components/Sections";
import { AuthorCard, type ArticleDetailsResult } from "../graphql/article";
import { readFragment } from "../graphql";
import { formatDate, wordsOf } from "../i18n";
import { presets } from "../presets";

/** The article's author and tags, read through GraphQL by the route (null while it has none). */
export const ArticleDetailsContext = createContext<ArticleDetailsResult | null>(null);

export { formatDate };

/** A pull quote embedded in the body: the rich text renders it with its typed fields. */
function PullQuote({ fields, edit }: ComponentViewProps<Quote>) {
  return (
    <blockquote className="pull-quote">
      <p {...edit("text")}>{fields.text}</p>
      {fields.attribution !== null && <footer {...edit("attribution")}>{fields.attribution}</footer>}
    </blockquote>
  );
}

export function ArticlePage({ entry, page }: TemplateProps<Schema, "article">) {
  const { heading, summary, publishedOn, kind, body, author, hero, tags, factBox } = entry.fields;
  const editable = useEditable();
  const preview = usePreview() !== null;
  const words = wordsOf(entry.locale);
  const shownKind = kind ?? "story";
  // From GraphQL: the author whole (the resolve's stub has only its title) and each tag's label.
  const details = useContext(ArticleDetailsContext)?.entry;
  const graphqlAuthor = details?.__typename === "Article" && details.author ? readFragment(AuthorCard, details.author) : null;
  const graphqlTags = details?.__typename === "Article" ? details.tags : null;
  return (
    <article className="article">
      <header className="article-header">
        <Breadcrumbs crumbs={page.breadcrumbs} locale={entry.locale} />
        <p className={`eyebrow kind kind-${shownKind}`}>{words.kinds[shownKind]}</p>
        <h1 {...editable(entry, "heading")}>{heading}<FieldHint of={entry} field="heading" /></h1>
        {(summary !== null || preview) && (
          <p className="summary" {...editable(entry, "summary")}>{summary}<FieldHint of={entry} field="summary" /></p>
        )}
        <p className="byline">
          {/* The author is a reference stub: its title is enough for a byline. */}
          {author && <span className="author">{`${words.by} ${author.sys.title ?? ""}`}</span>}
          {publishedOn && <time dateTime={publishedOn}>{formatDate(publishedOn, entry.locale)}</time>}
        </p>
      </header>
      {hero !== null && (
        <figure className="lead-image" {...editable(entry, "hero")}>
          {/* The card preset, scaled through the width buckets: unsigned URLs, never larger than the file. */}
          <Image asset={hero} preset={presets.card} sizes="(min-width: 72rem) 70rem, 100vw" className="hero-image" priority />
        </figure>
      )}
      <div className={factBox !== null ? "article-layout has-aside" : "article-layout"}>
        <div className="body prose" {...editable(entry, "body")}>
          <RichText value={body} of={entry} field="body" components={{ quote: PullQuote }} />
          <FieldHint of={entry} field="body" />
        </div>
        <PageLocale value={entry.locale}>
          <ComponentItem value={factBox} of={entry} field="factBox" components={{ factBox: FactBox }} />
        </PageLocale>
      </div>
      <Sections entry={entry} />
      <footer className="article-footer">
        {(graphqlTags ?? tags ?? []).length > 0 && (
          <ul className="tags" aria-label={words.tags}>
            {graphqlTags !== null
              ? graphqlTags.map((tag) => <li key={tag.id}>{tag.label}</li>)
              : (tags ?? []).map((tag) => <li key={tag.id}>{tag.sys.title}</li>)}
          </ul>
        )}
        {graphqlAuthor !== null && (
          <aside className="author-card">
            <h2>{`${words.aboutAuthor} ${graphqlAuthor.name}`}</h2>
            {graphqlAuthor.bio !== null && <p>{graphqlAuthor.bio}</p>}
          </aside>
        )}
      </footer>
    </article>
  );
}

/**
 * The description: the SEO description, the summary, or the start of the body. In the admin's preview the text
 * carries stega marks (docs/spec/07-frontend.md#stega), so the body is cleaned before it is cut to a length.
 */
ArticlePage.head = (entry: Article): TemplateHead => {
  const { seo, summary, body } = entry.fields;
  const description = seo.description ?? summary ?? (body ? stegaClean(toPlainText(body)).slice(0, 160) || null : null);
  return seo.title !== null ? { title: seo.title, description } : { description };
};

/**
 * What the page is about, for search engines (docs/spec/07-frontend.md#structured-data): only what the page shows.
 * Empty values are left out, so an article without an author or a lead image needs no conditions.
 */
ArticlePage.jsonLd = (entry: Article, { absolute }: JsonLdContext): JsonLdInput => {
  const { heading, summary, publishedOn, author, hero, tags } = entry.fields;
  return {
    "@type": "Article",
    headline: heading,
    description: summary,
    ...(publishedOn ? { datePublished: publishedOn } : {}),
    dateModified: entry.sys.publishedAt,
    author: { "@type": "Person", name: author?.sys.title },
    image: absolute(hero?.url),
    keywords: (tags ?? []).map((tag) => tag.sys.title),
    inLanguage: entry.locale,
  };
};
