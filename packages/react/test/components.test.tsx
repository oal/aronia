// @vitest-environment happy-dom
import { act } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, expectTypeOf, it, vi } from "vitest";
import type { Component, Entry, JsonLdContext, ResolvedEntry } from "@aronia-cms/client";
import type { RichText as RichTextValue } from "@aronia-cms/richtext";
import {
  ComponentItem,
  ComponentList,
  PageProvider,
  PageTemplate,
  PreviewProvider,
  RichText,
  componentJsonLd,
  defineComponentView,
  defineRichTextComponentView,
  defineTemplates,
  richTextComponentJsonLd,
  usePage,
  type ComponentViewProps,
  type ComponentViews,
  type RichTextComponentProps,
  type RichTextComponents,
  type TemplateProps,
} from "../src/index.js";
import type { ReactNode } from "react";

type Quote = Component<"quote", { text: string }>;
type Hero = Component<"hero", { headline: string; image: { id: string; sys: { title: string | null } } | null }>;
type Columns = Component<"columns", { items: (Hero | Quote)[] }>;
type Article = Entry<"article", { heading: string; sections: (Hero | Quote | Columns)[]; box: Quote | null; body: RichTextValue<Quote> }, "en">;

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

  it("leaves out a shared component past what an entry's read expands, which came without fields: in a list, a field and rich text", () => {
    const left = { key: "l", type: "quote", ref: "shared" } as unknown as Quote;
    const views = { quote: QuoteView };
    const body = { ...article.fields.body, content: [{ type: "component", attrs: { key: "l", componentType: "quote", ref: "shared" } }, ...article.fields.body.content] } as RichTextValue<Quote>;
    const size = (item: Quote) => ({ size: item.fields.text.length });
    expect(preview(<ComponentList items={[left, quote("q")]} of={article} field="sections" components={views} props={size}>{(view) => <li>{view}</li>}</ComponentList>)).toBe(
      '<li><q id="q" data-aronia="a1:en:sections[k:q].text">So</q></li>',
    );
    expect(preview(<ComponentItem value={left} of={article} field="box" components={views} props={size} />)).toBe("");
    expect(preview(<RichText value={body} components={views} of={article} field="body" />)).toBe('<q id="r" data-aronia="a1:en:body[k:r].text">So</q>');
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

  it("passes extra props to each view, as an object or as a function of the item, after its own, and still addresses its fields", () => {
    const ToneHeroView = ({ fields, edit, tone }: ComponentViewProps<Hero> & { tone: string }) => (
      <section data-tone={tone}>
        <h2 {...edit("headline")}>{fields.headline}</h2>
      </section>
    );
    const ToneQuoteView = ({ fields, componentKey, edit, tone }: ComponentViewProps<Quote> & { tone: string }) => (
      <q data-tone={tone} id={componentKey} {...edit("text")}>
        {fields.text}
      </q>
    );
    interface Tone {
      tone: string;
    }
    const NamedToneHeroView = ({ fields, edit, tone }: ComponentViewProps<Hero> & Tone) => (
      <section data-tone={tone}>
        <h2 {...edit("headline")}>{fields.headline}</h2>
      </section>
    );
    const NamedToneQuoteView = ({ fields, componentKey, edit, tone }: ComponentViewProps<Quote> & Tone) => (
      <q data-tone={tone} id={componentKey} {...edit("text")}>
        {fields.text}
      </q>
    );
    const namedToneViews: ComponentViews<Hero | Quote | Columns, Tone> = { hero: NamedToneHeroView, quote: NamedToneQuoteView, columns: ColumnsView };
    const tone: Tone = { tone: "named" };
    expect(preview(<ComponentList items={[hero("h"), quote("q", { ref: "shared", locale: "nb" })]} of={article} field="sections" components={namedToneViews} props={tone} />)).toBe(
      '<section data-tone="named"><h2 data-aronia="a1:en:sections[k:h].headline">Hi</h2></section>' +
        '<q data-tone="named" id="q" data-aronia="shared:nb:text">So</q>',
    );
    expect(preview(<ComponentList items={[hero("h"), quote("q")]} of={article} field="sections" components={namedToneViews} props={(item) => ({ tone: item.type })} />)).toBe(
      '<section data-tone="hero"><h2 data-aronia="a1:en:sections[k:h].headline">Hi</h2></section>' +
        '<q data-tone="quote" id="q" data-aronia="a1:en:sections[k:q].text">So</q>',
    );
    // A named interface is fine as the extra props type, and the list still checks the views against its props.
    // @ts-expect-error tone is required
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={namedToneViews} />);
    const toneViews = { hero: ToneHeroView, quote: ToneQuoteView, columns: ColumnsView };
    expect(preview(<ComponentList items={article.fields.sections} of={article} field="sections" components={toneViews} props={{ tone: "warm" }} />)).toBe(
      '<section data-tone="warm"><h2 data-aronia="a1:en:sections[k:h].headline">Hi</h2></section>' +
        '<q data-tone="warm" id="q" data-aronia="shared:nb:text">So</q>' +
        '<q id="in" data-aronia="a1:en:sections[k:c].items[k:in].text">So</q>',
    );
    expect(preview(<ComponentList items={article.fields.sections} of={article} field="sections" components={toneViews} props={(item) => ({ tone: item.type })} />)).toBe(
      '<section data-tone="hero"><h2 data-aronia="a1:en:sections[k:h].headline">Hi</h2></section>' +
        '<q data-tone="quote" id="q" data-aronia="shared:nb:text">So</q>' +
        '<q id="in" data-aronia="a1:en:sections[k:c].items[k:in].text">So</q>',
    );
    // A view that needs extra props is a type error without them.
    // @ts-expect-error tone is required
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={toneViews} />);
    const OtherHeroView = ({ fields, other }: ComponentViewProps<Hero> & { other: number }) => <i>{fields.headline + other}</i>;
    // @ts-expect-error a view that needs another prop than the list's props supplies
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={{ ...toneViews, hero: OtherHeroView }} props={(item) => ({ tone: item.type })} />);
    // @ts-expect-error the list's own props may not be replaced
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={views} props={{ fields: {} }} />);
    // @ts-expect-error the list's own props may not be replaced
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={views} props={{ componentKey: "x" }} />);
    // @ts-expect-error the list's own props may not be replaced
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={views} props={{ edit: () => ({}) }} />);
    // @ts-expect-error React's key may not be replaced
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={views} props={{ key: "x" }} />);
    // @ts-expect-error a function's result may not replace fields either
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={views} props={() => ({ fields: {} })} />);
    // @ts-expect-error a function's result may not replace componentKey either
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={views} props={() => ({ componentKey: "x" })} />);
    // @ts-expect-error a function's result may not replace edit either
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={views} props={() => ({ edit: () => ({}) })} />);
    // @ts-expect-error a function's result may not replace React's key either
    void (<ComponentList items={article.fields.sections} of={article} field="sections" components={views} props={() => ({ key: "x" })} />);
  });

  it("wraps each rendered view through children, with the item it came from", () => {
    const wrapped = preview(
      <ComponentList items={article.fields.sections} of={article} field="sections" components={views}>
        {(view, item) => (
          <li data-item={item.key} data-type={item.type}>
            {view}
          </li>
        )}
      </ComponentList>,
    );
    expect(wrapped).toBe(
      '<li data-item="h" data-type="hero"><section><h2>Hi</h2><i data-aronia="a1:en:sections[k:h].image"></i></section></li>' +
        '<li data-item="q" data-type="quote"><q id="q" data-aronia="shared:nb:text">So</q></li>' +
        '<li data-item="c" data-type="columns"><q id="in" data-aronia="a1:en:sections[k:c].items[k:in].text">So</q></li>',
    );
    // A component without a view is left out, not wrapped.
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      expect(preview(<ComponentList items={[hero("h")]} of={article} field="sections" components={{ hero: null }}>{(view, item) => <li data-item={item.key}>{view}</li>}</ComponentList>)).toBe("");
      expect(warn).not.toHaveBeenCalled();
    } finally {
      warn.mockRestore();
    }
  });
});

describe("ComponentItem", () => {
  it("renders a field's only component, addressed without its key, and nothing when there is none", () => {
    const item = (value: Quote | null) => <ComponentItem value={value} of={article} field="box" components={{ quote: QuoteView }} />;
    expect(preview(item(article.fields.box))).toBe('<q id="b" data-aronia="a1:en:box.text">So</q>');
    expect(preview(item(null))).toBe("");
  });

  it("passes extra props, as an object or as a function of the component, after its own", () => {
    interface Tone {
      tone: string;
    }
    const NamedToneQuoteView = ({ fields, componentKey, edit, tone }: ComponentViewProps<Quote> & Tone) => (
      <q data-tone={tone} id={componentKey} {...edit("text")}>
        {fields.text}
      </q>
    );
    const namedViews: ComponentViews<Quote, Tone> = { quote: NamedToneQuoteView };
    expect(preview(<ComponentItem value={article.fields.box} of={article} field="box" components={namedViews} props={{ tone: "named" }} />)).toBe(
      '<q data-tone="named" id="b" data-aronia="a1:en:box.text">So</q>',
    );
    // @ts-expect-error tone is required
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={namedViews} />);
    const ToneQuoteView = ({ fields, componentKey, edit, tone }: ComponentViewProps<Quote> & { tone?: string }) => (
      <q data-tone={tone} id={componentKey} {...edit("text")}>
        {fields.text}
      </q>
    );
    expect(preview(<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: ToneQuoteView }} props={{ tone: "warm" }} />)).toBe(
      '<q data-tone="warm" id="b" data-aronia="a1:en:box.text">So</q>',
    );
    expect(preview(<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: ToneQuoteView }} props={(item) => ({ tone: item.type })} />)).toBe(
      '<q data-tone="quote" id="b" data-aronia="a1:en:box.text">So</q>',
    );
    // @ts-expect-error the item's own props may not be replaced
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: QuoteView }} props={{ fields: {} }} />);
    // @ts-expect-error the item's own props may not be replaced
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: QuoteView }} props={{ componentKey: "x" }} />);
    // @ts-expect-error the item's own props may not be replaced
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: QuoteView }} props={{ edit: () => ({}) }} />);
    // @ts-expect-error React's key may not be replaced
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: QuoteView }} props={{ key: "x" }} />);
    // @ts-expect-error a function's result may not replace fields either
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: QuoteView }} props={() => ({ fields: {} })} />);
    // @ts-expect-error a function's result may not replace componentKey either
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: QuoteView }} props={() => ({ componentKey: "x" })} />);
    // @ts-expect-error a function's result may not replace edit either
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: QuoteView }} props={() => ({ edit: () => ({}) })} />);
    // @ts-expect-error a function's result may not replace React's key either
    void (<ComponentItem value={article.fields.box} of={article} field="box" components={{ quote: QuoteView }} props={() => ({ key: "x" })} />);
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
    type Landing = Entry<"landingPage", { heading: string }, "en">;
    interface TwoPages {
      types: { article: Article; landingPage: Landing };
      pageTypes: "article" | "landingPage";
      sites: { main: { locales: "en" } };
    }
    expectTypeOf(usePage<TwoPages>).returns.toEqualTypeOf<ResolvedEntry<Article | Landing> | null>();
    expectTypeOf<NonNullable<ReturnType<typeof usePage<TwoPages>>>["entry"]["type"]>().toEqualTypeOf<"article" | "landingPage">();
  });

  it("types the route, entry and breadcrumb locales from the schema", () => {
    type Localized = Entry<"landingPage", { heading: string }, "en" | "nb">;
    interface LocalizedSchema {
      types: { landingPage: Localized };
      pageTypes: "landingPage";
      sites: { main: { locales: "en" | "nb" } };
    }
    expectTypeOf(usePage<LocalizedSchema>).returns.toEqualTypeOf<ResolvedEntry<Localized> | null>();
    type Page = NonNullable<ReturnType<typeof usePage<LocalizedSchema>>>;
    expectTypeOf<Page["entry"]["locale"]>().toEqualTypeOf<"en" | "nb">();
    expectTypeOf<Page["route"]["locale"]>().toEqualTypeOf<"en" | "nb">();
    expectTypeOf<Page["breadcrumbs"][number]["sys"]["locale"]>().toEqualTypeOf<"en" | "nb" | null | undefined>();
    expectTypeOf<TemplateProps<LocalizedSchema, "landingPage">["entry"]["locale"]>().toEqualTypeOf<"en" | "nb">();
    expectTypeOf<TemplateProps<LocalizedSchema, "landingPage">["page"]["route"]["locale"]>().toEqualTypeOf<"en" | "nb">();
  });
});

const context: JsonLdContext = {
  url: "https://www.example.com/en/hello",
  ids: {
    page: "https://www.example.com/en/hello",
    website: "https://www.example.com/#website",
    organization: "https://www.example.com/#organization",
    breadcrumbs: "https://www.example.com/en/hello#breadcrumbs",
  },
  absolute: (path) => (path ? new URL(path, "https://www.example.com").href : null),
};

describe("componentJsonLd", () => {

  it("collects each view's static jsonLd in component order, and a nested view's after its parent's", () => {
    const HeroBase = ({ fields }: ComponentViewProps<Hero>) => <h2>{fields.headline}</h2>;
    const QuoteBase = ({ fields }: ComponentViewProps<Quote>) => <q>{fields.text}</q>;
    const ColumnsBase = ({ fields, edit }: ComponentViewProps<Columns>) => (
      <ComponentList items={fields.items} of={edit} field="items" components={{ hero: HeroBase, quote: QuoteBase }} />
    );
    const HeroWithJsonLd = defineComponentView(HeroBase, (fields, ctx, component) => ({
      "@type": "VideoObject",
      "@id": `${ctx.url}#${component.key}`,
      name: fields.headline,
    }));
    const QuoteWithJsonLd = defineComponentView(QuoteBase, (fields, ctx, component) => ({
      "@type": "Quotation",
      "@id": `${ctx.url}#${component.key}`,
      text: fields.text,
    }));
    const ColumnsWithJsonLd = defineComponentView(ColumnsBase, (fields, ctx, component) => ({
      "@type": "ItemList",
      "@id": `${ctx.url}#${component.key}`,
      itemListElement: componentJsonLd(fields.items, { hero: HeroWithJsonLd, quote: QuoteWithJsonLd }, ctx),
    }));
    const views = { hero: HeroWithJsonLd, quote: QuoteWithJsonLd, columns: ColumnsWithJsonLd };
    expect(componentJsonLd(article.fields.sections, views, context)).toEqual([
      { "@type": "VideoObject", "@id": "https://www.example.com/en/hello#h", name: "Hi" },
      { "@type": "Quotation", "@id": "https://www.example.com/en/hello#q", text: "So" },
      {
        "@type": "ItemList",
        "@id": "https://www.example.com/en/hello#c",
        itemListElement: [{ "@type": "Quotation", "@id": "https://www.example.com/en/hello#in", text: "So" }],
      },
    ]);
  });

  it("leaves out views without jsonLd and null results, and takes one component or a list", () => {
    const Base = ({ fields }: ComponentViewProps<Quote>) => <q>{fields.text}</q>;
    expect(componentJsonLd(article.fields.box, { quote: Base }, context)).toEqual([]);
    const Without = defineComponentView(Base, () => null);
    expect(componentJsonLd(article.fields.box, { quote: Without }, context)).toEqual([]);
    const WithOne = defineComponentView(({ fields }: ComponentViewProps<Quote>) => <q>{fields.text}</q>, (fields) => ({ "@type": "Quotation", text: fields.text }));
    expect(componentJsonLd(article.fields.box, { quote: WithOne }, context)).toEqual([{ "@type": "Quotation", text: "So" }]);
  });
});

describe("richTextComponentJsonLd", () => {
  it("collects the embedded component views' jsonLd in document order, with the node's component as the third argument", () => {
    const QuoteView = defineRichTextComponentView<Quote>(
      ({ fields }) => <q>{fields.text}</q>,
      (fields, ctx, component) => ({
        "@type": "Quotation",
        "@id": `${ctx.url}#${component.key}`,
        text: `${fields.text}:${component.type}:${component.sys.ref ?? "-"}`,
      }),
    );
    const doc: RichTextValue<Quote> = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "paragraph", content: [{ type: "text", text: "Text" }] },
        { type: "component", attrs: { key: "a", componentType: "quote", fields: { text: "First" } } },
        { type: "component", attrs: { key: "b", componentType: "quote", fields: { text: "Second" }, sys: { ref: "shared", locale: "nb" } } },
        { type: "component", attrs: { key: "c", componentType: "quote", ref: "shared" } } as never,
      ],
    };
    expect(richTextComponentJsonLd(doc, { quote: QuoteView }, context)).toEqual([
      { "@type": "Quotation", "@id": "https://www.example.com/en/hello#a", text: "First:quote:-" },
      { "@type": "Quotation", "@id": "https://www.example.com/en/hello#b", text: "Second:quote:shared" },
    ]);
    const PlainQuote = ({ fields }: RichTextComponentProps<Quote>) => <q>{fields.text}</q>;
    expect(richTextComponentJsonLd(doc, { quote: PlainQuote }, context)).toEqual([]);
    expect(richTextComponentJsonLd(null, { quote: QuoteView }, context)).toEqual([]);
  });

  it("types rich-text component views with static jsonLd and lets RichText render them", () => {
    const QuoteView = defineRichTextComponentView<Quote>(
      ({ fields }) => <q>{fields.text}</q>,
      (fields, ctx, component) => ({ "@type": "Quotation", "@id": `${ctx.url}#${component.key}`, text: fields.text }),
    );
    const views: RichTextComponents<Quote> = { quote: QuoteView };
    expect(renderToStaticMarkup(<RichText value={article.fields.body} components={views} />)).toBe("<q>So</q>");
    expect(richTextComponentJsonLd(article.fields.body, views, context)).toEqual([
      { "@type": "Quotation", "@id": "https://www.example.com/en/hello#r", text: "So" },
    ]);
  });
});
