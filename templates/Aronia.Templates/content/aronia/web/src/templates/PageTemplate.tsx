import { RichText, useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Page, Schema } from "../aronia.gen";

/**
 * A page in the site's tree. In preview, its fields carry visual-editing attributes; in the admin's preview pane its
 * text also carries invisible stega marks, so clean a value (`stegaClean`) before comparing it, cutting it or using it
 * as a key.
 */
export function PageTemplate({ entry }: TemplateProps<Schema, "page">) {
  const { heading, summary, body } = entry.fields;
  const editable = useEditable();
  return (
    <article>
      <h1 {...editable(entry, "heading")}>{heading}</h1>
      {summary !== null && (
        <p className="summary" {...editable(entry, "summary")}>
          {summary}
        </p>
      )}
      <RichText value={body} className="body" />
    </article>
  );
}

PageTemplate.head = (entry: Page): TemplateHead => ({ description: entry.fields.summary });
