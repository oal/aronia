import type { AssetStub, Component, Entry, RefStub } from "@aronia-cms/client";
import type { RichText } from "@aronia-cms/richtext";

export type Quote = Component<"quote", { text: string }>;
export type Hero = Component<"hero", { headline: string; inner: Quote[] }>;
export type Article = Entry<"article", { hero: AssetStub<"image"> | null; sections: (Hero | Quote)[]; box: Quote | null; body: RichText<Quote> }>;
export type Author = Entry<"author", { name: string | null }>;
export type LandingPage = Entry<"landingPage", { heading: string; author: RefStub<"author"> | null; body: RichText<Quote>; hero: AssetStub<"image"> | null }>;
export interface Tone {
  tone: string;
}

export interface Schema {
  types: { landingPage: LandingPage; author: Author };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}

export const schema = {
  hash: "sha256:fixture",
  sites: { main: { locales: ["en"], defaultLocale: "en" } },
  types: {
    landingPage: {
      kind: "page",
      fields: {
        heading: { kind: "text" },
        author: { kind: "ref", targets: ["author"] },
        body: { kind: "richText", components: ["quote"] },
        hero: { kind: "asset", targets: ["image"] },
      },
    },
    author: { kind: "entry", fields: { name: { kind: "text" } } },
  },
} as const;

const quote = (key: string, sys: Quote["sys"] = { ref: null }): Quote => ({ key, type: "quote", sys, fields: { text: "So" } });
/** A shared component past what an entry's read expands: as stored, without fields. No list or text renders it. */
const left = (key: string): Quote => ({ key, type: "quote", ref: "shared" }) as unknown as Quote;
const hero = (key: string, headline: string, inner: Quote[]): Hero => ({ key, type: "hero", sys: { ref: null }, fields: { headline, inner } });

export interface Schema {
  types: { article: Article };
  pageTypes: "article";
  sites: { main: { locales: "en" } };
}

export const article: Article = {
  id: "a1",
  type: "article",
  locale: "en",
  sys: {
    site: "main",
    version: "1",
    status: "published",
    title: "Article",
    url: "/views",
    alternates: {},
    createdAt: "",
    updatedAt: "",
    publishedAt: "",
    firstPublishedAt: "",
    parent: null,
    requestedLocale: "en",
    hints: {
      "a1:heading": { label: "Heading", placeholder: "Give it a heading", kind: "text" },
      "shared:text": { label: "Quotation", placeholder: "Say it", kind: "text" },
      "a1:body[k:r].text": { label: "Quotation", placeholder: "Say it in the text", kind: "text" },
      "a1:hero": { label: "Hero", placeholder: "Add a lead image", kind: "asset" },
    },
  } as Article["sys"],
  fields: {
    hero: null,
    sections: [hero("h", "Hi", []), quote("q", { ref: "shared", locale: "nb" }), hero("n", "Outer", [quote("in"), left("deep")]), left("left")],
    box: quote("b"),
    body: {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "paragraph", content: [{ type: "text", text: "Text" }] },
        { type: "component", attrs: { key: "r", componentType: "quote", fields: { text: "So" } } },
        { type: "component", attrs: { key: "left", componentType: "quote", ref: "shared" } as never },
      ],
    },
  },
};
