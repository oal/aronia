import { describe, expect, it } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { classify, diffComponents, diffRichText, groupChanges, humanizeKey, readModel, readOrderChange, referencedIds } from "../src/model/diff.js";

const p = (text: string): JsonValue => ({ type: "paragraph", content: [{ type: "text", text }] });
const doc = (...content: JsonValue[]): JsonValue => ({ type: "doc", attrs: { schemaVersion: 1 }, content });

describe("classify", () => {
  it("uses the field's kind from the model when it is known", () => {
    expect(classify("richText", null, doc(p("a")))).toBe("richText");
    expect(classify("refs", [], [{ id: "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }])).toBe("refs");
    expect(classify("components", [], [])).toBe("components");
  });

  it("falls back to the values' shape", () => {
    expect(classify(null, doc(), doc(p("a")))).toBe("richText");
    expect(classify(null, null, { id: "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", type: "author" })).toBe("ref");
    expect(classify(null, "a", "b")).toBe("text");
    expect(classify(null, null, null)).toBe("empty");
    expect(classify(null, 1, 2)).toBe("other");
  });
});

describe("diffRichText", () => {
  it("marks removed blocks before and added blocks after, keeping the unchanged ones", () => {
    const diff = diffRichText(doc(p("Intro"), p("Old"), p("End")), doc(p("Intro"), p("New"), p("End"), p("More")));
    expect(diff.before.map((r) => r.status)).toEqual(["same", "removed", "same"]);
    expect(diff.after.map((r) => r.status)).toEqual(["same", "added", "same", "added"]);
  });

  it("treats a missing side as empty", () => {
    expect(diffRichText(null, doc(p("Only"))).after.map((r) => r.status)).toEqual(["added"]);
  });
});

describe("diffComponents", () => {
  it("compares components by key: added, removed, changed, moved and unchanged", () => {
    const hero = { key: "h1", type: "hero", fields: { heading: "Hi" } };
    const quote = { key: "q1", type: "quote", fields: { text: "To be" } };
    const cta = { key: "c1", type: "cta", fields: { label: "Go" } };
    const rows = diffComponents([hero, quote, cta], [quote, { ...hero, fields: { heading: "Hello" } }, { key: "n1", type: "quote", fields: { text: "New" } }]);
    expect(rows.map((r) => [r.key, r.status])).toEqual([
      ["q1", "same"],
      ["h1", "changed"],
      ["n1", "added"],
      ["c1", "removed"],
    ]);
    expect(diffComponents([hero, quote], [quote, hero]).map((r) => r.status)).toEqual(["same", "moved"]);
  });
});

describe("referencedIds and readModel", () => {
  it("finds every referenced entry once: references, shared components, links", () => {
    const a = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";
    const b = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91";
    const value: JsonValue = [{ id: a }, { key: "k", type: "hero", ref: b }, { marks: [{ type: "link", attrs: { kind: "internal", ref: { id: a, type: "page" } } }] }];
    expect([...referencedIds(value)].sort()).toEqual([a, b]);
  });

  it("reads field kinds from the manifest", () => {
    const model = readModel({ types: [{ key: "article", name: "Article", fields: [{ key: "body", kind: "richText" }] }] });
    expect(model.types.get("article")?.fields.get("body")?.kind).toBe("richText");
    expect(readModel(null).types.size).toBe(0);
  });
});

describe("groupChanges", () => {
  it("groups a part's changes per top-level field and per keyed item, the innermost a path names", () => {
    const hero = { key: "d", type: "hero", fields: { headline: "D" } };
    const groups = groupChanges([
      { path: "heading", before: "Old", after: "New", component: null },
      { path: "sections[k:b]", before: { key: "b", type: "hero", fields: { headline: "B" } }, after: null, component: "hero" },
      { path: "sections[k:a].headline", before: "A", after: "A2", component: "hero" },
      { path: "sections[k:a].seo.title", before: null, after: "SEO", component: "hero" },
      { path: "sections[k:d]", before: null, after: hero, component: "hero" },
      { path: "sections[k:f].items[k:q1].question", before: "Why?", after: "Why not?", component: "faqItem" },
      { path: "sections#order", before: [{ key: "a", type: "hero" }, { key: "b", type: "hero" }, { key: "c", type: "hero" }], after: [{ key: "c", type: "hero" }, { key: "a", type: "hero" }, { key: "d", type: "hero" }], component: null },
      { path: "seo.title", before: "x", after: "y", component: null },
    ]);
    expect(groups.map((g) => g.field)).toEqual(["heading", "sections", "seo"]);
    expect(groups[0]!.whole?.after).toBe("New");
    const rows = groups[1]!.rows;
    expect(rows.map((r) => (r.kind === "item" ? `${r.item.status}:${r.item.path}:${r.item.type}` : r.kind))).toEqual([
      "removed:sections[k:b]:hero",
      "changed:sections[k:a]:hero",
      "added:sections[k:d]:hero",
      "changed:sections[k:f].items[k:q1]:faqItem",
      "order",
    ]);
    const changed = rows[1]!;
    expect(changed.kind === "item" ? changed.item.fields.map((f) => f.path) : []).toEqual(["headline", "seo.title"]);
    const nested = rows[3]!;
    expect(nested.kind === "item" ? [nested.item.list, nested.item.key] : []).toEqual(["sections[k:f].items", "q1"]);
    expect(groups[2]!.rows.map((r) => (r.kind === "value" ? r.label : r.kind))).toEqual(["seo.title"]);
  });

  it("marks what moved in an order change: the items out of the order the others kept", () => {
    const order = readOrderChange(
      "sections",
      [{ key: "a", type: "hero" }, { key: "b", type: "hero" }, { key: "e", type: "hero" }, { key: "c", type: "faq" }],
      [{ key: "c", type: "faq" }, { key: "a", type: "hero" }, { key: "e", type: "hero" }, { key: "n", type: "hero" }],
    );
    expect(order.before.map((i) => `${i.key}:${i.status}`)).toEqual(["a:same", "b:removed", "e:same", "c:moved"]);
    expect(order.after.map((i) => `${i.key}:${i.status}`)).toEqual(["c:moved", "a:same", "e:same", "n:added"]);
    expect(order.after[0]!.type).toBe("faq");
  });
});

describe("humanizeKey", () => {
  it("makes a field key without a label readable, and leaves paths alone", () => {
    expect(humanizeKey("slug")).toBe("Slug");
    expect(humanizeKey("publishedAt")).toBe("Published at");
    expect(humanizeKey("seoTitle")).toBe("Seo title");
    expect(humanizeKey("heroURL")).toBe("Hero URL");
    expect(humanizeKey("pageURLPrefix")).toBe("Page URL prefix");
    expect(humanizeKey("items[2].heading")).toBe("items[2].heading");
    expect(humanizeKey("seo.title")).toBe("seo.title");
  });
});
