import { useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { Schema, Tag } from "../aronia.gen";
import { PostPages } from "../components/PostPages";
import { useLocale } from "../locale";
import { wordsOf } from "../words";

/** A tag and its posts. */
export function TagTemplate({ entry }: TemplateProps<Schema, "tag">) {
  const editable = useEditable();
  const words = wordsOf(useLocale());
  return (
    <>
      <header className="wrap intro">
        <p className="meta">{words.tagged}</p>
        <h1 {...editable(entry, "label")}>{entry.fields.label}</h1>
      </header>
      <PostPages />
    </>
  );
}

TagTemplate.head = (entry: Tag): TemplateHead => ({ description: wordsOf(entry.sys.requestedLocale).postsTagged(entry.fields.label) });
