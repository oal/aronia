import { FieldHint, RichText, useEditable, usePreview, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { DocPage as DocPageEntry, Schema } from "../aronia.gen";
import { Breadcrumbs } from "../components/Breadcrumbs";
import { wordsOf } from "../i18n";

/**
 * A guide in the help centre (the docs site). Its author and tags are shared entries, the same the journal's articles
 * name: the resolve's reference stubs carry their titles, which is all a byline and a tag list need.
 */
export function DocPage({ entry, page }: TemplateProps<Schema, "docPage">) {
  const { heading, summary, body, author, tags } = entry.fields;
  const editable = useEditable();
  const preview = usePreview() !== null;
  const words = wordsOf(entry.locale);
  return (
    <article className="text-page">
      <header className="page-header">
        <Breadcrumbs crumbs={page.breadcrumbs} locale={entry.locale} />
        <h1 {...editable(entry, "heading")}>{heading}<FieldHint of={entry} field="heading" /></h1>
        {(summary !== null || preview) && (
          <p className="summary" {...editable(entry, "summary")}>{summary}<FieldHint of={entry} field="summary" /></p>
        )}
        {author && (
          <p className="byline">
            <span className="author">{`${words.by} ${author.sys.title ?? ""}`}</span>
          </p>
        )}
      </header>
      <div className="body prose" {...editable(entry, "body")}>
        <RichText value={body} />
        <FieldHint of={entry} field="body" />
      </div>
      {(tags ?? []).length > 0 && (
        <footer className="article-footer">
          <ul className="tags" aria-label={words.tags}>
            {(tags ?? []).map((tag) => (
              <li key={tag.id}>{tag.sys.title}</li>
            ))}
          </ul>
        </footer>
      )}
    </article>
  );
}

DocPage.head = (entry: DocPageEntry): TemplateHead => ({ description: entry.fields.summary });
