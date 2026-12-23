// What a reviewer sees in a field's change, worked out without rendering: which kind of value it is (from the
// content model when the manifest names the field, else from its shape), which top-level rich-text blocks changed,
// which components (by key) were added, removed, changed or moved, and which entries it references.
import type { JsonValue } from "@aronia-cms/client";
import type { BlockNode, ComponentLike, ComponentNode, Mark, RichText, TableCellNode, TableHeaderNode, TableNode, TableRowNode } from "@aronia-cms/richtext";

export type JsonObject = { [key: string]: JsonValue };

export function isObject(value: JsonValue | undefined): value is JsonObject {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** A field as the manifest (schema.get) describes it: only what the review page reads. */
export interface FieldInfo {
  key: string;
  kind: string;
  /** Its label in the UI language (the manifest's translation, else its [Display] name), or null for none. */
  name: string | null;
}

/** The content model, as far as the review page needs it: each type's fields and label. */
export interface ModelInfo {
  types: Map<string, { name: string; fields: Map<string, FieldInfo> }>;
}

/** The manifest's label translations for a language (`labels: { "{language}": { "{key}": "…" } }`). */
function labelsFor(manifest: JsonValue | undefined, language: string | undefined): JsonObject {
  if (language === undefined || !isObject(manifest) || !isObject(manifest["labels"])) return {};
  const forLanguage = manifest["labels"][language];
  return isObject(forLanguage) ? forLanguage : {};
}

function str(value: JsonValue | undefined): string | null {
  return typeof value === "string" && value.length > 0 ? value : null;
}

/**
 * Reads schema.get's manifest defensively (it is open JSON in the API), with labels in `language`: a type's is the
 * manifest's translation (`labels.{language}.{type}`), else its `label` ([Display]), else its `name`, else its key; a
 * field's is `labels.{language}.{type}.{field}`, else its `label`, else none.
 */
export function readModel(manifest: JsonValue | undefined, language?: string): ModelInfo {
  const labels = labelsFor(manifest, language);
  const types = new Map<string, { name: string; fields: Map<string, FieldInfo> }>();
  const list = isObject(manifest) && Array.isArray(manifest["types"]) ? manifest["types"] : [];
  for (const t of list) {
    if (!isObject(t) || typeof t["key"] !== "string") continue;
    const typeKey = t["key"];
    const fields = new Map<string, FieldInfo>();
    for (const f of Array.isArray(t["fields"]) ? t["fields"] : []) {
      if (isObject(f) && typeof f["key"] === "string" && typeof f["kind"] === "string") {
        fields.set(f["key"], { key: f["key"], kind: f["kind"], name: str(labels[`${typeKey}.${f["key"]}`]) ?? str(f["label"]) });
      }
    }
    types.set(typeKey, { name: str(labels[typeKey]) ?? str(t["label"]) ?? str(t["name"]) ?? typeKey, fields });
  }
  return { types };
}

/**
 * A readable label for a field key the model gives no label: camelCase split into words, the first capitalised
 * (`publishedAt` → "Published at", `seoTitle` → "Seo title"). A path (`items[2].heading`, `seo.title`) stays as it is:
 * it names where in a value something changed, not a field.
 */
export function humanizeKey(key: string): string {
  if (!/^[A-Za-z][A-Za-z0-9]*$/.test(key)) return key;
  const words = key
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replace(/([A-Z]+)([A-Z][a-z])/g, "$1 $2")
    .split(" ")
    .map((w, i) => (i > 0 && !/^[A-Z0-9]{2,}$/.test(w) ? w.toLowerCase() : w));
  const first = words[0] ?? key;
  words[0] = first.charAt(0).toUpperCase() + first.slice(1);
  return words.join(" ");
}

export type ValueKind = "richText" | "ref" | "refs" | "components" | "text" | "empty" | "other";

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function isRichText(value: JsonValue | undefined): value is JsonObject & { type: "doc"; content: JsonValue[] } {
  return isObject(value) && value["type"] === "doc" && Array.isArray(value["content"]);
}

/** A reference as stored: `{ "id": "<uuid>", "type"?: … }`. */
export function isReference(value: JsonValue | undefined): value is JsonObject & { id: string } {
  return isObject(value) && typeof value["id"] === "string" && GUID.test(value["id"]);
}

/** A component in a list: `{ "key", "type", "fields" }` (or `"ref"` for a shared one). */
export function isComponentItem(value: JsonValue | undefined): value is JsonObject & { key: string; type: string } {
  return isObject(value) && typeof value["key"] === "string" && typeof value["type"] === "string";
}

/** Which kind of value a field holds: from its kind in the model when known, else from the values' shape. */
export function classify(kind: string | null, before: JsonValue, after: JsonValue): ValueKind {
  const values = [before, after].filter((v) => v !== null);
  if (values.length === 0) return "empty";
  switch (kind) {
    case "richText":
      return "richText";
    case "ref":
    case "asset":
      return "ref";
    case "refs":
      return "refs";
    case "components":
      return "components";
    case "text":
    case "slug":
      return "text";
  }
  if (values.every(isRichText)) return "richText";
  if (values.every(isReference)) return "ref";
  if (values.every((v) => Array.isArray(v) && v.every(isReference))) return "refs";
  if (values.every((v) => Array.isArray(v) && v.length > 0 && v.every(isComponentItem))) return "components";
  if (values.every((v) => typeof v === "string")) return "text";
  return "other";
}

/** JSON with its object keys sorted: equal values give equal text. */
export function canonical(value: JsonValue | undefined): string {
  if (value === undefined) return "undefined";
  if (Array.isArray(value)) return `[${value.map(canonical).join(",")}]`;
  if (isObject(value)) {
    return `{${Object.keys(value)
      .sort()
      .map((k) => `${JSON.stringify(k)}:${canonical(value[k])}`)
      .join(",")}}`;
  }
  return JSON.stringify(value);
}

export type RichBlock = BlockNode | ComponentNode<ComponentLike>;

/** One run of an inline diff: text kept, inserted or deleted, with the marks it has (the after side's for kept text). */
export interface InlineSpan {
  op: "same" | "ins" | "del";
  text: string;
  marks: readonly Mark[];
  /** A line break (`hardBreak`) rather than text. */
  hardBreak?: true;
}

/**
 * A rich-text change read top to bottom, in one column: runs of unchanged blocks (shown collapsed), blocks edited in
 * place (a removed block paired with the added block beside it, of the same type and attributes, diffed word by word),
 * and blocks removed or added whole.
 */
export type RichTextRow =
  | { kind: "same"; blocks: RichBlock[] }
  | { kind: "edited"; before: RichBlock; after: RichBlock; spans: InlineSpan[] }
  | { kind: "removed"; block: RichBlock }
  | { kind: "added"; block: RichBlock }
  | { kind: "table"; before: TableNode; after: TableNode; rows: TableRowDiff[] };

/** A table cell of a changed table row: a changed cell's words diffed, or a removed or added cell whole. */
export type TableCellDiff =
  | { kind: "same"; before: TableHeaderNode | TableCellNode; after: TableHeaderNode | TableCellNode }
  | { kind: "edited"; before: TableHeaderNode | TableCellNode; after: TableHeaderNode | TableCellNode; spans: InlineSpan[] }
  | { kind: "removed"; cell: TableHeaderNode | TableCellNode }
  | { kind: "added"; cell: TableHeaderNode | TableCellNode };

/** One row of a paired table: unchanged, changed in place cell by cell, removed or added. */
export type TableRowDiff =
  | { kind: "same"; before: TableRowNode; after: TableRowNode }
  | { kind: "edited"; before: TableRowNode; after: TableRowNode; cells: TableCellDiff[] }
  | { kind: "removed"; row: TableRowNode }
  | { kind: "added"; row: TableRowNode };

/**
 * How much comparing a rich-text change may cost, in cells of the longest-common-subsequence table (the lengths' product,
 * after the common start and end are taken off): per comparison, and for all of one field's word diffs together. Beyond
 * them blocks are shown whole, before and after, rather than diffed.
 */
export interface DiffLimits {
  cells: number;
  budget: number;
}

export const DIFF_LIMITS: DiffLimits = { cells: 250_000, budget: 2_000_000 };

/**
 * The longest common subsequence of two lists of keys, as index pairs. The common start and end are matched first (most
 * edits are local), and only the rest is compared cell by cell; when that is more than `cells`, null.
 */
export function lcsWithin(a: readonly string[], b: readonly string[], cells: number = Infinity, cost?: { cells: number }): [number, number][] | null {
  let start = 0;
  while (start < a.length && start < b.length && a[start] === b[start]) start++;
  let endA = a.length;
  let endB = b.length;
  while (endA > start && endB > start && a[endA - 1] === b[endB - 1]) {
    endA--;
    endB--;
  }
  const n = endA - start;
  const m = endB - start;
  if (n > 0 && m > 0 && n * m > cells) return null;
  if (cost) cost.cells += n * m;
  const pairs: [number, number][] = [];
  for (let i = 0; i < start; i++) pairs.push([i, i]);
  if (n > 0 && m > 0) {
    const width = m + 1;
    const table = new Uint32Array((n + 1) * width);
    for (let i = n - 1; i >= 0; i--) {
      for (let j = m - 1; j >= 0; j--) {
        table[i * width + j] = a[start + i] === b[start + j] ? table[(i + 1) * width + j + 1]! + 1 : Math.max(table[(i + 1) * width + j]!, table[i * width + j + 1]!);
      }
    }
    let i = 0;
    let j = 0;
    while (i < n && j < m) {
      if (a[start + i] === b[start + j]) {
        pairs.push([start + i, start + j]);
        i++;
        j++;
      } else if (table[(i + 1) * width + j]! >= table[i * width + j + 1]!) {
        i++;
      } else {
        j++;
      }
    }
  }
  for (let k = 0; k < a.length - endA; k++) pairs.push([endA + k, endB + k]);
  return pairs;
}

/** The longest common subsequence of two lists of keys, as index pairs (lists small enough to compare whole). */
function lcs(a: string[], b: string[]): [number, number][] {
  return lcsWithin(a, b) ?? [];
}

function blocksOf(value: JsonValue): RichBlock[] {
  return isRichText(value) ? (value as unknown as RichText<ComponentLike>).content : [];
}

const TEXT_BLOCKS = new Set(["paragraph", "heading", "codeBlock"]);

interface Token {
  text: string;
  marks: readonly Mark[];
  hardBreak?: true;
}

/** A text block's inline content as words and runs of space, each with its text node's marks (a token never spans two). */
function tokensOf(block: RichBlock): Token[] {
  const tokens: Token[] = [];
  const content = (block as { content?: JsonValue[] }).content ?? [];
  for (const node of content as unknown as ({ type: "text"; text: string; marks?: Mark[] } | { type: "hardBreak" })[]) {
    if (node.type === "hardBreak") tokens.push({ text: "\n", marks: [], hardBreak: true });
    else if (node.type === "text") for (const piece of node.text.split(/(\s+)/)) if (piece.length > 0) tokens.push({ text: piece, marks: node.marks ?? [] });
  }
  return tokens;
}

const tokenKey = (t: Token) => (t.hardBreak ? "\u0000br" : t.text);
const isWord = (t: Token) => !t.hardBreak && !/^\s+$/.test(t.text);

function pushSpan(spans: InlineSpan[], op: InlineSpan["op"], token: Token) {
  const last = spans[spans.length - 1];
  if (token.hardBreak) {
    spans.push({ op, text: "\n", marks: [], hardBreak: true });
    return;
  }
  if (last && !last.hardBreak && last.op === op && canonical(last.marks as unknown as JsonValue) === canonical(token.marks as unknown as JsonValue)) last.text += token.text;
  else spans.push({ op, text: token.text, marks: token.marks });
}

/** A token's step in an inline diff: kept, inserted or deleted. */
interface Step {
  op: "same" | "ins" | "del";
  token: Token;
}

function isWordToken(token: Token): boolean {
  return !token.hardBreak && !/^\s+$/.test(token.text);
}

/**
 * Turns a token-level alignment into spans, folding an unchanged run of fewer than 3 words between two edits into
 * the edit around it (so small gaps don't turn a sentence into confetti): a run between two deletions is deleted,
 * one between two insertions inserted, and one between a deletion and an insertion appears on both sides.
 */
function spansOf(steps: readonly Step[]): InlineSpan[] {
  interface Segment {
    kind: "same" | "edit";
    steps: Step[];
    words: number;
  }
  const segments: Segment[] = [];
  for (const step of steps) {
    const kind = step.op === "same" ? "same" : "edit";
    const last = segments[segments.length - 1];
    if (last && last.kind === kind) {
      last.steps.push(step);
      if (kind === "same" && isWordToken(step.token)) last.words++;
    } else segments.push({ kind, steps: [step], words: kind === "same" && isWordToken(step.token) ? 1 : 0 });
  }
  const fold = segments.map((seg, i) => seg.kind === "same" && seg.words < 3 && i > 0 && i < segments.length - 1 && segments[i - 1]!.kind === "edit" && segments[i + 1]!.kind === "edit");
  const spans: InlineSpan[] = [];
  let cluster: Step[] = [];
  const flush = () => {
    if (cluster.length === 0) return;
    const hasDel = cluster.some((s) => s.op === "del");
    const hasIns = cluster.some((s) => s.op === "ins");
    const emit = (op: "del" | "ins") => {
      for (const step of cluster) {
        if (step.op === op || (step.op === "same" && (op === "del" ? hasDel : hasIns))) pushSpan(spans, op, step.token);
      }
    };
    if (hasDel) emit("del");
    if (hasIns) emit("ins");
    cluster = [];
  };
  segments.forEach((seg, i) => {
    if (seg.kind === "same" && !fold[i]) {
      flush();
      for (const step of seg.steps) pushSpan(spans, "same", step.token);
      return;
    }
    for (const step of seg.steps) cluster.push(seg.kind === "same" ? { op: "same", token: step.token } : step);
  });
  flush();
  return spans;
}

function stepsOf(a: readonly Token[], b: readonly Token[], pairs: readonly [number, number][]): Step[] {
  const steps: Step[] = [];
  let i = 0;
  let j = 0;
  for (const [pi, pj] of [...pairs, [a.length, b.length] as [number, number]]) {
    while (i < pi) steps.push({ op: "del", token: a[i++]! });
    while (j < pj) steps.push({ op: "ins", token: b[j++]! });
    if (pi < a.length) {
      steps.push({ op: "same", token: b[pj]! });
      i++;
      j++;
    }
  }
  return steps;
}

interface WordDiff {
  spans: InlineSpan[];
  /** Words kept, and the most words either side has. */
  kept: number;
  words: number;
}

/**
 * A word diff of two token lists, or null when comparing them would cost more than `cells` or the remaining budget.
 * The cost is taken from `budget` when the comparison ran.
 */
function wordsOf(a: readonly Token[], b: readonly Token[], limits: DiffLimits, budget: { left: number }): WordDiff | null {
  const cost = { cells: 0 };
  const pairs = lcsWithin(a.map(tokenKey), b.map(tokenKey), Math.min(limits.cells, budget.left), cost);
  if (pairs === null) return null;
  budget.left -= cost.cells;
  return {
    spans: spansOf(stepsOf(a, b, pairs)),
    kept: pairs.filter(([i]) => isWord(a[i]!)).length,
    words: Math.max(a.filter(isWord).length, b.filter(isWord).length),
  };
}

/**
 * Two text blocks diffed word by word, or null when they aren't worth pairing (fewer than a third of the words kept)
 * or comparing them would cost more than `cells` (the cost is taken from `budget`).
 */
function diffWords(before: RichBlock, after: RichBlock, limits: DiffLimits, budget: { left: number }): InlineSpan[] | null {
  const diff = wordsOf(tokensOf(before), tokensOf(after), limits, budget);
  if (diff === null) return null;
  if (diff.words > 0 && diff.kept * 3 < diff.words) return null;
  return diff.spans;
}

type Cell = TableHeaderNode | TableCellNode;

function rowsOf(table: TableNode): TableRowNode[] {
  return Array.isArray(table.content) ? table.content.filter((row): row is TableRowNode => isObject(row as unknown as JsonValue) && (row as { type?: unknown }).type === "tableRow" && Array.isArray((row as { content?: unknown }).content)) : [];
}

function cellsOf(row: TableRowNode): Cell[] {
  return row.content.filter((cell): cell is Cell => isObject(cell as unknown as JsonValue) && ((cell as { type?: unknown }).type === "tableHeader" || (cell as { type?: unknown }).type === "tableCell"));
}

/** A cell's inline content (its text blocks' tokens, broken up between blocks), or null when it holds more than text blocks. */
function cellTokens(cell: Cell): Token[] | null {
  const content = (cell as unknown as { content?: JsonValue }).content;
  if (!Array.isArray(content)) return null;
  const tokens: Token[] = [];
  for (const block of content as unknown as RichBlock[]) {
    if (!block || !TEXT_BLOCKS.has(block.type)) return null;
    if (tokens.length > 0) tokens.push({ text: "\n", marks: [], hardBreak: true });
    tokens.push(...tokensOf(block));
  }
  return tokens;
}

function canonicalCell(cell: Cell): string {
  return canonical(cell as unknown as JsonValue);
}

type RowResult = TableRowDiff | null | "limit";

/** A changed row paired in place: each cell either unchanged or word-diffed; null when not similar enough, "limit" when a limit was hit. */
function diffRow(before: TableRowNode, after: TableRowNode, limits: DiffLimits, budget: { left: number }): RowResult {
  const a = cellsOf(before);
  const b = cellsOf(after);
  if (a.length !== b.length) return null;
  let kept = 0;
  let words = 0;
  const cells: TableCellDiff[] = [];
  for (let i = 0; i < a.length; i++) {
    const x = a[i]!;
    const y = b[i]!;
    if (canonicalCell(x) === canonicalCell(y)) {
      const tokens = cellTokens(y);
      const count = tokens ? tokens.filter(isWord).length : 0;
      kept += count;
      words += count;
      cells.push({ kind: "same", before: x, after: y });
      continue;
    }
    // A cell that isn't plain text blocks (or changed cell type or cell attributes) is shown as a changed row whole.
    if (x.type !== y.type || canonical(((x as unknown as { attrs?: JsonValue }).attrs ?? null) as JsonValue) !== canonical(((y as unknown as { attrs?: JsonValue }).attrs ?? null) as JsonValue)) return null;
    const ta = cellTokens(x);
    const tb = cellTokens(y);
    if (ta === null || tb === null) return null;
    const diff = wordsOf(ta, tb, limits, budget);
    if (diff === null) return "limit";
    kept += diff.kept;
    words += diff.words;
    cells.push({ kind: "edited", before: x, after: y, spans: diff.spans });
  }
  if (words > 0 && kept * 3 < words) return null;
  return { kind: "edited", before, after, cells };
}

/**
 * A removed and an added table diffed by row (LCS on rows), then unpaired rows paired in place when similar enough and
 * diffed cell by cell word by word. Null (fall back to whole tables) when the column count differs or a limit is hit.
 */
function diffTable(before: TableNode, after: TableNode, limits: DiffLimits, budget: { left: number }): TableRowDiff[] | null {
  const a = rowsOf(before);
  const b = rowsOf(after);
  const columns = cellsOf(a[0] ?? ({ content: [] } as unknown as TableRowNode)).length;
  if (columns === 0 || a.some((r) => cellsOf(r).length !== columns) || b.some((r) => cellsOf(r).length !== columns)) return null;
  // The rows' canonical forms include their cells (and attributes): equal rows are kept unchanged.
  const cost = { cells: 0 };
  const pairs = lcsWithin(a.map((r) => canonical(r as unknown as JsonValue)), b.map((r) => canonical(r as unknown as JsonValue)), Math.min(limits.cells, budget.left), cost);
  if (pairs === null) return null;
  budget.left -= cost.cells;
  const rows: TableRowDiff[] = [];
  let i = 0;
  let j = 0;
  for (const [pi, pj] of [...pairs, [a.length, b.length] as [number, number]]) {
    const removed = a.slice(i, pi);
    const added = b.slice(j, pj);
    const n = Math.max(removed.length, added.length);
    for (let k = 0; k < n; k++) {
      const r = removed[k];
      const d = added[k];
      if (r && d) {
        const paired = diffRow(r, d, limits, budget);
        if (paired === "limit") return null;
        if (paired !== null) rows.push(paired);
        else {
          rows.push({ kind: "removed", row: r });
          rows.push({ kind: "added", row: d });
        }
      } else if (r) rows.push({ kind: "removed", row: r });
      else if (d) rows.push({ kind: "added", row: d });
    }
    if (pi < a.length) rows.push({ kind: "same", before: a[pi]!, after: b[pj]! });
    i = pi + 1;
    j = pj + 1;
  }
  return rows;
}

/** Whether a removed and an added block can be shown as one edited in place: text blocks of one type and attributes. */
function pairable(before: RichBlock, after: RichBlock): boolean {
  if (before.type !== after.type || !TEXT_BLOCKS.has(before.type)) return false;
  const attrs = (block: RichBlock) => canonical(((block as { attrs?: JsonValue }).attrs ?? null) as JsonValue);
  return attrs(before) === attrs(after);
}

/**
 * A rich-text change in reading order: unchanged blocks in runs, each removed block paired with the added block at the
 * same place in the gap between unchanged ones (when they are text blocks of one type and keep a third of their words)
 * and diffed word by word, the rest removed or added whole. Bounded by `limits`: a longer gap is shown whole.
 */
export function diffRichText(before: JsonValue, after: JsonValue, limits: DiffLimits = DIFF_LIMITS): RichTextRow[] {
  const a = blocksOf(before);
  const b = blocksOf(after);
  const pairs = lcsWithin(
    a.map((n) => canonical(n as unknown as JsonValue)),
    b.map((n) => canonical(n as unknown as JsonValue)),
    limits.cells,
  ) ?? [];
  const budget = { left: limits.budget };
  const rows: RichTextRow[] = [];
  const same = (block: RichBlock) => {
    const last = rows[rows.length - 1];
    if (last?.kind === "same") last.blocks.push(block);
    else rows.push({ kind: "same", blocks: [block] });
  };
  let i = 0;
  let j = 0;
  for (const [pi, pj] of [...pairs, [a.length, b.length] as [number, number]]) {
    const removed = a.slice(i, pi);
    const added = b.slice(j, pj);
    const n = Math.max(removed.length, added.length);
    for (let k = 0; k < n; k++) {
      const r = removed[k];
      const d = added[k];
      if (r && d && r.type === "table" && d.type === "table") {
        const rowsDiff = diffTable(r as unknown as TableNode, d as unknown as TableNode, limits, budget);
        if (rowsDiff !== null) {
          rows.push({ kind: "table", before: r as unknown as TableNode, after: d as unknown as TableNode, rows: rowsDiff });
          continue;
        }
      }
      const spans = r && d && pairable(r, d) ? diffWords(r, d, limits, budget) : null;
      if (r && d && spans) rows.push({ kind: "edited", before: r, after: d, spans });
      else {
        if (r) rows.push({ kind: "removed", block: r });
        if (d) rows.push({ kind: "added", block: d });
      }
    }
    if (pi < a.length) same(b[pj]!);
    i = pi + 1;
    j = pj + 1;
  }
  return rows;
}

export type ComponentStatus = "same" | "added" | "removed" | "changed" | "moved";

export interface ComponentRow {
  key: string;
  type: string;
  status: ComponentStatus;
  before: JsonObject | null;
  after: JsonObject | null;
}

/** A component list's change by component key: each key added, removed, changed, moved (same content, new place) or the same. */
export function diffComponents(before: JsonValue, after: JsonValue): ComponentRow[] {
  const a = (Array.isArray(before) ? before : []).filter(isComponentItem);
  const b = (Array.isArray(after) ? after : []).filter(isComponentItem);
  const byKey = new Map(a.map((item, index) => [item.key, { item, index }]));
  const order = lcs(
    a.map((i) => i.key),
    b.map((i) => i.key),
  );
  const inPlace = new Set(order.map(([, j]) => b[j]!.key));
  const rows: ComponentRow[] = b.map((item) => {
    const old = byKey.get(item.key);
    if (!old) return { key: item.key, type: item.type, status: "added", before: null, after: item };
    const same = canonical(old.item) === canonical(item);
    return { key: item.key, type: item.type, status: !same ? "changed" : inPlace.has(item.key) ? "same" : "moved", before: old.item, after: item };
  });
  const kept = new Set(b.map((i) => i.key));
  for (const item of a) {
    if (!kept.has(item.key)) rows.push({ key: item.key, type: item.type, status: "removed", before: item, after: null });
  }
  return rows;
}

/** One change as changesets.diff and write results report it (by path, per component). */
export interface Change {
  path: string;
  before: JsonValue;
  after: JsonValue;
  component?: string | null;
}

/** A list's item in an order change: its key, its component type (none for a plain object), and the item itself. */
export interface OrderItem {
  key: string;
  type: string | null;
  value: JsonObject;
}

/** A change of one item of a keyed list (the innermost the path names): the item whole, or fields inside it. */
export interface ItemChanges {
  /** The item's path, e.g. `sections[k:7Hq2]` or `sections[k:faq].items[k:q1]`. */
  path: string;
  key: string;
  /** Where it is, below its top-level field: the list's path (`sections`, `sections[k:faq].items`). */
  list: string;
  type: string | null;
  status: "added" | "removed" | "replaced" | "changed";
  before: JsonValue;
  after: JsonValue;
  /** For a changed item: its fields' changes, by path inside the item (`headline`, `seo.title`). */
  fields: Change[];
}

/** A keyed list's order before and after, each item marked moved (out of the order the others kept), new or removed. */
export interface OrderChange {
  list: string;
  before: (OrderItem & { status: "same" | "moved" | "removed" })[];
  after: (OrderItem & { status: "same" | "moved" | "added" })[];
}

export type FieldRow = { kind: "item"; item: ItemChanges } | { kind: "order"; order: OrderChange } | { kind: "value"; change: Change; label: string };

/** A top-level field's changes: the field whole, or rows per component and order. */
export interface FieldChanges {
  field: string;
  whole: Change | null;
  rows: FieldRow[];
}

/** The top-level field a change's path starts with: `sections` for `sections[k:a].headline` or `sections#order`. */
export function topField(path: string): string {
  const end = path.search(/[.[#]/);
  return end < 0 ? path : path.slice(0, end);
}

const ORDER = "#order";
const ITEM_END = /\[k:([A-Za-z0-9_-]+)\]$/;

function readOrder(value: JsonValue): OrderItem[] {
  return (Array.isArray(value) ? value : []).flatMap((i) => (isObject(i) && typeof i["key"] === "string" ? [{ key: i["key"], type: typeof i["type"] === "string" ? i["type"] : null, value: i }] : []));
}

/** An order change's two sides, with the items that moved marked (those outside the longest run of kept items in order). */
export function readOrderChange(list: string, before: JsonValue, after: JsonValue): OrderChange {
  const a = readOrder(before);
  const b = readOrder(after);
  const inA = new Set(a.map((i) => i.key));
  const inB = new Set(b.map((i) => i.key));
  const keptA = a.filter((i) => inB.has(i.key)).map((i) => i.key);
  const keptB = b.filter((i) => inA.has(i.key)).map((i) => i.key);
  const inPlace = new Set(lcs(keptA, keptB).map(([i]) => keptA[i]!));
  return {
    list,
    before: a.map((i) => ({ ...i, status: !inB.has(i.key) ? "removed" : inPlace.has(i.key) ? "same" : "moved" })),
    after: b.map((i) => ({ ...i, status: !inA.has(i.key) ? "added" : inPlace.has(i.key) ? "same" : "moved" })),
  };
}

/**
 * A part's changes grouped for reading: per top-level field, in the order they came, either the field whole or its
 * rows: each keyed item (the innermost a path names) with its own changes, each list's order, and other nested values.
 */
export function groupChanges(changes: readonly Change[]): FieldChanges[] {
  const groups = new Map<string, FieldChanges>();
  const items = new Map<string, ItemChanges>();
  for (const change of changes) {
    const field = topField(change.path);
    let group = groups.get(field);
    if (!group) {
      group = { field, whole: null, rows: [] };
      groups.set(field, group);
    }
    if (change.path === field) {
      group.whole = change;
      continue;
    }
    if (change.path.endsWith(ORDER)) {
      const list = change.path.slice(0, -ORDER.length);
      group.rows.push({ kind: "order", order: readOrderChange(list, change.before, change.after) });
      continue;
    }
    const last = change.path.lastIndexOf("]");
    if (last < 0) {
      group.rows.push({ kind: "value", change, label: change.path });
      continue;
    }
    const itemPath = change.path.slice(0, last + 1);
    const match = ITEM_END.exec(itemPath);
    if (!match) {
      group.rows.push({ kind: "value", change, label: change.path });
      continue;
    }
    let item = items.get(itemPath);
    if (!item) {
      item = { path: itemPath, key: match[1]!, list: itemPath.slice(0, match.index), type: change.component ?? null, status: "changed", before: null, after: null, fields: [] };
      items.set(itemPath, item);
      group.rows.push({ kind: "item", item });
    }
    if (change.path === itemPath) {
      item.status = change.before === null ? "added" : change.after === null ? "removed" : "replaced";
      item.before = change.before;
      item.after = change.after;
      item.type = change.component ?? item.type;
    } else {
      // The rest of the path, inside the item: `headline`, `seo.title`.
      item.fields.push({ ...change, path: change.path.slice(last + 2) });
    }
  }
  return [...groups.values()];
}

/** Every entry id a value references (references, reference lists, components' and rich text's references, internal links), once each. */
export function referencedIds(value: JsonValue | undefined, into: Set<string> = new Set()): Set<string> {
  if (Array.isArray(value)) {
    for (const v of value) referencedIds(v, into);
  } else if (isObject(value)) {
    if (isReference(value)) into.add(value.id);
    if (typeof value["ref"] === "string" && GUID.test(value["ref"])) into.add(value["ref"]);
    for (const [k, v] of Object.entries(value)) {
      if (k !== "id") referencedIds(v, into);
    }
  }
  return into;
}

/** The message key for a structural change's kind, or null for one the page doesn't know. */
export function changeKey(kind: string): "change.move" | "change.unpublish" | "change.delete" | "change.restore" | "change.create" | "change.visibility" | null {
  switch (kind) {
    case "move":
      return "change.move";
    case "unpublish":
      return "change.unpublish";
    case "delete":
      return "change.delete";
    case "restore":
      return "change.restore";
    case "create":
      return "change.create";
    case "visibility":
      return "change.visibility";
    default:
      return null;
  }
}
