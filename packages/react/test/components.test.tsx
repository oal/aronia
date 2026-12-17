import { renderToStaticMarkup } from "react-dom/server";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Component, Entry } from "@aronia-cms/client";
import type { RichText as RichTextValue } from "@aronia-cms/richtext";
import { ComponentItem, ComponentList, PreviewProvider, RichText, type ComponentViewProps } from "../src/index.js";
import type { ReactNode } from "react";

type Quote = Component<"quote", { text: string }>;
type Hero = Component<"hero", { headline: string; image: { id: string; sys: { title: string | null } } | null }>;
type Columns = Component<"columns", { items: (Hero | Quote)[] }>;
type Article = Entry<"article", { heading: string; sections: (Hero | Quote | Columns)[]; box: Quote | null; body: RichTextValue<Quote> }>;

const hero = (key: string): Hero => ({ key, type: "hero", sys: { ref: null }, fields: { headline: "Hi", image: null } });
const quote = (key: string, sys: Quote["sys"] = { ref: null }): Quote => ({ key, type: "quote", sys, fields: { text: "So" } });
const article: Article = {
  id: "a1",
  type: "article",
  locale: "en",
  sys: { site: "main", version: "1", status: "published", title: "Hello", url: "/hello", alternates: {}, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: "en" },
  fields: {
    heading: "Hello",
    sections: [hero("h"), quote("q", { ref: "shared", locale: "nb" }), { key: "c", type: "columns", sys: { ref: null }, fields: { items: [quote("in")] } }],
    box: quote("b"),
    body: { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "component", attrs: { key: "r", componentType: "quote", fields: { text: "So" } } }] },
  },
};

const HeroView = ({ fields, edit }: ComponentViewProps<Hero>) => (
  <section>
    <h2>{fields.headline}</h2>
    <i {...edit("image")} />
  </section>
);
const QuoteView = ({ fields, componentKey, edit }: ComponentViewProps<Quote>) => (
  <q id={componentKey} {...edit("text")}>
    {fields.text}
  </q>
);
const ColumnsView = ({ fields, edit }: ComponentViewProps<Columns>) => <ComponentList items={fields.items} of={edit} field="items" components={{ hero: HeroView, quote: QuoteView }} />;
const views = { hero: HeroView, quote: QuoteView, columns: ColumnsView };

const session = { kind: "preview" as const, site: "main", changesets: [], shared: true, expiresAt: null };
const preview = (node: ReactNode) => renderToStaticMarkup(<PreviewProvider session={session}>{node}</PreviewProvider>);

describe("ComponentList", () => {
  const list = <ComponentList items={article.fields.sections} of={article} field="sections" components={views} />;

  it("renders each component with its view, its fields addressed where they are: in the list, in a shared entry, in a component", () => {
    expect(preview(list)).toBe(
      '<section><h2>Hi</h2><i data-aronia="a1:en:sections[k:h].image"></i></section>' +
        '<q id="q" data-aronia="shared:nb:text">So</q>' +
        '<q id="in" data-aronia="a1:en:sections[k:c].items[k:in].text">So</q>',
    );
  });

  it("addresses nothing outside preview", () => {
    expect(renderToStaticMarkup(list)).toBe('<section><h2>Hi</h2><i></i></section><q id="q">So</q><q id="in">So</q>');
  });

  it("renders nothing for no items", () => {
    expect(preview(<ComponentList items={null as Quote[] | null} of={article} field="sections" components={{ quote: QuoteView }} />)).toBe("");
  });

  describe("a component without a view", () => {
    afterEach(() => vi.restoreAllMocks());

    it("is a type error, and is left out with a warning", () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      // @ts-expect-error quote and columns have no view
      const missing = <ComponentList items={article.fields.sections} of={article} field="sections" components={{ hero: HeroView }} />;
      expect(preview(missing)).toBe('<section><h2>Hi</h2><i data-aronia="a1:en:sections[k:h].image"></i></section>');
      expect(warn).toHaveBeenCalledTimes(2);
    });

    it("can be left out on purpose, with null", () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      expect(preview(<ComponentList items={[hero("h")]} of={article} field="sections" components={{ hero: null }} />)).toBe("");
      expect(warn).not.toHaveBeenCalled();
    });
  });

  it("types the field: one of the entry's, holding a list of components", () => {
    // @ts-expect-error no such field
    void (<ComponentList items={article.fields.sections} of={article} field="section" components={views} />);
    // @ts-expect-error a text
    void (<ComponentList items={article.fields.sections} of={article} field="heading" components={views} />);
    // @ts-expect-error one component, not a list
    void (<ComponentList items={article.fields.sections} of={article} field="box" components={views} />);
    // @ts-expect-error a view of another component
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={{ ...views, quote: HeroView }} />);
  });
});

describe("ComponentItem", () => {
  it("renders a field's only component, addressed without its key, and nothing when there is none", () => {
    const item = (value: Quote | null) => <ComponentItem value={value} of={article} field="box" components={{ quote: QuoteView }} />;
    expect(preview(item(article.fields.box))).toBe('<q id="b" data-aronia="a1:en:box.text">So</q>');
    expect(preview(item(null))).toBe("");
  });
});

describe("RichText", () => {
  it("gives its components the same edit, when it is told which field the text is in", () => {
    const components = { quote: QuoteView };
    expect(preview(<RichText value={article.fields.body} of={article} field="body" components={components} />)).toBe('<q id="r" data-aronia="a1:en:body[k:r].text">So</q>');
    expect(preview(<RichText value={article.fields.body} components={components} />)).toBe('<q id="r">So</q>');
  });
});
