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
    } else {
      if (words.length === 0) words.push(edit.word);
      else words[words.length - 1] = `${words[edit.at % words.length] ?? "x"} ${edit.word}`;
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
    op: fc.integer({ min: 0, max: 3 }),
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
