import { useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Schema, Tag } from "../aronia.gen";
import { PostPages } from "../components/PostPages";

/** A tag and its posts. */
export function TagTemplate({ entry }: TemplateProps<Schema, "tag">) {
  const editable = useEditable();
  return (
    <>
      <header className="wrap intro">
        <p className="meta">Tagged</p>
        <h1 {...editable(entry, "label")}>{entry.fields.label}</h1>
      </header>
      <PostPages />
    </>
  );
}

TagTemplate.head = (entry: Tag): TemplateHead => ({ description: `Posts tagged ${entry.fields.label}.` });
