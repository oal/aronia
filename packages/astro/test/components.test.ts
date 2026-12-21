import { describe, expect, expectTypeOf, it } from "vitest";
import type { Component, Entry } from "@aronia-cms/client";
import type { ComponentViewProps, Edit, EditableComponent, EditableEntry } from "@aronia-cms/preview";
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
