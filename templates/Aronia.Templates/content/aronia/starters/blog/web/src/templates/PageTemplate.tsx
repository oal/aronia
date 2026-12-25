import { FieldHint, RichText, useEditable, usePreview, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Page, Schema } from "../aronia.gen";

/** A page of text, such as About. */
export function PageTemplate({ entry }: TemplateProps<Schema, "page">) {
  const { heading, summary, body } = entry.fields;
  const editable = useEditable();
  const preview = usePreview() !== null;
  return (
    <article>
      <header className="text intro">
        <h1 {...editable(entry, "heading")}>{heading}<FieldHint of={entry} field="heading" /></h1>
        {(summary !== null || preview) && <p {...editable(entry, "summary")}>{summary}<FieldHint of={entry} field="summary" /></p>}
      </header>
      <RichText value={body} className="text body" />
      <FieldHint of={entry} field="body" />
    </article>
  );
}

PageTemplate.head = (entry: Page): TemplateHead => ({ description: entry.fields.summary });
