import { useLoaderData } from "@tanstack/react-router";
import { useEditable, type TemplateHead, type TemplateProps } from "@aronia-cms/tanstack-start";
import type { FrontPage, Schema } from "../aronia.gen";
import { PostPages } from "../components/PostPages";
import { TagCloud } from "../components/TagCloud";

/** The front page. `editable(…)` is what a click in the admin's preview pane opens. */
export function FrontPageTemplate({ entry }: TemplateProps<Schema, "frontPage">) {
  const { name, heading, intro } = entry.fields;
  const data = useLoaderData({ from: "/$" });
  const editable = useEditable();
  if (data.kind !== "page") return null;
  const { tags } = data.beside;
  return (
    <>
      <header className="wrap intro">
        <h1 {...editable(entry, "heading")}>{heading ?? name}</h1>
        {intro !== null && <p {...editable(entry, "intro")}>{intro}</p>}
      </header>
      <PostPages />
      <TagCloud tags={tags} />
    </>
  );
}

FrontPageTemplate.head = (entry: FrontPage): TemplateHead => ({ description: entry.fields.intro });
