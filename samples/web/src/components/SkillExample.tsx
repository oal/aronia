// Example: made-up types; yours come from ../aronia.gen.
import type { AroniaClient } from "@aronia-cms/client";
import { ComponentList, useEditable, usePage, type ComponentViewProps, type ComponentViews } from "@aronia-cms/react";
import type { Article, Hero, Locale, Quote, Schema } from "../aronia.gen";
const views: ComponentViews<Hero | Quote> = { hero: HeroView, quote: null };
function HeroView({ fields, edit }: ComponentViewProps<Hero>) {
  const page = usePage(); // the resolved page, or null
  return <h2 {...edit("headline")} data-page={page?.entry.id}>{fields.headline}</h2>;
}
export function ArticleTemplate({ entry }: { entry: Article }) {
  const editable = useEditable();
  return <><h1 {...editable(entry, "heading")}>{entry.fields.heading}</h1><ComponentList items={entry.fields.sections} of={entry} field="sections" components={views} /></>;
}
export const layoutChrome = (client: AroniaClient<Schema>, locale: Locale) => client.batch({
  menu: client.q.singleton("menu", { key: "main", locale }),
  siteSettings: client.q.singleton("siteSettings", { locale }),
});
