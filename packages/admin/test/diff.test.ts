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
    expect(inline(rows[1])).toBe("The quick [-brown fox jumps][+red fox jumps high]");
  });

  it("keeps blocks whole when they share too few words, differ in type or attributes, or were only added", () => {
    expect(kinds(diffRichText(doc(p("Old sentence")), doc(p("New words entirely"))))).toEqual(["removed", "added"]);
    expect(kinds(diffRichText(doc(h(2, "Title")), doc(h(3, "Title"))))).toEqual(["removed", "added"]);
    expect(kinds(diffRichText(doc(p("Title")), doc(h(2, "Title"))))).toEqual(["removed", "added"]);
    expect(kinds(diffRichText(null, doc(p("Only"))))).toEqual(["added"]);
    expect(diffRichText(null, null)).toEqual([]);
  });

  it("marks kept words whose formatting changed, keeping the after side's marks and what they had before", () => {
    const bold: JsonValue = { type: "paragraph", content: [{ type: "text", text: "a b " }, { type: "text", text: "c", marks: [{ type: "bold" }] }] };
    const rows = diffRichText(doc(p("a b c")), doc(bold));
    expect(kinds(rows)).toEqual(["edited"]);
    const spans = rows[0]?.kind === "edited" ? rows[0].spans : [];
    expect(spans.every((s) => s.op === "same")).toBe(true);
    expect(spans.at(-1)).toMatchObject({ text: "c", marks: [{ type: "bold" }], changes: ["formatting"], beforeMarks: [] });
    expect(spans.slice(0, -1).every((s) => s.changes === undefined)).toBe(true);
  });

  it("keeps a word whose link now opens in a new tab, saying its link changed and keeping the old and new marks", () => {
    const link = (newTab: boolean): JsonValue => ({
      type: "paragraph",
      content: [{ type: "text", text: "Read our " }, { type: "text", text: "guide", marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com", ...(newTab ? { newTab: true } : {}) } }] }, { type: "text", text: " before you come" }],
    });
    const changed = diffRichText(doc(link(false)), doc(link(true)))[0];
    if (changed?.kind !== "edited") throw new Error("expected an edited paragraph");
    expect(changed.spans.filter((s) => s.op !== "same")).toEqual([]);
    expect(changed.spans.find((s) => s.text.trim() === "guide")).toMatchObject({
      op: "same",
      changes: ["link"],
      beforeMarks: [{ type: "link", attrs: { kind: "external", href: "https://example.com" } }],
      marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com", newTab: true } }],
    });
    expect(inline(diffRichText(doc(link(true)), doc(link(true)))[0])).toBe(inline(diffRichText(doc(link(false)), doc(link(false)))[0]));
  });

  it("keeps a word whose link was added, changed or removed, saying its link changed with its old and new marks", () => {
    const linked = (href: string | null, text = "guide", title?: string): JsonValue => ({
      type: "paragraph",
      content: [{ type: "text", text: "Read our " }, { type: "text", text, ...(href ? { marks: [{ type: "link", attrs: { kind: "external", href, ...(title ? { title } : {}) } }] } : {}) }, { type: "text", text: " before you come" }],
    });
    const [one, two] = ["https://example.org/guide", "https://example.net/guide"];
    const change = (before: JsonValue, after: JsonValue) => {
      const row = diffRichText(doc(before), doc(after))[0];
      if (row?.kind !== "edited") throw new Error("expected an edited paragraph");
      return row.spans;
    };
    const onlyLink = (spans: ReturnType<typeof change>, text = "guide") => spans.filter((s) => s.text.trim() === text);
    for (const [before, after] of [
      [linked(one), linked(two)],
      [linked(null), linked(two)],
      [linked(one), linked(null)],
      [linked(one), linked(one, "guide", "All of it")],
    ] as const) {
      const spans = change(before, after);
      const word = onlyLink(spans);
      expect(word).toHaveLength(1);
      expect(word[0]).toMatchObject({ op: "same", text: "guide", changes: ["link"] });
      const marksOf = (value: JsonValue) => ((value as { content: { marks?: JsonValue[] }[] }).content[1]?.marks ?? []);
      expect(word[0]!.beforeMarks).toEqual(marksOf(before));
      expect(word[0]!.marks).toEqual(marksOf(after));
      expect(spans.every((s) => s.op === "same")).toBe(true);
    }
    // The link is the same: only the word added to its text is new.
    expect(inline(diffRichText(doc(linked(one)), doc(linked(one, "guide again")))[0])).toBe("Read our guide[+ again] before you come");
    const to = (id: string, title: string): JsonValue => ({ type: "paragraph", content: [{ type: "text", text: "Read our " }, { type: "text", text: "guide", marks: [{ type: "link", attrs: { kind: "internal", ref: { id, type: "article", sys: { title, url: null } } } }] }, { type: "text", text: " first now" }] });
    expect(onlyLink(change(to("a", "A"), to("b", "B")))[0]).toMatchObject({ op: "same", changes: ["link"] });
    // The same entry, renamed meanwhile, is the same link.
    expect(change(to("a", "A"), to("a", "B")).every((s) => s.changes === undefined)).toBe(true);
  });

  it("keeps a changed link target with its old and new marks beside neighbouring word edits", () => {
    const linked = (href: string, first: string, last: string): JsonValue => ({
      type: "paragraph",
      content: [
        { type: "text", text: first },
        { type: "text", text: "a guide", marks: [{ type: "link", attrs: { kind: "external", href } }] },
        { type: "text", text: last },
      ],
    });
    const [oldHref, newHref] = ["https://example.org/old", "https://example.org/new"];
    const row = diffRichText(doc(linked(oldHref, "Start ", " for new readers")), doc(linked(newHref, "Begin ", " for old readers")))[0];
    if (row?.kind !== "edited") throw new Error("expected an edited paragraph");
    expect(row.spans.some((span) => span.op === "same" && span.text.includes("guide") && span.changes?.includes("link"))).toBe(true);
    const changed = row.spans.find((span) => span.text.includes("guide"))!;
    expect(changed.beforeMarks?.some((m) => m.type === "link" && m.attrs.kind === "external" && m.attrs.href === oldHref)).toBe(true);
    expect(changed.marks.some((m) => m.type === "link" && m.attrs.kind === "external" && m.attrs.href === newHref)).toBe(true);
  });

  it("[timing] stays fast with long addresses on every word", () => {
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

  it("[timing] stays bounded when words differ under many marks and long addresses", () => {
    const longHref = (salt: string) => `https://example.org/${salt}/${"a".repeat(80)}/${salt}`;
    const linked = (side: string): JsonValue =>
      doc(...Array.from({ length: 8 }, (_, q) => {
        const link = { type: "link", attrs: { kind: "external", href: `https://example.org/${side}` } };
        return { type: "paragraph", content: Array.from({ length: 240 }, (_, i) => ({ type: "text", text: `${side}${q}-${i} `, marks: [link] })) };
      }));
    const marked = (side: string): JsonValue =>
      doc(...Array.from({ length: 8 }, (_, q) => ({
        type: "paragraph",
        content: Array.from({ length: 240 }, (_, i) => ({
          type: "text",
          text: `${side}${q}-${i} `,
          marks: [
            { type: "link", attrs: { kind: "external", href: longHref(`${side}${q}-${i}`) } },
            { type: "bold" },
            { type: "italic" },
            { type: "underline" },
            { type: "strike" },
            { type: "code" },
          ],
        })),
      })));
    const started = performance.now();
    // Words differ throughout, so the equal-key shortcut does not apply and the mark comparison runs per cell.
    expect(diffRichText(linked("a"), linked("b")).length).toBeGreaterThan(0);
    expect(diffRichText(marked("a"), marked("b")).length).toBeGreaterThan(0);
    expect(performance.now() - started).toBeLessThan(3_000);
  });

  it("[timing] stays fast on adversarial sizes", () => {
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
    // A paragraph of thousands of runs whose marks all changed stays linear: each keeps its words and says what changed.
    const marked = (from: "bold" | "italic"): JsonValue =>
      doc({
        type: "paragraph",
        content: Array.from({ length: 10_000 }, (_, i) => ({ type: "text", text: `r${i} `, marks: [{ type: i % 2 === 0 ? from : from === "bold" ? "italic" : "bold" }] })),
      });
    const markedRows = diffRichText(marked("bold"), marked("italic"));
    expect(markedRows.map((r) => r.kind)).toEqual(["edited"]);
    expect(markedRows[0]?.kind === "edited" && markedRows[0].spans.length).toBeGreaterThan(1);
    expect(performance.now() - started).toBeLessThan(4_000);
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

  it("keeps the rows by identity and recomputes for cloned inputs", () => {
    const before = [{ key: "h1", type: "hero", fields: { heading: "Hi" } }];
    const after = [{ key: "h1", type: "hero", fields: { heading: "Hello" } }];
    const first = diffComponents(before, after);
    expect(diffComponents(before, after)).toBe(first);
    expect(diffComponents(structuredClone(before), structuredClone(after))).not.toBe(first);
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

describe("rich-text tables and short unchanged runs", () => {
  const cell = (type: "tableHeader" | "tableCell", text: string): JsonValue => ({ type, content: [p(text)] });
  const table = (rows: string[][], header = true): JsonValue => ({
    type: "table",
    content: rows.map((row, i) => ({ type: "tableRow", content: row.map((text) => cell(header && i === 0 ? "tableHeader" : "tableCell", text)) })),
  });

  it("pairs a removed and an added table by row, then diffs a changed cell word by word", () => {
    const before = doc(table([["Name", "Value"], ["Alpha", "One"], ["Beta", "Two"], ["Gamma", "Three"]]));
    const after = doc(table([["Name", "Value"], ["Alpha", "One"], ["Beta", "Two changed"], ["Gamma", "Three"]]));
    const rows = diffRichText(before, after);
    expect(rows.map((r) => r.kind)).toEqual(["table"]);
    const changed = rows[0]!.kind === "table" ? rows[0]! : null;
    expect(changed).not.toBeNull();
    expect(changed!.rows.map((r) => r.kind)).toEqual(["same", "same", "edited", "same"]);
    const edited = changed!.rows[2]!;
    if (edited.kind !== "edited") throw new Error("expected an edited row");
    expect(edited.cells.map((c) => c.kind)).toEqual(["same", "edited"]);
    const second = edited.cells[1]!;
    if (second.kind !== "edited") throw new Error("expected an edited cell");
    expect(second.spans.map((s) => `${s.op}:${s.text}`)).toEqual(["same:Two", "ins: changed"]);
    // Two changed cells in one edited row are diffed separately.
    const twoCells = diffRichText(doc(table([["A", "B"], ["one two", "three four"]])), doc(table([["A", "B"], ["one X", "three Y"]])));
    const row = twoCells[0]!.kind === "table" ? twoCells[0]!.rows[1]! : null;
    expect(row?.kind).toBe("edited");
    if (row?.kind !== "edited") throw new Error("expected an edited row");
    expect(row.cells.map((c) => c.kind)).toEqual(["edited", "edited"]);
  });

  it("pairs rows by similarity across a changed gap, so a row added above an edited one doesn't hide the edit", () => {
    const before = doc(table([["Name", "Value"], ["Alpha", "One"], ["Gamma", "Three"]]));
    const after = doc(table([["Name", "Value"], ["Inserted entirely new", "Unrelated words here"], ["Alpha", "One changed"], ["Gamma", "Three"]]));
    const rows = diffRichText(before, after);
    expect(rows.map((r) => r.kind)).toEqual(["table"]);
    const changed = rows[0]!.kind === "table" ? rows[0]! : null;
    expect(changed!.rows.map((r) => r.kind)).toEqual(["same", "added", "edited", "same"]);
    const edited = changed!.rows[2]!;
    if (edited.kind !== "edited") throw new Error("expected an edited row");
    expect(edited.cells.map((c) => c.kind)).toEqual(["same", "edited"]);
    const cell = edited.cells[1]!;
    if (cell.kind !== "edited") throw new Error("expected an edited cell");
    expect(cell.spans.map((s) => `${s.op}:${s.text}`)).toEqual(["same:One", "ins: changed"]);
  });

  it("folds unchanged rows into counts, keeping the header row shown", () => {
    const before = doc(table([["Name", "Value"], ["Alpha", "One"], ["Beta", "Two"], ["Gamma", "Three"]]));
    const after = doc(table([["Name", "Value"], ["Alpha", "One"], ["Beta", "Two"], ["Gamma", "Three changed"]]));
    const rows = diffRichText(before, after);
    const changed = rows[0]!.kind === "table" ? rows[0]! : null;
    expect(changed!.rows.map((r) => r.kind)).toEqual(["same", "same", "same", "edited"]);
  });

  it("pairs a small changed list by item and diffs a changed item's words; different lists stand whole", () => {
    const kinds = (rows: ReturnType<typeof diffRichText>) => rows.map((r) => (r.kind === "same" ? `same:${r.blocks.length}` : r.kind));
    const list = (type: "bulletList" | "orderedList", items: string[]): JsonValue => ({
      type,
      content: items.map((text) => ({ type: "listItem", content: [p(text)] })),
    });
    const rows = diffRichText(doc(list("bulletList", ["Alpha one", "Beta two", "Gamma three"])), doc(list("bulletList", ["Alpha one changed", "Beta two", "Delta four entire"])));
    expect(rows.map((r) => r.kind)).toEqual(["list"]);
    const changed = rows[0]!.kind === "list" ? rows[0]! : null;
    expect(changed!.items.map((i) => i.kind)).toEqual(["edited", "same", "removed", "added"]);
    const edited = changed!.items[0]!;
    if (edited.kind !== "edited") throw new Error("expected an edited item");
    expect(edited.spans.map((s) => `${s.op}:${s.text}`)).toEqual(["same:Alpha one", "ins: changed"]);
    // A different list type or an item that isn't one paragraph stands whole.
    expect(kinds(diffRichText(doc(list("bulletList", ["One two"])), doc(list("orderedList", ["One two"]))))).toEqual(["removed", "added"]);
    const nested: JsonValue = { type: "bulletList", content: [{ type: "listItem", content: [p("One"), p("Two")] }] };
    expect(kinds(diffRichText(doc(list("bulletList", ["One"])), doc(nested)))).toEqual(["removed", "added"]);
    // Lists larger than the pairing cap stand whole.
    const many = (extra: string) => doc(list("bulletList", [...Array.from({ length: 21 }, (_, i) => `Item ${i} same`), `Last ${extra}`]));
    expect(kinds(diffRichText(many("one"), many("two")))).toEqual(["removed", "added"]);
  });

  it("falls back to whole tables when the column count differs or a row changes too much", () => {
    const wrongColumns = diffRichText(doc(table([["A", "B"], ["one", "two"]])), doc(table([["A", "B", "C"], ["one", "two", "three"]])));
    expect(wrongColumns.map((r) => r.kind)).toEqual(["removed", "added"]);
    // A row whose words are nearly all new is a removed and an added row, inside the table's row diff.
    const rows = diffRichText(doc(table([["A", "B"], ["Old sentence one", "Two three four"]])), doc(table([["A", "B"], ["Completely new words here", "Five six seven"]])));
    const tableRow = rows[0]!.kind === "table" ? rows[0]! : null;
    expect(tableRow?.rows.map((r) => r.kind)).toEqual(["same", "removed", "added"]);
  });

  it("[timing] prepares rows and items once per gap and stays bounded on many similar rows and 100 lists of 20 items", () => {
    const cellRow = (r: number, c: number, w: number, salt: string) =>
      Array.from({ length: w }, (_, i) => (i === 0 ? `${salt}${r}-${c}` : `w${i}`)).join(" ");
    const manyRows = (salt: string) => doc({
      type: "table",
      content: Array.from({ length: 490 }, (_, r) => ({
        type: "tableRow",
        content: Array.from({ length: 4 }, (_, c) => ({ type: "tableCell", content: [p(cellRow(r, c, 30, salt))] })),
      })),
    });
    const list = (salt: string, n: number, w: number): JsonValue => ({
      type: "bulletList",
      content: Array.from({ length: n }, (_, r) => ({
        type: "listItem",
        content: [p(Array.from({ length: w }, (_, i) => (i === 0 ? `${salt}${r}` : `w${i}`)).join(" "))],
      })),
    });
    const manyLists = (salt: string) => doc(...Array.from({ length: 100 }, (_, i) => list(`${salt}${i}-`, 20, 100)));
    const started = performance.now();
    const rows = diffRichText(manyRows("a"), manyRows("b"));
    expect(rows.map((r) => r.kind)).toEqual(["table"]);
    const table = rows[0]!.kind === "table" ? rows[0]! : null;
    expect(table?.rows.every((r) => r.kind === "edited")).toBe(true);
    const lists = diffRichText(manyLists("a"), manyLists("b"));
    expect(lists.every((r) => r.kind === "list")).toBe(true);
    expect(performance.now() - started).toBeLessThan(6_000);
  });

  it("keeps the default rows by value identity for the change list and renderer, not for custom limits", () => {
    const a = doc(p("one two"));
    const b = doc(p("one three"));
    const first = diffRichText(a, b);
    expect(diffRichText(a, b)).toBe(first);
    expect(diffRichText(structuredClone(a), structuredClone(b))).not.toBe(first);
    expect(diffRichText(a, b, { cells: 250_000, budget: 2_000_000 })).not.toBe(first);
  });

  it("[timing] stays bounded and fast on adversarial tables, falling back to whole tables", () => {
    const n = 4_000;
    const big = (side: string) => doc(table(Array.from({ length: n }, (_, i) => [`cell ${i} ${"word ".repeat(20)}${side}`, "same"]), false));
    const started = performance.now();
    expect(diffRichText(big("a"), big("b"), { cells: 50_000, budget: 1_000_000 }).map((r) => r.kind)).toEqual(["removed", "added"]);
    // Huge changed cells: the word comparison exceeds its limits and the whole tables stand.
    const long = (w: string) => doc(table([["H"], [Array.from({ length: 5_000 }, (_, i) => `${w}${i}`).join(" ")]], false));
    expect(diffRichText(long("a"), long("b"), { cells: 50_000, budget: 1_000_000 }).map((r) => r.kind)).toEqual(["removed", "added"]);
    expect(performance.now() - started).toBeLessThan(3_000);
  });

  it("folds an unchanged run of fewer than three words between two edits into both sides, and leaves three words split", () => {
    const spans = (a: string, b: string) => {
      const rows = diffRichText(doc(p(a)), doc(p(b)));
      const row = rows[0];
      if (row?.kind !== "edited") throw new Error("expected an edited paragraph");
      return row.spans.map((s) => `${s.op}:${s.text}`).join("|");
    };
    // "c d" (two words) between the edits b→X and e→Y is folded into both sides.
    expect(spans("a b c d e f g", "a X c d Y f g")).toBe("same:a |del:b c d e|ins:X c d Y|same: f g");
    // Three words stay unchanged between the edits.
    const kept = spans("a b c d e f g", "a X c d e Y g");
    expect(kept).toContain("del:b");
    expect(kept).toContain("ins:X");
    expect(kept).toContain("same: c d e ");
  });

  it("keeps a short unchanged run between two deletions (or two insertions) on both sides, so no kept word is lost", () => {
    const rebuild = (a: string, b: string) => {
      const row = diffRichText(doc(p(a)), doc(p(b)))[0];
      if (row?.kind !== "edited") throw new Error("expected an edited paragraph");
      const before = row.spans.filter((s) => s.op !== "ins").map((s) => s.text).join("");
      const after = row.spans.filter((s) => s.op !== "del").map((s) => s.text).join("");
      return { before, after, spans: row.spans.map((s) => `${s.op}:${s.text}`).join("|") };
    };
    const result = rebuild("The host never deletes your old files after a restore.", "The host deletes files after a restore.");
    expect(result.before).toBe("The host never deletes your old files after a restore.");
    expect(result.after).toBe("The host deletes files after a restore.");
    expect(result.spans).not.toMatch(/del:[^|]*deletes/);
    // The same between two insertions: the kept word stays in After.
    const inserted = rebuild("a c e", "a b c d e");
    expect(inserted.before).toBe("a c e");
    expect(inserted.after).toBe("a b c d e");
  });
});
