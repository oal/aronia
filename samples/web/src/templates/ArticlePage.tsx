import { createContext, useContext } from "react";
import { presetOf } from "@aronia-cms/client";
import { toPlainText } from "@aronia-cms/richtext";
import { Image, RichText, stegaClean, useEditable, type RichTextComponentProps, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import { schema, type Article, type Quote, type Schema } from "../aronia.gen";
import { Sections } from "../components/Sections";
import { AuthorCard, type ArticleDetailsResult } from "../graphql/article";
import { readFragment } from "../graphql";

/** The article's author and tags, read through GraphQL by the route (null while it has none). */
export const ArticleDetailsContext = createContext<ArticleDetailsResult | null>(null);

const dateFormat = new Intl.DateTimeFormat("en-GB", { dateStyle: "long", timeZone: "UTC" });

/** Formats a `YYYY-MM-DD` date for display. */
export function formatDate(date: Article["fields"]["publishedOn"]): string {
  return dateFormat.format(new Date(`${date}T00:00:00Z`));
}

/** A pull quote embedded in the body: the rich-text field's component registry renders it with its typed fields. */
function PullQuote({ fields }: RichTextComponentProps<Quote>) {
  return (
    <blockquote className="pull-quote">
      <p>{fields.text}</p>
      {fields.attribution !== null && <footer>{fields.attribution}</footer>}
    </blockquote>
  );
}

export function ArticlePage({ entry, page }: TemplateProps<Schema, "article">) {
  const { heading, summary, publishedOn, kind, body, author, hero, tags, sections } = entry.fields;
  const editable = useEditable();
  // From GraphQL: the author whole (the resolve's stub has only its title) and each tag's label.
  const details = useContext(ArticleDetailsContext)?.entry;
  const graphqlAuthor = details?.__typename === "Article" && details.author ? readFragment(AuthorCard, details.author) : null;
  const graphqlTags = details?.__typename === "Article" ? details.tags : null;
  return (
    <article>
      {page.breadcrumbs.length > 0 && (
        <nav className="breadcrumbs" aria-label="Breadcrumbs">
          <ol>
            {page.breadcrumbs.map((crumb) => (
              <li key={crumb.id}>{crumb.sys.url ? <a href={crumb.sys.url}>{crumb.sys.title}</a> : crumb.sys.title}</li>
            ))}
          </ol>
        </nav>
      )}
      <p className={`kind kind-${kind}`}>{kind}</p>
      <h1 {...editable(entry, "heading")}>{heading}</h1>
      {summary !== null && <p className="summary" {...editable(entry, "summary")}>{summary}</p>}
      {/* The card preset, scaled through the width buckets: unsigned URLs, never larger than the file. */}
      <Image asset={hero} preset={presetOf(schema, "card")} sizes="(min-width: 42rem) 40rem, 100vw" className="hero-image" priority />
      <p className="byline">
        <time dateTime={publishedOn}>{formatDate(publishedOn)}</time>
        {/* The author is a reference stub: its title is enough for a byline. */}
        {author !== null && <span className="author"> by {author.sys.title}</span>}
      </p>
      <div className="body" {...editable(entry, "body")}>
        <RichText value={body} components={{ quote: PullQuote }} />
      </div>
      <Sections entry={entry} sections={sections} />
      {graphqlAuthor !== null && (
        <aside className="author-card">
          <h2>About {graphqlAuthor.name}</h2>
          {graphqlAuthor.bio !== null && <p>{graphqlAuthor.bio}</p>}
        </aside>
      )}
      {(graphqlTags ?? tags).length > 0 && (
        <ul className="tags">
          {graphqlTags !== null
            ? graphqlTags.map((tag) => <li key={tag.id}>{tag.label}</li>)
            : tags.map((tag) => <li key={tag.id}>{tag.sys.title}</li>)}
        </ul>
      )}
    </article>
  );
}

/**
 * The description: the summary, or the start of the body. In the admin's preview the text carries stega marks
 * (docs/spec/07-frontend.md#stega), so the body is cleaned before it is cut to a length.
 */
ArticlePage.head = (entry: Article): TemplateHead => {
  const { seo, summary, body } = entry.fields;
  const description = seo.description ?? summary ?? (stegaClean(toPlainText(body)).slice(0, 160) || null);
  return seo.title !== null ? { title: seo.title, description } : { description };
};
