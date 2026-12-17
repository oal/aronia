import { RichText, type ComponentViewProps } from "@aronia-cms/tanstack-start";
import type { Box } from "../aronia.gen";

/** The model's Box, where a post's text has one. In preview, `edit` makes its title open in the post when it is clicked. */
export function BoxView({ fields, componentKey, edit }: ComponentViewProps<Box>) {
  return (
    <aside className="box" aria-labelledby={`box-${componentKey}`}>
      <h2 id={`box-${componentKey}`} {...edit("title")}>
        {fields.title}
      </h2>
      <RichText value={fields.text} />
    </aside>
  );
}
