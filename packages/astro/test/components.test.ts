import { describe, expect, expectTypeOf, it } from "vitest";
import type { Component, Entry, JsonLdContext } from "@aronia-cms/client";
import type { ComponentViewProps, Edit, EditableComponent, EditableEntry } from "@aronia-cms/preview";
import { componentJsonLd, defineComponentView } from "../src/components.js";
import type { CheckedComponentViewExtras, ComponentItemProps, ComponentListProps, ComponentViewExtras, ComponentViews } from "../src/components.js";

type Quote = Component<"quote", { text: string }>;
type Hero = Component<"hero", { headline: string }>;
type Section = Quote | Hero;
type Article = Entry<"article", { sections: Section[]; box: Quote | null }>;

interface Tone {
  tone: string;
}

const heroView = (props: ComponentViewProps<Hero> & Tone) => null;
const quoteView = (props: ComponentViewProps<Quote> & Tone) => null;
const toneViews: ComponentViews<Section, Tone> = { hero: heroView, quote: quoteView };
const plainViews: ComponentViews<Section> = {
  hero: (props: ComponentViewProps<Hero>) => null,
  quote: (props: ComponentViewProps<Quote>) => null,
};

declare const article: Article;
declare function ComponentList<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras & CheckedComponentViewExtras<P> = {}>(
  props: ComponentListProps<C, O, P>,
): void;
declare function ComponentItem<C extends EditableComponent, O extends EditableEntry | Edit, P extends ComponentViewExtras & CheckedComponentViewExtras<P> = {}>(
  props: ComponentItemProps<C, O, P>,
): void;

// Type-level checks: `tsc` runs over the test files, so a broken inference fails the package's test.
function typeChecks() {
  const tone: Tone = { tone: "warm" };
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: toneViews, props: tone });
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: toneViews, props: (item: Section) => ({ tone: item.type }) });
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: quoteView }, props: tone });
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: quoteView }, props: (item: Section) => ({ tone: item.type }) });
  // A view that needs extra props is a type error without them, whether the views are named or inline.
  // @ts-expect-error tone is required
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: toneViews });
  // @ts-expect-error tone is required
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: { hero: heroView, quote: quoteView } });
  // @ts-expect-error tone is required
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: quoteView } });
  // Views that need no extra props work without props, whether the views are named or inline.
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: plainViews });
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: { hero: (props: ComponentViewProps<Hero>) => null, quote: null } });
  // Props that would replace the list's or item's own are rejected.
  // @ts-expect-error fields is supplied by the list
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: plainViews, props: { fields: {} } });
  // @ts-expect-error componentKey is supplied by the list
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: plainViews, props: { componentKey: "x" } });
  // @ts-expect-error edit is supplied by the list
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: plainViews, props: { edit: () => ({}) } });
  // @ts-expect-error fields is supplied by the item
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: plainViews.quote }, props: { fields: {} } });
  // @ts-expect-error componentKey is supplied by the item
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: plainViews.quote }, props: { componentKey: "x" } });
  // @ts-expect-error edit is supplied by the item
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: plainViews.quote }, props: { edit: () => ({}) } });
  // @ts-expect-error a function's result may not replace them either
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: plainViews, props: () => ({ fields: {} }) });
  // @ts-expect-error componentKey is supplied by the list
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: plainViews, props: () => ({ componentKey: "x" }) });
  // @ts-expect-error edit is supplied by the list
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: plainViews, props: () => ({ edit: () => ({}) }) });
  // @ts-expect-error fields is supplied by the item
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: plainViews.quote }, props: () => ({ fields: {} }) });
  // @ts-expect-error componentKey is supplied by the item
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: plainViews.quote }, props: () => ({ componentKey: "x" }) });
  // @ts-expect-error edit is supplied by the item
  ComponentItem({ value: article.fields.box, of: article, field: "box", components: { quote: plainViews.quote }, props: () => ({ edit: () => ({}) }) });
  // @ts-expect-error a view with reserved extras is rejected
  const bad: ComponentViews<Section, { fields: object }> = plainViews;
  void bad;
  // Props the views do not accept are rejected.
  // @ts-expect-error the view needs tone, not other
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: toneViews, props: { other: 1 } });
  // @ts-expect-error the view needs tone, not other
  ComponentList({ items: article.fields.sections, of: article, field: "sections", components: toneViews, props: () => ({ other: 1 }) });
}

describe("component views' extra props", () => {
  it("type-check, including a named interface as props", () => {
    expect(typeChecks).toBeTypeOf("function");
    expectTypeOf<Tone>().toExtend<ComponentViewExtras>();
  });
});

describe("componentJsonLd", () => {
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
  const section = (key: string, type: string, fields: object): EditableComponent => ({ key, type, sys: { ref: null }, fields }) as EditableComponent;

  it("collects each view's jsonLd in component order, and a nested view's after its parent's", () => {
    const HeroView = defineComponentView<Hero>((props) => props.fields.headline, (fields, ctx, component) => ({
      "@type": "VideoObject",
      "@id": `${ctx.url}#${component.key}`,
      name: fields.headline,
    }));
    const QuoteView = defineComponentView<Quote>((props) => props.fields.text, (fields, ctx, component) => ({
      "@type": "Quotation",
      "@id": `${ctx.url}#${component.key}`,
      text: fields.text,
    }));
    const ColumnsView = defineComponentView<EditableComponent>((props) => props.fields, (fields, ctx, component) => [
      { "@type": "ItemList", "@id": `${ctx.url}#${component.key}` },
      ...componentJsonLd((fields as { items: EditableComponent[] }).items, { hero: HeroView, quote: QuoteView }, ctx),
    ]);
    const items = [section("h", "hero", { headline: "Hi" }), section("q", "quote", { text: "So" }), section("c", "columns", { items: [section("in", "quote", { text: "In" })] })];
    expect(componentJsonLd(items, { hero: HeroView, quote: QuoteView, columns: ColumnsView }, context)).toEqual([
      { "@type": "VideoObject", "@id": "https://www.example.com/en/hello#h", name: "Hi" },
      { "@type": "Quotation", "@id": "https://www.example.com/en/hello#q", text: "So" },
      { "@type": "ItemList", "@id": "https://www.example.com/en/hello#c" },
      { "@type": "Quotation", "@id": "https://www.example.com/en/hello#in", text: "In" },
    ]);
  });

  it("leaves out views without jsonLd and null results, and takes one component or a list", () => {
    const item = section("q", "quote", { text: "So" });
    expect(componentJsonLd(item, { quote: (props: ComponentViewProps<Quote>) => props.fields.text }, context)).toEqual([]);
    const Without = defineComponentView<Quote>(() => null, () => null);
    expect(componentJsonLd(item, { quote: Without }, context)).toEqual([]);
    const WithOne = defineComponentView<Quote>(() => null, (fields) => ({ "@type": "Quotation", text: fields.text }));
    expect(componentJsonLd(item, { quote: WithOne }, context)).toEqual([{ "@type": "Quotation", text: "So" }]);
  });
});
