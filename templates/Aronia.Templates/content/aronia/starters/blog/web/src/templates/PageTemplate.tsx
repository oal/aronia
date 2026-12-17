import { RichText, useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Page, Schema } from "../aronia.gen";

/** A page of text, such as About. */
export function PageTemplate({ entry }: TemplateProps<Schema, "page">) {
  const { heading, summary, body } = entry.fields;
  const editable = useEditable();
  return (
    <article>
      <header className="text intro">
        <h1 {...editable(entry, "heading")}>{heading}</h1>
        {summary !== null && <p {...editable(entry, "summary")}>{summary}</p>}
      </header>
      <RichText value={body} className="text body" />
    </article>
  );
}

PageTemplate.head = (entry: Page): TemplateHead => ({ description: entry.fields.summary });
