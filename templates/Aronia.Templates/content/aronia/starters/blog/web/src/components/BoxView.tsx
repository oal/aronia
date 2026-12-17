import { editableRef } from "@aronia-cms/preview";
import { RichText, usePreview, type RichTextComponentProps } from "@aronia-cms/tanstack-start";
import type { Box, Post } from "../aronia.gen";

/** The model's Box, where a post's text has one. `post` is what its title is part of, for a click in the preview to open it. */
export function BoxView({ fields, node, post }: RichTextComponentProps<Box> & { post: Post }) {
  const { key } = node.attrs;
  const title = editableRef(post.id, post.locale, `body[k:${key}].title`);
  return (
    <aside className="box" aria-labelledby={`box-${key}`}>
      <h2 id={`box-${key}`} {...(usePreview() ? { "data-aronia": title } : {})}>
        {fields.title}
      </h2>
      <RichText value={fields.text} />
    </aside>
  );
}
