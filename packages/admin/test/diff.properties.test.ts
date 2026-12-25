// Property test of rich-text diffs (docs/spec/13-admin.md#comparing-on-the-pages-m24): from the rows `diffRichText`
// renders, the before and after text of paragraphs, lists and tables can always be rebuilt from the spans alone.
// A kept run between edits that isn't emitted on its own side loses words (the fold bug); seeded by
// ARONIA_PROPERTY_SEED, longer with ARONIA_PROPERTY_ITERATIONS.
import fc from "fast-check";
import { describe, expect, it } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { canonical, diffRichText, type InlineSpan, type RichBlock, type RichTextRow, type TableRowDiff } from "../src/model/diff.js";

const WORDS = ["a", "b", "c", "d", "never", "deletes", "files", "the", "host"];

type Spec =
  | { type: "paragraph"; text: string }
  | { type: "heading"; level: number; text: string }
  | { type: "list"; items: string[] }
  | { type: "table"; rows: string[][] };

const wordsArb = fc.array(fc.constantFrom(...WORDS), { minLength: 1, maxLength: 8 }).map((w) => w.join(" "));
const blockArb: fc.Arbitrary<Spec> = fc.oneof(
  wordsArb.map((text): Spec => ({ type: "paragraph", text })),
  fc.tuple(fc.integer({ min: 2, max: 3 }), wordsArb).map(([level, text]): Spec => ({ type: "heading", level, text })),
  fc.array(wordsArb, { minLength: 1, maxLength: 3 }).map((items): Spec => ({ type: "list", items })),
  fc
    .tuple(fc.integer({ min: 1, max: 3 }), fc.integer({ min: 1, max: 4 }), fc.array(wordsArb, { maxLength: 20 }))
    .map(([columns, rows, words]) => ({
      type: "table" as const,
      rows: Array.from({ length: rows }, (_, r) => Array.from({ length: columns }, (_, c) => words[(r * columns + c) % Math.max(1, words.length)] ?? "cell")),
    })),
);

const toBlock = (spec: Spec): JsonValue => {
  const p = (text: string): JsonValue => ({ type: "paragraph", content: [{ type: "text", text }] });
  switch (spec.type) {
    case "paragraph":
      return p(spec.text);
    case "heading":
      return { type: "heading", attrs: { level: spec.level }, content: [{ type: "text", text: spec.text }] };
    case "list":
      return { type: "bulletList", content: spec.items.map((text) => ({ type: "listItem", content: [p(text)] })) };
    case "table":
      return {
        type: "table",
        content: spec.rows.map((row, r) => ({
          type: "tableRow",
          content: row.map((text) => ({ type: r === 0 ? "tableHeader" : "tableCell", content: [p(text)] })),
        })),
      };
  }
};
const toDoc = (blocks: readonly Spec[]): JsonValue => ({ type: "doc", attrs: { schemaVersion: 1 }, content: blocks.map(toBlock) });

interface TextNode {
  type: "text";
  text: string;
}

function textNodes(value: unknown, into: TextNode[]): TextNode[] {
  if (Array.isArray(value)) {
    for (const item of value) textNodes(item, into);
  } else if (typeof value === "object" && value !== null) {
    const obj = value as { type?: unknown; text?: unknown };
    if (obj.type === "text" && typeof obj.text === "string") into.push(obj as TextNode);
    else for (const [key, v] of Object.entries(value)) if (key !== "attrs") textNodes(v, into);
  }
  return into;
}

interface Edit {
  text: number;
  op: number;
  at: number;
  word: string;
}

function applyEdits(doc: JsonValue, edits: readonly Edit[]): void {
  const nodes = textNodes(doc, []);
  for (const edit of edits) {
    if (nodes.length === 0) break;
    const node = nodes[edit.text % nodes.length]!;
    const words = node.text.length === 0 ? [] : node.text.split(" ");
    if (edit.op === 0) {
      if (words.length === 0) words.push(edit.word);
      else words[edit.at % words.length] = edit.word;
    } else if (edit.op === 1) {
      if (words.length > 1) words.splice(edit.at % words.length, 1);
      else words[0] = edit.word;
    } else if (edit.op === 2) {
      words.splice(edit.at % (words.length + 1), 0, edit.word);
    } else if (edit.op === 3) {
      if (words.length === 0) words.push(edit.word);
      else words[words.length - 1] = `${words[edit.at % words.length] ?? "x"} ${edit.word}`;
    } else {
      // Add a link, or change the target of an existing one: the same words in a different link.
      const linked = node as TextNode & { marks?: JsonValue[] };
      const marks = linked.marks ?? [];
      const at = marks.findIndex((m) => typeof m === "object" && m !== null && (m as { type?: unknown }).type === "link");
      const target = `/link/${edit.word}`;
      if (at >= 0) {
        const mark = marks[at] as { attrs?: { kind?: unknown } };
        marks[at] = {
          type: "link",
          attrs: mark.attrs?.kind === "internal" ? { kind: "internal", ref: { id: "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", type: "page" }, query: `to=${edit.word}` } : { kind: "external", href: target },
        };
      } else {
        marks.push({ type: "link", attrs: { kind: "external", href: target } });
        linked.marks = marks;
      }
      continue;
    }
    node.text = words.join(" ");
  }
}

// ---- Rebuilding both sides from the rows the diff renders.

function rawText(value: unknown): string {
  if (Array.isArray(value)) return value.map(rawText).join("");
  if (typeof value !== "object" || value === null) return "";
  const obj = value as { type?: unknown; text?: unknown; content?: unknown };
  if (obj.type === "text") return typeof obj.text === "string" ? obj.text : "";
  if (obj.type === "hardBreak") return "";
  return obj.content === undefined ? "" : rawText(obj.content);
}

const blockPrefix = (block: { type?: unknown; attrs?: unknown }): string => `${String(block.type)}:${canonical((block.attrs ?? null) as JsonValue)}:`;

function encodeBlock(block: RichBlock): string {
  const node = block as unknown as { type: string; attrs?: unknown; content?: unknown };
  if (node.type === "table") {
    const rows = ((node.content ?? []) as { content?: unknown[] }[]).map((row) => (row.content ?? []).map((cell) => rawText((cell as { content?: unknown }).content)).join("\t"));
    return `${blockPrefix(node)}T[${rows.join(";")}]`;
  }
  if (node.type === "bulletList" || node.type === "orderedList") {
    const items = ((node.content ?? []) as { content?: unknown }[]).map((item) => rawText(item));
    return `${blockPrefix(node)}L[${items.join("\t")}]`;
  }
  return `${blockPrefix(node)}${rawText(node)}`;
}

function spansText(spans: readonly InlineSpan[], side: "before" | "after"): string {
  return spans.filter((s) => s.op === "same" || (side === "before" ? s.op === "del" : s.op === "ins")).map((s) => s.text).join("");
}

function tableRowText(row: TableRowDiff, side: "before" | "after"): string | null {
  if (row.kind === "removed") return side === "before" ? (row.row.content ?? []).map((cell) => rawText(cell.content)).join("\t") : null;
  if (row.kind === "added") return side === "after" ? (row.row.content ?? []).map((cell) => rawText(cell.content)).join("\t") : null;
  if (row.kind === "same") return (row[side].content ?? []).map((cell) => rawText(cell.content)).join("\t");
  const cells: string[] = [];
  for (const cell of row.cells) {
    if (cell.kind === "same") cells.push(rawText(cell[side].content));
    else if (cell.kind === "removed") {
      if (side === "before") cells.push(rawText(cell.cell.content));
    } else if (cell.kind === "added") {
      if (side === "after") cells.push(rawText(cell.cell.content));
    } else cells.push(spansText(cell.spans, side));
  }
  return cells.join("\t");
}

function encodeRows(rows: readonly RichTextRow[], side: "before" | "after"): string {
  const out: string[] = [];
  for (const row of rows) {
    if (row.kind === "same") for (const block of row.blocks) out.push(encodeBlock(block));
    else if (row.kind === "removed") {
      if (side === "before") out.push(encodeBlock(row.block));
    } else if (row.kind === "added") {
      if (side === "after") out.push(encodeBlock(row.block));
    } else if (row.kind === "edited") {
      const block = side === "before" ? row.before : row.after;
      out.push(`${blockPrefix(block)}${spansText(row.spans, side)}`);
    } else if (row.kind === "list") {
      const items: string[] = [];
      for (const item of row.items) {
        if (item.kind === "same") items.push(rawText(item[side]));
        else if (item.kind === "edited") items.push(spansText(item.spans, side));
        else if (item.kind === "removed") {
          if (side === "before") items.push(rawText(item.item));
        } else if (side === "after") items.push(rawText(item.item));
      }
      out.push(`${blockPrefix(row[side])}L[${items.join("\t")}]`);
    } else {
      const tableRows: string[] = [];
      for (const r of row.rows) {
        const text = tableRowText(r, side);
        if (text !== null) tableRows.push(text);
      }
      out.push(`${blockPrefix(row[side])}T[${tableRows.join(";")}]`);
    }
  }
  return out.join("\n");
}

function encodeDoc(doc: JsonValue): string {
  return ((doc as unknown as { content: RichBlock[] }).content).map(encodeBlock).join("\n");
}

const editsArb = fc.array(
  fc.record({
    text: fc.nat(30),
    op: fc.integer({ min: 0, max: 4 }),
    at: fc.nat(12),
    word: fc.constantFrom(...WORDS),
  }),
  { maxLength: 10 },
);

const seed = process.env["ARONIA_PROPERTY_SEED"] ? Number(process.env["ARONIA_PROPERTY_SEED"]) : undefined;
const iterations = Number(process.env["ARONIA_PROPERTY_ITERATIONS"] ?? "") || 500;

describe("rich-text diff reconstruction (property)", () => {
  it("rebuilds both the before and the after text from the rendered rows", () => {
    fc.assert(
      fc.property(
        fc.array(blockArb, { minLength: 1, maxLength: 4 }),
        editsArb,
        fc.option(blockArb),
        fc.boolean(),
        (base, edits, extra, drop) => {
          const before = toDoc(drop && base.length > 1 ? base.slice(0, -1) : base);
          const after = structuredClone(before);
          applyEdits(after, edits);
          if (extra !== null) ((after as { content: JsonValue[] }).content).push(toBlock(extra));
          const rows = diffRichText(before, after);
          expect(encodeRows(rows, "before")).toBe(encodeDoc(before));
          expect(encodeRows(rows, "after")).toBe(encodeDoc(after));
        },
      ),
      { numRuns: iterations, ...(seed !== undefined ? { seed } : {}) },
    );
  });
});
// ---- "Hides nothing": whenever either side of a block differs, the rows show a mark or note.

type HideMark = "plain" | "bold" | "italic" | "linkA" | "linkB";

const hideInlineArb = fc
  .array(fc.tuple(fc.constantFrom(...WORDS), fc.constantFrom<HideMark>("plain", "bold", "italic", "linkA", "linkB"), fc.boolean()), { minLength: 1, maxLength: 5 })
  .map((parts): JsonValue[] =>
    parts.flatMap(([word, mark, lineBreak], i) => {
      const marks =
        mark === "plain"
          ? undefined
          : mark === "bold"
            ? ([{ type: "bold" }] as JsonValue[])
            : mark === "italic"
              ? ([{ type: "italic" }] as JsonValue[])
              : ([{ type: "link", attrs: { kind: "external", href: mark === "linkA" ? "/a" : "/b" } }] as JsonValue[]);
      return [...(lineBreak && i > 0 ? [{ type: "hardBreak" } as JsonValue] : []), { type: "text", text: `${word} `, ...(marks ? { marks } : {}) } as JsonValue];
    }),
  );

const hideParagraphArb: fc.Arbitrary<JsonValue> = hideInlineArb.map((content) => ({ type: "paragraph", content }));
const hideHeadingArb: fc.Arbitrary<JsonValue> = hideInlineArb.map((content) => ({ type: "heading", attrs: { level: 2 }, content }));
const hideListArb: fc.Arbitrary<JsonValue> = fc
  .tuple(fc.constantFrom("bulletList", "orderedList"), fc.array(hideParagraphArb, { minLength: 1, maxLength: 3 }))
  .map(([type, items]) => ({ type, content: items.map((block) => ({ type: "listItem", content: [block] })) }));
const hideTableArb: fc.Arbitrary<JsonValue> = fc
  .tuple(fc.integer({ min: 1, max: 3 }), fc.integer({ min: 1, max: 3 }), fc.constantFrom("paragraph", "heading"))
  .chain(([columns, rows, kind]) =>
    fc.array(fc.oneof(hideParagraphArb, hideHeadingArb), { minLength: rows * columns, maxLength: rows * columns }).map((cells): JsonValue => ({
      type: "table",
      content: Array.from({ length: rows }, (_, r) => ({
        type: "tableRow",
        content: Array.from({ length: columns }, (_, c) => {
          const content = ((cells[r * columns + c] as { content?: JsonValue[] }).content ?? []) as JsonValue[];
          const block: JsonValue = kind === "heading" ? { type: "heading", attrs: { level: 3 }, content } : { type: "paragraph", content };
          return { type: r === 0 ? "tableHeader" : "tableCell", content: [block] };
        }),
      })),
    })),
  );
const hideBlockArb = fc.oneof(hideParagraphArb, hideHeadingArb, hideListArb, hideTableArb);

function inlineContainers(value: unknown, into: JsonValue[][] = []): JsonValue[][] {
  if (Array.isArray(value)) {
    if (value.every((n) => typeof n === "object" && n !== null && ((n as { type?: unknown }).type === "text" || (n as { type?: unknown }).type === "hardBreak"))) into.push(value as JsonValue[]);
    for (const item of value) inlineContainers(item, into);
  } else if (typeof value === "object" && value !== null) {
    for (const [key, child] of Object.entries(value)) if (key !== "attrs") inlineContainers(child, into);
  }
  return into;
}

function textBlockNodes(value: unknown, into: { type: string; attrs?: JsonValue; content: JsonValue[] }[] = []): { type: string; attrs?: JsonValue; content: JsonValue[] }[] {
  if (Array.isArray(value)) {
    for (const item of value) textBlockNodes(item, into);
  } else if (typeof value === "object" && value !== null) {
    const obj = value as { type?: unknown; attrs?: unknown; content?: unknown };
    if ((obj.type === "paragraph" || obj.type === "heading") && Array.isArray(obj.content)) {
      const attrs = obj.type === "heading" ? ((obj.attrs as JsonValue | undefined) ?? { level: 2 }) : (obj.attrs as JsonValue | undefined);
      into.push({ type: obj.type, ...(attrs !== undefined ? { attrs } : {}), content: obj.content as JsonValue[] });
    } else for (const [key, child] of Object.entries(value)) if (key !== "attrs") textBlockNodes(child, into);
  }
  return into;
}

const visibleSpans = (spans: readonly InlineSpan[]): boolean => spans.some((span) => (span.changes?.length ?? 0) > 0 || span.op !== "same");


/** A value with its texts as they read: empty ones left out, and neighbours with the same marks as one. How a text is split shows nowhere. */
function joined(value: JsonValue): JsonValue {
  if (Array.isArray(value)) {
    const out: JsonValue[] = [];
    for (const item of value.map(joined)) {
      const last = out.at(-1);
      if (isText(item)) {
        if (item.text === "") continue;
        if (last !== undefined && isText(last) && canonical(last["marks"] ?? []) === canonical(item["marks"] ?? [])) {
          out[out.length - 1] = { ...last, text: last.text + item.text };
          continue;
        }
      }
      out.push(item);
    }
    return out;
  }
  if (typeof value === "object" && value !== null) return Object.fromEntries(Object.entries(value).map(([key, v]) => [key, joined(v as JsonValue)]));
  return value;
}

const isText = (value: JsonValue): value is { [key: string]: JsonValue } & { text: string } =>
  typeof value === "object" && value !== null && !Array.isArray(value) && value["type"] === "text" && typeof value["text"] === "string";

describe("rich-text diff visibility (property)", () => {
  it("hides nothing: when a block, cell, item or row differs, the rendered rows carry a visible mark or note", () => {
    fc.assert(
      fc.property(
        fc.array(hideBlockArb, { minLength: 1, maxLength: 3 }),
        editsArb,
        fc.integer({ min: 0, max: 5 }),
        fc.integer({ min: 0, max: 5 }),
        fc.integer({ min: 0, max: 8 }),
        (base, edits, breakPick, blockPick, markPick) => {
          const a = { type: "doc", attrs: { schemaVersion: 1 }, content: base } as JsonValue;
          const after = structuredClone(a);
          applyEdits(after, edits);
          // Toggle a line break in a paragraph or heading (including list items and table cells).
          const containers = inlineContainers(after);
          const container = containers[breakPick % containers.length];
          if (container) {
            const at = container.findIndex((n) => (n as { type?: unknown }).type === "hardBreak");
            if (at >= 0) container.splice(at, 1);
            else container.splice(Math.min(1, container.length), 0, { type: "hardBreak" } as JsonValue);
          }
          // Change one text block's type (paragraph ↔ heading) without changing its words.
          const blocks = textBlockNodes(after);
          const block = blocks[blockPick % blocks.length];
          if (block) {
            if (block.type === "paragraph") {
              block.type = "heading";
              block.attrs = { level: 2 };
            } else {
              block.type = "paragraph";
              delete (block as { attrs?: JsonValue }).attrs;
            }
          }
          // Flip formatting or a link target on one kept text node.
          const nodes = textNodes(after, []);
          const node = nodes[markPick % nodes.length];
          if (node) {
            const variant = markPick % 4;
            const withMarks = node as TextNode & { marks?: JsonValue[] };
            if (variant === 0) withMarks.marks = [{ type: "bold" }];
            else if (variant === 1) withMarks.marks = [{ type: "italic" }];
            else if (variant === 2) withMarks.marks = [{ type: "link", attrs: { kind: "external", href: "/a" } }];
            else withMarks.marks = [{ type: "link", attrs: { kind: "external", href: "/b" } }];
          }
          const canon = (value: unknown) => canonical(joined(value as JsonValue));
          const rows = diffRichText(a, after);
          for (const row of rows) {
            if (row.kind === "same") {
              // Same rows are matched by canonical JSON on both sides.
            } else if (row.kind === "edited") {
              if (canon(row.before) !== canon(row.after)) expect(visibleSpans(row.spans), JSON.stringify([row.before, row.after, row.spans])).toBe(true);
            } else if (row.kind === "table") {
              for (const r of row.rows) {
                if (r.kind === "same") {
                  expect(canon(r.before)).toBe(canon(r.after));
                } else if (r.kind === "edited") {
                  let visible = false;
                  for (const cell of r.cells) {
                    if (cell.kind === "same") expect(canon(cell.before)).toBe(canon(cell.after));
                    else if (cell.kind === "edited") {
                      if (visibleSpans(cell.spans)) visible = true;
                      if (canon(cell.before) !== canon(cell.after)) expect(visibleSpans(cell.spans), JSON.stringify(cell)).toBe(true);
                    } else visible = true;
                  }
                  if (canon(r.before) !== canon(r.after)) expect(visible, JSON.stringify(r)).toBe(true);
                }
              }
            } else if (row.kind === "list") {
              let visible = false;
              for (const item of row.items) {
                if (item.kind === "same") expect(canon(item.before)).toBe(canon(item.after));
                else if (item.kind === "edited") {
                  if (visibleSpans(item.spans)) visible = true;
                  if (canon(item.before) !== canon(item.after)) expect(visibleSpans(item.spans), JSON.stringify(item)).toBe(true);
                } else visible = true;
              }
              if (canon(row.before) !== canon(row.after)) expect(visible, JSON.stringify(row)).toBe(true);
            }
          }
          if (canon(a) !== canon(after)) expect(rows.some((r) => r.kind !== "same"), JSON.stringify([a, after])).toBe(true);
        },
      ),
      { numRuns: iterations, ...(seed !== undefined ? { seed } : {}) },
    );
  });
});
