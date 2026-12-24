import { describe, expect, it } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { classify, diffComponents, diffRichText, lcsWithin, groupChanges, humanizeKey, readModel, readOrderChange, referencedIds } from "../src/model/diff.js";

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
  const h = (level: number, text: string): JsonValue => ({ type: "heading", attrs: { level }, content: [{ type: "text", text }] });
  const kinds = (rows: ReturnType<typeof diffRichText>) => rows.map((r) => (r.kind === "same" ? `same:${r.blocks.length}` : r.kind));
  const inline = (row: ReturnType<typeof diffRichText>[number] | undefined) =>
    row?.kind === "edited" ? row.spans.map((s) => (s.op === "same" ? s.text : s.op === "ins" ? `[+${s.text}]` : `[-${s.text}]`)).join("") : null;

  it("pairs an edited paragraph with the one it replaced and diffs it word by word, unchanged runs together", () => {
    const rows = diffRichText(doc(p("Intro"), p("One"), p("The quick brown fox jumps"), p("End")), doc(p("Intro"), p("One"), p("The quick red fox jumps high"), p("End")));
    expect(kinds(rows)).toEqual(["same:2", "edited", "same:1"]);
    expect(inline(rows[1])).toBe("The quick [-brown][+red] fox jumps[+ high]");
  });

  it("keeps blocks whole when they share too few words, differ in type or attributes, or were only added", () => {
    expect(kinds(diffRichText(doc(p("Old sentence")), doc(p("New words entirely"))))).toEqual(["removed", "added"]);
    expect(kinds(diffRichText(doc(h(2, "Title")), doc(h(3, "Title"))))).toEqual(["removed", "added"]);
    expect(kinds(diffRichText(doc(p("Title")), doc(h(2, "Title"))))).toEqual(["removed", "added"]);
    expect(kinds(diffRichText(null, doc(p("Only"))))).toEqual(["added"]);
    expect(diffRichText(null, null)).toEqual([]);
  });

  it("ignores marks for matching but keeps them on the text", () => {
    const bold: JsonValue = { type: "paragraph", content: [{ type: "text", text: "a b " }, { type: "text", text: "c", marks: [{ type: "bold" }] }] };
    const rows = diffRichText(doc(p("a b c")), doc(bold));
    expect(kinds(rows)).toEqual(["edited"]);
    const spans = rows[0]?.kind === "edited" ? rows[0].spans : [];
    expect(spans.every((s) => s.op === "same")).toBe(true);
    expect(spans.at(-1)).toMatchObject({ text: "c", marks: [{ type: "bold" }] });
  });

  it("shows a word whose link now opens in a new tab as deleted and inserted", () => {
    const link = (newTab: boolean): JsonValue => ({
      type: "paragraph",
      content: [{ type: "text", text: "Read our " }, { type: "text", text: "guide", marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com", ...(newTab ? { newTab: true } : {}) } }] }, { type: "text", text: " before you come" }],
    });
    expect(inline(diffRichText(doc(link(false)), doc(link(true)))[0])).toBe("Read our [-guide][+guide] before you come");
    expect(inline(diffRichText(doc(link(true)), doc(link(true)))[0])).toBe(inline(diffRichText(doc(link(false)), doc(link(false)))[0]));
  });

  it("shows a word whose link was added, changed or removed as deleted and inserted", () => {
    const linked = (href: string | null, text = "guide", title?: string): JsonValue => ({
      type: "paragraph",
      content: [{ type: "text", text: "Read our " }, { type: "text", text, ...(href ? { marks: [{ type: "link", attrs: { kind: "external", href, ...(title ? { title } : {}) } }] } : {}) }, { type: "text", text: " before you come" }],
    });
    const [one, two] = ["https://example.org/guide", "https://example.net/guide"];
    const change = (before: JsonValue, after: JsonValue) => inline(diffRichText(doc(before), doc(after))[0]);
    const swapped = "Read our [-guide][+guide] before you come";
    expect(change(linked(one), linked(two))).toBe(swapped);
    expect(change(linked(null), linked(two))).toBe(swapped);
    expect(change(linked(one), linked(null))).toBe(swapped);
    expect(change(linked(one), linked(one, "guide", "All of it"))).toBe(swapped);
    // The link is the same: only the word added to its text is new.
    expect(change(linked(one), linked(one, "guide again"))).toBe("Read our guide[+ again] before you come");
    const to = (id: string, title: string): JsonValue => ({ type: "paragraph", content: [{ type: "text", text: "Read our " }, { type: "text", text: "guide", marks: [{ type: "link", attrs: { kind: "internal", ref: { id, type: "article", sys: { title, url: null } } } }] }, { type: "text", text: " first now" }] });
    expect(change(to("a", "A"), to("b", "B"))).toBe("Read our [-guide][+guide] first now");
    // The same entry, renamed meanwhile, is the same link.
    expect(change(to("a", "A"), to("a", "B"))).toBe("Read our guide first now");
  });

  it("stays fast with long addresses on every word", () => {
    const words = (host: string): JsonValue => ({
      type: "paragraph",
      content: Array.from({ length: 450 }, (_, i) => ({ type: "text", text: `w${i % 9} `, marks: [{ type: "link", attrs: { kind: "external", href: `https://${host}/${"a".repeat(5_000)}${i % 3}` } }] })),
    });
    const started = performance.now();
    diffRichText(doc(words("example.org")), doc(words("example.net")));
    expect(performance.now() - started).toBeLessThan(5_000);
  });

  it("keeps line breaks as their own spans", () => {
    const withBreak: JsonValue = { type: "paragraph", content: [{ type: "text", text: "one two" }, { type: "hardBreak" }, { type: "text", text: "three" }] };
    const rows = diffRichText(doc(p("one two three")), doc(withBreak));
    expect(inline(rows[0])).toBe("one two[- ][+\n]three");
  });

  it("falls back to whole blocks beyond its limits", () => {
    const words = (n: number, w: string) => Array.from({ length: n }, (_, i) => `${w}${i % 7}`).join(" ");
    // Two long paragraphs that differ throughout: their middle is larger than a comparison may be.
    const big = diffRichText(doc(p(`start ${words(400, "a")} x end`)), doc(p(`start ${words(400, "b")} x end`)), { cells: 10_000, budget: 1_000_000 });
    expect(kinds(big)).toEqual(["removed", "added"]);
    // Many paired paragraphs: once the field's budget is spent, the rest are shown whole.
    const many = Array.from({ length: 20 }, (_, i) => i);
    const rows = diffRichText(doc(...many.map((i) => p(`para ${i} one two three`))), doc(...many.map((i) => p(`para ${i} one TWO three`))), { cells: 10_000, budget: 5 });
    expect(rows.filter((r) => r.kind === "edited").length).toBeGreaterThan(0);
    expect(rows.filter((r) => r.kind === "removed").length).toBeGreaterThan(0);
  });

  it("stays fast on adversarial sizes", () => {
    const n = 5_000;
    const before = doc(...Array.from({ length: n }, (_, i) => p(`block ${i} ${"word ".repeat(40)}`)));
    const after = doc(...Array.from({ length: n }, (_, i) => p(`block ${n - i} ${"other ".repeat(40)}`)));
    const started = performance.now();
    const rows = diffRichText(before, after);
    expect(rows.length).toBeGreaterThan(0);
    // One paragraph of 20 000 words against another of as many, differing throughout.
    const long = (w: string) => doc(p(Array.from({ length: 20_000 }, (_, i) => `${w}${i}`).join(" ")));
    expect(kinds(diffRichText(long("a"), long("b")))).toEqual(["removed", "added"]);
    // A small change in a very long paragraph is still diffed: the common start and end cost nothing.
    const text = Array.from({ length: 20_000 }, (_, i) => `w${i}`);
    const changed = [...text];
    changed[10_000] = "CHANGED";
    expect(kinds(diffRichText(doc(p(text.join(" "))), doc(p(changed.join(" ")))))).toEqual(["edited"]);
    expect(performance.now() - started).toBeLessThan(3_000);
  });
});

describe("lcsWithin", () => {
  it("matches the common start and end and the longest run between", () => {
    expect(lcsWithin(["a", "b", "x", "c", "d"], ["a", "b", "c", "y", "d"])).toEqual([
      [0, 0],
      [1, 1],
      [3, 2],
      [4, 4],
    ]);
    expect(lcsWithin(["a", "x"], ["a", "y"], 0)).toBeNull();
    expect(lcsWithin(["a"], ["a"], 0)).toEqual([[0, 0]]);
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
