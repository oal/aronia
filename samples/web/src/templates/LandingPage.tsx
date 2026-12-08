import { RichText, useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { LandingPage as LandingPageEntry, Schema } from "../aronia.gen";

/** A page in the site's tree: the front page, and pages under it. */
export function LandingPage({ entry }: TemplateProps<Schema, "landingPage">) {
  const { heading, summary, body } = entry.fields;
  const editable = useEditable();
  return (
    <article>
      <h1 {...editable(entry, "heading")}>{heading}</h1>
      {summary !== null && <p className="summary" {...editable(entry, "summary")}>{summary}</p>}
      <div className="body" {...editable(entry, "body")}>
        <RichText value={body} />
      </div>
    </article>
  );
}

LandingPage.head = (entry: LandingPageEntry): TemplateHead => ({ description: entry.fields.summary });
