import { useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Category, Schema } from "../aronia.gen";
import { PostPages } from "../components/PostPages";

/** A category and its posts. */
export function CategoryTemplate({ entry }: TemplateProps<Schema, "category">) {
  const { heading, intro } = entry.fields;
  const editable = useEditable();
  return (
    <>
      <header className="wrap intro">
        <h1 {...editable(entry, "heading")}>{heading}</h1>
        {intro !== null && <p {...editable(entry, "intro")}>{intro}</p>}
      </header>
      <PostPages />
    </>
  );
}

CategoryTemplate.head = (entry: Category): TemplateHead => ({ description: entry.fields.intro });
