import { describe, expect, expectTypeOf, it } from "vitest";
import type { AssetStub, Component, Draft, DraftFields, Entry, IsoDate, JsonValue, Link, RefStub } from "../src/index.js";
// A real authoring read of the test model's article, kept by the .NET integration tests
// (CompleteModelTests.An_authoring_read_matches_the_shared_draft_fixture).
import wire from "../../../tests/fixtures/authoring/article-draft.json" with { type: "json" };

// The test model's types, in the shape aronia codegen writes.
interface RichTextDoc {
  type: "doc";
  attrs: { schemaVersion: 1 };
  content: { type: "paragraph" }[];
}
interface HeroFields {
  kicker: string | null;
  headline: string;
  background: AssetStub<"image"> | null;
  callToAction: Link | null;
  raw: JsonValue | null;
}
type Hero = Component<"hero", HeroFields>;
type FaqItem = Component<"faqItem", { question: string; answer: RichTextDoc }>;
type Faq = Component<"faq", { items: FaqItem[] }>;
interface SeoMeta {
  title: string | null;
  noIndex: boolean;
  robots: string | null;
}
type Article = Entry<
  "article",
  {
    slug: string;
    heading: string;
    summary: string | null;
    body: RichTextDoc;
    publishedOn: IsoDate;
    author: RefStub<"author">;
    tags: RefStub<"tag">[];
    related: RefStub<"article" | "landingPage"> | null;
    hero: AssetStub<"image"> | null;
    sections: (Faq | Hero)[];
    seo: SeoMeta;
    social: SeoMeta | null;
    feature: Hero | null;
    callToAction: Link | null;
    // Fields with a visibility (M20-B): optional in codegen, since a Query API reader may get the entry without them.
    memberNote?: string | null;
    memberPick?: boolean | null;
    editorNote?: string | null;
    memberFile?: AssetStub<"file"> | null;
    // Computed values with rules of their own.
    memberNoteLine?: string | null;
    editorNoteLine?: string | null;
    seoLine: string | null;
  }
>;

// The fixture, typed: it compiles only if Draft<Article> admits every null the server sends at depth.
const draft: Draft<Article> = {
  id: "00000000-0000-7000-8000-000000000001",
  type: "article",
  locale: "en",
  sys: {
    site: "docs",
    version: null,
    revision: 1,
    status: "unpublished",
    title: "Child",
    url: null,
    address: "/en/child",
    alternates: {},
    locales: ["en"],
    createdAt: "2027-03-01T09:00:00Z",
    updatedAt: "2027-03-01T09:00:00Z",
    publishedAt: null,
    firstPublishedAt: null,
    parent: "00000000-0000-7000-8000-000000000002",
    leases: [],
    conflicts: [],
    visibility: ["public"],
    effectiveVisibility: [],
    publishUntil: null,
    publishUntilEntry: null,
    publishUntilLocale: null,
    publishUntilFailed: null,
    publishUntilChanged: null,
    visibilityChanged: false,
  },
  fields: {
    slug: "child",
    heading: "Child",
    summary: null,
    body: { type: "doc", attrs: { schemaVersion: 1 }, content: [] },
    publishedOn: "2027-03-01",
    author: { id: "00000000-0000-7000-8000-000000000003", type: "author", sys: { title: "Kari", url: null, locale: null } },
    tags: [],
    related: null,
    hero: null,
    sections: [
      // A shared component whose entry isn't published comes back without fields.
      { key: "s1", type: "hero", sys: { ref: "00000000-0000-7000-8000-000000000004" }, fields: null },
      // An embedded component missing a required field.
      { key: "e1", type: "hero", sys: { ref: null }, fields: { raw: null, kicker: null, headline: null, background: null, callToAction: null } },
    ],
    seo: { title: null, noIndex: false, robots: null },
    social: null,
    feature: null,
    callToAction: null,
    memberNote: null,
    memberPick: null,
    editorNote: null,
    memberFile: null,
    memberNoteLine: null,
    editorNoteLine: null,
    seoLine: null,
  },
};

describe("Draft<E>", () => {
  it("types a real authoring read", () => {
    expect(draft).toEqual(wire);
  });

  it("keeps lists as lists and leaves whole values alone", () => {
    expectTypeOf<DraftFields<Article["fields"]>["tags"]>().toEqualTypeOf<RefStub<"tag">[]>();
    expectTypeOf<DraftFields<Article["fields"]>["author"]>().toEqualTypeOf<RefStub<"author"> | null>();
    expectTypeOf<DraftFields<Article["fields"]>["body"]>().toEqualTypeOf<RichTextDoc | null>();
    expectTypeOf<DraftFields<SeoMeta>["noIndex"]>().toEqualTypeOf<boolean | null>();
  });
});
