// @vitest-environment happy-dom
import { act } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, expectTypeOf, it, vi } from "vitest";
import type { Component, Entry, ResolvedEntry } from "@aronia-cms/client";
import type { RichText as RichTextValue } from "@aronia-cms/richtext";
import {
  ComponentItem,
  ComponentList,
  PageProvider,
  PageTemplate,
  PreviewProvider,
  RichText,
  defineTemplates,
  usePage,
  type ComponentViewProps,
  type TemplateProps,
} from "../src/index.js";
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

interface Schema {
  types: { article: Article };
  pageTypes: "article";
  sites: { main: { locales: "en" } };
}

const resolved = (entry: Article): ResolvedEntry<Article> => ({
  kind: "entry",
  entry,
  route: { site: "main", locale: "en", path: entry.sys.url ?? "/hello" },
  breadcrumbs: [],
});

function PageQuoteView({ fields }: ComponentViewProps<Quote>) {
  const page = usePage<Schema>();
  return (
    <q>
      {fields.text}:{page?.entry.id ?? "none"}
    </q>
  );
}

function PageHeroView({ fields }: ComponentViewProps<Hero>) {
  return <h2>{fields.headline}</h2>;
}

function PageColumnsView({ fields, edit }: ComponentViewProps<Columns>) {
  return <ComponentList items={fields.items} of={edit} field="items" components={{ hero: PageHeroView, quote: PageQuoteView }} />;
}

const pageViews = { hero: PageHeroView, quote: PageQuoteView, columns: PageColumnsView };

function ArticleTemplate({ entry }: TemplateProps<Schema, "article">) {
  return (
    <article>
      <ComponentList items={entry.fields.sections} of={entry} field="sections" components={pageViews} />
      <RichText value={entry.fields.body} components={{ quote: PageQuoteView }} />
    </article>
  );
}

function PageId() {
  const page = usePage<Schema>();
  return <span>{page?.entry.id ?? "none"}</span>;
}

describe("usePage and PageProvider", () => {
  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("gives component views the page in a list, in rich text and in a component within a component, and is null outside it", () => {
    const templates = defineTemplates<Schema>()({ article: ArticleTemplate });
    const html = renderToStaticMarkup(<PageTemplate<Schema> templates={templates} page={resolved(article)} />);
    expect(html.match(/<q>So:a1<\/q>/g)).toHaveLength(3);
    expect(renderToStaticMarkup(<PageId />)).toBe("<span>none</span>");
    expect(renderToStaticMarkup(<PageProvider page={resolved(article)}><PageId /></PageProvider>)).toBe("<span>a1</span>");
  });

  it("follows the new page after a client navigation", async () => {
    (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
    const templates = defineTemplates<Schema>()({ article: ArticleTemplate });
    const host = document.createElement("div");
    document.body.append(host);
    const root = createRoot(host);
    await act(() => root.render(<PageTemplate<Schema> templates={templates} page={resolved(article)} />));
    expect(host.textContent).toContain("So:a1");
    await act(() => root.render(<PageTemplate<Schema> templates={templates} page={resolved({ ...article, id: "b2" })} />));
    expect(host.textContent).toContain("So:b2");
    expect(host.textContent).not.toContain("a1");
    await act(() => root.unmount());
  });

  it("types the page's entry from the schema's page types", () => {
    type Landing = Entry<"landingPage", { heading: string }>;
    interface TwoPages {
      types: { article: Article; landingPage: Landing };
      pageTypes: "article" | "landingPage";
      sites: { main: { locales: "en" } };
    }
    expectTypeOf(usePage<TwoPages>).returns.toEqualTypeOf<ResolvedEntry<Article | Landing> | null>();
    expectTypeOf<NonNullable<ReturnType<typeof usePage<TwoPages>>>["entry"]["type"]>().toEqualTypeOf<"article" | "landingPage">();
  });
});
