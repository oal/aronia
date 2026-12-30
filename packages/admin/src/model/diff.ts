// What a reviewer sees in a field's change, worked out without rendering: which kind of value it is (from the
// content model when the manifest names the field, else from its shape), which top-level rich-text blocks changed,
// which components (by key) were added, removed, changed or moved, and which entries it references.
import type { JsonValue } from "@aronia-cms/client";
import type { BlockNode, BulletListNode, ComponentLike, ComponentNode, ListItemNode, Mark, OrderedListNode, RichText, TableCellNode, TableHeaderNode, TableNode, TableRowNode } from "@aronia-cms/richtext";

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

/** What changed about kept text without its words changing: its formatting or its link. */
export type InlineChange = "formatting" | "link";

/** One run of an inline diff: text kept, inserted or deleted, with the marks it has (the after side's for kept text). */
export interface InlineSpan {
  op: "same" | "ins" | "del";
  text: string;
  marks: readonly Mark[];
  /** Kept words whose formatting or link changed; the marks are the after side's. */
  changes?: readonly InlineChange[];
  /** The marks before the change, when `changes` is set (the before side's). */
  beforeMarks?: readonly Mark[];
  /** A line break (`hardBreak`) rather than text. */
  hardBreak?: true;
}

/**
 * A rich-text change read top to bottom, in one column: runs of unchanged blocks (shown collapsed), blocks edited in
 * place (a removed block paired with the added block beside it, of the same type and attributes, diffed word by word),
 * and blocks removed or added whole.
 */
export type ListBlock = BulletListNode | OrderedListNode;

/** One item of a paired list: kept, changed by word inside its paragraph, removed or added. */
export type ListItemDiff =
  | { kind: "same"; before: ListItemNode; after: ListItemNode }
  | { kind: "edited"; before: ListItemNode; after: ListItemNode; spans: InlineSpan[] }
  | { kind: "removed"; item: ListItemNode }
  | { kind: "added"; item: ListItemNode };

export type RichTextRow =
  | { kind: "same"; blocks: RichBlock[] }
  | { kind: "edited"; before: RichBlock; after: RichBlock; spans: InlineSpan[] }
  | { kind: "removed"; block: RichBlock }
  | { kind: "added"; block: RichBlock }
  | { kind: "table"; before: TableNode; after: TableNode; rows: TableRowDiff[] }
  | { kind: "list"; before: ListBlock; after: ListBlock; items: ListItemDiff[] };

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
export function lcsWithin(
  a: readonly string[],
  b: readonly string[],
  cells: number = Infinity,
  cost?: { cells: number },
  prefer?: (i: number, j: number) => boolean,
  weak?: (key: string) => boolean,
): [number, number][] | null {
  let start = 0;
  while (start < a.length && start < b.length && a[start] === b[start] && !(weak?.(a[start]!) && prefer && !prefer(start, start))) start++;
  let endA = a.length;
  let endB = b.length;
  while (
    endA > start &&
    endB > start &&
    a[endA - 1] === b[endB - 1] &&
    !(weak?.(a[endA - 1]!) && prefer && !prefer(endA - 1, endB - 1))
  ) {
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
    // A match counts more than any tie-break bonus, so the number of matches stays the LCS length, and `prefer`
    // chooses among equal keys (the same spaces in different marks, say).
    const unit = Math.min(n, m) + 1;
    const score = (i: number, j: number) => (prefer?.(start + i, start + j) ? 1 : 0);
    const table = new Uint32Array((n + 1) * width);
    for (let i = n - 1; i >= 0; i--) {
      for (let j = m - 1; j >= 0; j--) {
        let best = Math.max(table[(i + 1) * width + j]!, table[i * width + j + 1]!);
        if (a[start + i] === b[start + j]) best = Math.max(best, table[(i + 1) * width + j + 1]! + unit + score(i, j));
        table[i * width + j] = best;
      }
    }
    let i = 0;
    let j = 0;
    while (i < n && j < m) {
      const here = table[i * width + j]!;
      if (a[start + i] === b[start + j] && table[(i + 1) * width + j + 1]! + unit + score(i, j) === here) {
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

export type LinkMark = Extract<Mark, { type: "link" }>;

/** The link a text carries, or null. */
export function linkOf(marks: readonly Mark[]): LinkMark | null {
  return marks.find((m): m is LinkMark => m.type === "link") ?? null;
}

/** A link's identity: where it goes, its title and whether it opens in a new tab. Two texts are in one link, or a link unchanged, when it is the same (`""`: no link). */
export function linkKey(mark: LinkMark | null): string {
  if (mark === null) return "";
  const { attrs } = mark;
  return JSON.stringify([attrs.kind, ...(attrs.kind === "external" ? [attrs.href] : [attrs.ref.id, attrs.query ?? "", attrs.anchor ?? ""]), attrs.title ?? "", attrs.newTab === true]);
}

const TEXT_BLOCKS = new Set(["paragraph", "heading", "codeBlock"]);
/** A whitespace token's key starts with this, so equal keys can still be matched by their marks when a diff chooses. */
const SPACE_KEY = "\u0000s";
/** One frozen empty mark list, so every unmarked text and hard break interns through the same WeakMap key. */
const NO_MARKS: readonly Mark[] = Object.freeze([]);

interface Token {
  text: string;
  marks: readonly Mark[];
  /** Numbers for the token's full, formatting-only and link mark sets, so they compare without re-serialising. */
  markId: number;
  formatId: number;
  linkId: number;
  /** What it is matched by: its text, so a word keeps its place when only its marks or link changed. */
  key: string;
  /** A run of whitespace, as split out from its text node (its key is then `SPACE_KEY` + its text). */
  isSpace: boolean;
  hardBreak?: true;
}

interface MarkSetIds {
  markId: number;
  formatId: number;
  linkId: number;
}

/** One interning table for a diff: equal mark sets get the same numbers on both sides. */
interface MarkSets {
  forMarks(marks: readonly Mark[]): MarkSetIds;
}

/** A text block's inline content as words and runs of space, each with its text node's marks (a token never spans two). */
function tokensOf(block: RichBlock, sets: MarkSets): Token[] {
  const tokens: Token[] = [];
  const empty = sets.forMarks(NO_MARKS);
  const content = (block as { content?: JsonValue[] }).content ?? [];
  for (const node of content as unknown as ({ type: "text"; text: string; marks?: Mark[] } | { type: "hardBreak" })[]) {
    if (node.type === "hardBreak") tokens.push({ text: "\n", marks: NO_MARKS, ...empty, key: "\u0000br", isSpace: false, hardBreak: true });
    else if (node.type === "text") {
      const marks = node.marks !== undefined && node.marks.length > 0 ? node.marks : NO_MARKS;
      const ids = sets.forMarks(marks);
      // split with one capturing group puts every whitespace run at an odd index.
      const pieces = node.text.split(/(\s+)/);
      for (let i = 0; i < pieces.length; i++) {
        const piece = pieces[i]!;
        if (piece.length === 0) continue;
        const isSpace = (i & 1) === 1;
        tokens.push({ text: piece, marks, ...ids, key: isSpace ? `${SPACE_KEY}${piece}` : piece, isSpace });
      }
    }
  }
  return tokens;
}

const isWord = (t: Token) => !t.hardBreak && !t.isSpace;

/**
 * A mark's identity for comparing runs: a link by what it points at (its kind, target, query, anchor and title, not a
 * resolved URL or other read-time fields), every other mark by its own JSON. Marks are sorted by this key, so their
 * order in the stored array isn't a change.
 */
function markKey(mark: Mark): string {
  if (mark.type === "link") {
    const attrs = mark.attrs;
    if (attrs.kind === "internal") {
      const ref = typeof attrs.ref?.id === "string" ? attrs.ref.id : null;
      return canonical({ type: "link", kind: "internal", ref, query: attrs.query ?? null, anchor: attrs.anchor ?? null, title: attrs.title ?? null, newTab: attrs.newTab === true });
    }
    return canonical({ type: "link", kind: "external", href: attrs.href, title: attrs.title ?? null, newTab: attrs.newTab === true });
  }
  return canonical(mark as unknown as JsonValue);
}

/** One interning table per diff call: mark sets are serialised once, then compared as numbers throughout. */
function markSets(): MarkSets {
  const keysOfMark = new WeakMap<Mark, string>();
  const byFull = new Map<string, number>();
  const byFormat = new Map<string, number>();
  const byLink = new Map<string, number>();
  const byMarks = new WeakMap<readonly Mark[], MarkSetIds>();
  const keyOf = (mark: Mark): string => {
    let key = keysOfMark.get(mark);
    if (key === undefined) {
      key = markKey(mark);
      keysOfMark.set(mark, key);
    }
    return key;
  };
  const idOf = (ids: Map<string, number>, key: string): number => {
    let id = ids.get(key);
    if (id === undefined) {
      id = ids.size;
      ids.set(key, id);
    }
    return id;
  };
  const intern = (marks: readonly Mark[]): MarkSetIds => {
    const formatting = marks.filter((mark) => mark.type !== "link").map(keyOf).sort().join("\u0001");
    const full = marks.map(keyOf).sort().join("\u0001");
    const link = linkOf(marks);
    return { markId: idOf(byFull, full), formatId: idOf(byFormat, formatting), linkId: idOf(byLink, link === null ? "" : linkKey(link)) };
  };
  return {
    forMarks(marks) {
      const cached = byMarks.get(marks);
      if (cached !== undefined) return cached;
      const ids = intern(marks);
      byMarks.set(marks, ids);
      return ids;
    },
  };
}

/** What a kept word's marks changed: its formatting or its link (where it goes, its title and new-tab choice). */
function changesOfMarks(before: Token, after: Token): InlineChange[] {
  if (before.markId === after.markId) return [];
  const out: InlineChange[] = [];
  if (before.formatId !== after.formatId) out.push("formatting");
  if (before.linkId !== after.linkId) out.push("link");
  return out;
}

function sameChanges(a: readonly InlineChange[] | undefined, b: readonly InlineChange[] | undefined): boolean {
  if (a === undefined || a.length === 0) return b === undefined || b.length === 0;
  if (b === undefined || a.length !== b.length) return false;
  return a.every((change, i) => change === b[i]);
}

interface SpanMarks {
  marksId: number;
  beforeId: number;
}

function pushSpan(
  spans: InlineSpan[],
  spanMarks: SpanMarks[],
  op: InlineSpan["op"],
  token: Token,
  changes?: readonly InlineChange[],
  beforeMarks?: readonly Mark[],
  beforeMarkId?: number,
) {
  const last = spans[spans.length - 1];
  const changed = changes !== undefined && changes.length > 0 ? changes : undefined;
  if (token.hardBreak) {
    spans.push({ op, text: "\n", marks: NO_MARKS, hardBreak: true });
    spanMarks.push({ marksId: token.markId, beforeId: 0 });
    return;
  }
  const beforeId = changed !== undefined ? (beforeMarkId ?? 0) : 0;
  const lastMarks = spanMarks[spanMarks.length - 1];
  if (
    last &&
    lastMarks &&
    !last.hardBreak &&
    last.op === op &&
    lastMarks.marksId === token.markId &&
    sameChanges(last.changes, changed) &&
    lastMarks.beforeId === beforeId
  )
    last.text += token.text;
  else {
    spans.push({ op, text: token.text, marks: token.marks, ...(changed !== undefined ? { changes: changed, beforeMarks: beforeMarks ?? [] } : {}) });
    spanMarks.push({ marksId: token.markId, beforeId });
  }
}

/** A token's step in an inline diff: kept, inserted, deleted, or kept with different marks or link target. */
interface Step {
  op: "same" | "ins" | "del";
  token: Token;
  changes?: readonly InlineChange[];
  beforeMarks?: readonly Mark[];
  beforeMarkId?: number;
}

function isWordToken(token: Token): boolean {
  return !token.hardBreak && !token.isSpace;
}

/**
 * Turns a token-level alignment into spans. An unchanged run of fewer than 3 words between edits is folded into them
 * only when the edits around it include both a deletion and an insertion; the run then appears on both sides (in the
 * deletion and in the insertion), so both the before and the after text can be rebuilt. Between two deletions or two
 * insertions it stays `same`: folding it would lose words no edit inserted or deleted.
 */
function spansOf(steps: readonly Step[]): InlineSpan[] {
  interface Segment {
    kind: "same" | "edit" | "marks";
    steps: Step[];
    words: number;
  }
  const segments: Segment[] = [];
  for (const step of steps) {
    const kind = step.op === "same" && (step.changes === undefined || step.changes.length === 0) ? "same" : step.op === "same" ? "marks" : "edit";
    const last = segments[segments.length - 1];
    if (last && last.kind === kind && kind !== "marks") {
      last.steps.push(step);
      if (kind === "same" && isWordToken(step.token)) last.words++;
    } else segments.push({ kind, steps: [step], words: kind === "same" && isWordToken(step.token) ? 1 : 0 });
  }
  const fold = segments.map((seg, i) => seg.kind === "same" && seg.words < 3 && i > 0 && i < segments.length - 1 && segments[i - 1]!.kind === "edit" && segments[i + 1]!.kind === "edit");
  const spans: InlineSpan[] = [];
  const spanMarks: SpanMarks[] = [];
  let cluster: Step[] = [];
  const flush = () => {
    if (cluster.length === 0) return;
    const hasDel = cluster.some((s) => s.op === "del");
    const hasIns = cluster.some((s) => s.op === "ins");
    if (!hasDel || !hasIns) {
      // Only deletions or only insertions: nothing is folded; the kept run stays on both sides where it was.
      for (const step of cluster) pushSpan(spans, spanMarks, step.op, step.token);
      cluster = [];
      return;
    }
    const emit = (op: "del" | "ins") => {
      for (const step of cluster) {
        if (step.op === op || (step.op === "same" && (op === "del" ? hasDel : hasIns))) pushSpan(spans, spanMarks, op, step.token);
      }
    };
    emit("del");
    emit("ins");
    cluster = [];
  };
  for (let i = 0; i < segments.length; i++) {
    const seg = segments[i]!;
    if (seg.kind === "marks") {
      flush();
      for (const step of seg.steps) pushSpan(spans, spanMarks, "same", step.token, step.changes, step.beforeMarks, step.beforeMarkId);
      continue;
    }
    if (seg.kind === "same" && !fold[i]) {
      flush();
      for (const step of seg.steps) pushSpan(spans, spanMarks, "same", step.token);
      continue;
    }
    for (const step of seg.steps) cluster.push(seg.kind === "same" ? { op: "same", token: step.token } : step);
  }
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
      const before = a[i]!;
      const after = b[j]!;
      const changes = changesOfMarks(before, after);
      steps.push({ op: "same", token: after, ...(changes.length > 0 ? { changes, beforeMarks: before.marks, beforeMarkId: before.markId } : {}) });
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
  const keysA = a.map((t) => t.key);
  const keysB = b.map((t) => t.key);
  const same = keysA.length === keysB.length && keysA.every((key, i) => key === keysB[i]);
  let pairs: [number, number][] | null;
  if (same) {
    pairs = keysA.map((_, i) => [i, i] as [number, number]);
  } else {
    const cells = Math.min(limits.cells, budget.left);
    const cost = { cells: 0 };
    // Equal keys are preferred in the same marks (a word inserted into a link's text keeps the space with it); when
    // that would cost too much, the same keys are matched greedily first, which keeps the comparison bounded.
    pairs = lcsWithin(keysA, keysB, cells, cost, (i, j) => a[i]!.markId === b[j]!.markId, (key) => key.startsWith(SPACE_KEY));
    if (pairs === null) {
      const retry = { cells: 0 };
      pairs = lcsWithin(keysA, keysB, cells, retry);
      if (pairs === null) return null;
      budget.left -= retry.cells;
    } else {
      budget.left -= cost.cells;
    }
  }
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
function diffWords(before: RichBlock, after: RichBlock, limits: DiffLimits, budget: { left: number }, sets: MarkSets): InlineSpan[] | null {
  const diff = wordsOf(tokensOf(before, sets), tokensOf(after, sets), limits, budget);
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

/** A cell's inline content (its text blocks' tokens, broken up between blocks with a boundary key of its own so it isn't a hard break), or null when it holds more than text blocks. */
function cellTokens(cell: Cell, sets: MarkSets): Token[] | null {
  const content = (cell as unknown as { content?: JsonValue }).content;
  if (!Array.isArray(content)) return null;
  const tokens: Token[] = [];
  const empty = sets.forMarks(NO_MARKS);
  for (const block of content as unknown as RichBlock[]) {
    if (!block || !TEXT_BLOCKS.has(block.type)) return null;
    if (tokens.length > 0) tokens.push({ text: "\n", marks: NO_MARKS, ...empty, key: "\u0000cellblock", isSpace: false, hardBreak: true });
    tokens.push(...tokensOf(block, sets));
  }
  return tokens;
}

function canonicalCell(cell: Cell): string {
  return canonical(cell as unknown as JsonValue);
}

/** A shared word-comparison budget: word-diff LCS cells (`left`) and the words similarity pairing may compare (`pairing`). */
interface DiffBudget {
  left: number;
  pairing: number;
}


function wordStats(tokens: readonly Token[]): { counts: Map<string, number>; words: number } {
  const counts = new Map<string, number>();
  let words = 0;
  for (const token of tokens) {
    if (!isWord(token)) continue;
    counts.set(token.text, (counts.get(token.text) ?? 0) + 1);
    words++;
  }
  return { counts, words };
}

/** What a row's or item's text is made of, worked out once per gap and reused for scoring and word diffs. */
interface PreparedCell {
  cell: Cell;
  type: string;
  attrs: string;
  /** The cell's blocks by type and attributes (their words aren't here): changing a paragraph into a heading isn't a word edit. */
  blockShape: string;
  tokens: Token[] | null;
  counts: Map<string, number> | null;
  words: number;
}

interface PreparedRow {
  row: TableRowNode;
  cells: PreparedCell[];
  shape: string;
  words: number;
}

function cellBlockShape(cell: Cell): string {
  const content = (cell as unknown as { content?: JsonValue }).content;
  if (!Array.isArray(content)) return "null";
  return canonical(content.map((block) => (isObject(block) ? { type: typeof block["type"] === "string" ? block["type"] : null, attrs: block["attrs"] ?? null } : null)) as JsonValue);
}

function prepareCell(cell: Cell, sets: MarkSets): PreparedCell {
  const tokens = cellTokens(cell, sets);
  const stats = tokens === null ? null : wordStats(tokens);
  return {
    cell,
    type: cell.type,
    attrs: canonical(((cell as unknown as { attrs?: JsonValue }).attrs ?? null) as JsonValue),
    blockShape: cellBlockShape(cell),
    tokens,
    counts: stats?.counts ?? null,
    words: stats?.words ?? 0,
  };
}

function prepareRow(row: TableRowNode, sets: MarkSets): PreparedRow {
  const cells = cellsOf(row).map((cell) => prepareCell(cell, sets));
  return {
    row,
    cells,
    shape: cells.map((cell) => `${cell.type}\u0000${cell.attrs}\u0000${cell.blockShape}`).join("\u0001"),
    words: cells.reduce((sum, cell) => sum + cell.words, 0),
  };
}

type RowResult = TableRowDiff | null | "limit";

/** A changed row paired in place: each cell either unchanged or word-diffed; null when not similar enough, "limit" when a limit was hit. */
function diffRow(before: PreparedRow, after: PreparedRow, limits: DiffLimits, budget: DiffBudget): RowResult {
  const a = before.cells;
  const b = after.cells;
  if (a.length !== b.length) return null;
  let kept = 0;
  let words = 0;
  const cells: TableCellDiff[] = [];
  for (let i = 0; i < a.length; i++) {
    const x = a[i]!;
    const y = b[i]!;
    if (canonicalCell(x.cell) === canonicalCell(y.cell)) {
      kept += x.words;
      words += x.words;
      cells.push({ kind: "same", before: x.cell, after: y.cell });
      continue;
    }
    // A cell that isn't plain text blocks, or whose cell or block types/attributes changed, is shown as a changed row whole.
    if (x.type !== y.type || x.attrs !== y.attrs || x.blockShape !== y.blockShape) return null;
    if (x.tokens === null || y.tokens === null) return null;
    const diff = wordsOf(x.tokens, y.tokens, limits, budget);
    if (diff === null) return "limit";
    kept += diff.kept;
    words += diff.words;
    cells.push({ kind: "edited", before: x.cell, after: y.cell, spans: diff.spans });
  }
  if (words > 0 && kept * 3 < words) return null;
  return { kind: "edited", before: before.row, after: after.row, cells };
}

/** How alike two prepared table rows are: words kept over the larger count, or null when they can't pair. */
function rowSimilarity(before: PreparedRow, after: PreparedRow): number | null {
  if (before.shape !== after.shape) return null;
  let kept = 0;
  let words = 0;
  for (let i = 0; i < before.cells.length; i++) {
    const x = before.cells[i]!;
    const y = after.cells[i]!;
    if (x.counts === null || y.counts === null) return null;
    for (const [key, n] of x.counts) kept += Math.min(n, y.counts.get(key) ?? 0);
    words += Math.max(x.words, y.words);
  }
  if (words > 0 && kept * 3 < words) return null;
  return words === 0 ? 0 : kept / words;
}

/** The paired and unmatched items of one gap, in an order that keeps each side's original sequence. */
function mergeMatched<T>(removed: readonly T[], added: readonly T[], matchOfRemoved: readonly (number | undefined)[]): (readonly [T, T] | { removed: T } | { added: T })[] {
  const matchOfAdded = new Map<number, number>();
  matchOfRemoved.forEach((di, ri) => {
    if (di !== undefined) matchOfAdded.set(di, ri);
  });
  const out: (readonly [T, T] | { removed: T } | { added: T })[] = [];
  let i = 0;
  let j = 0;
  while (i < removed.length || j < added.length) {
    if (i >= removed.length) {
      out.push({ added: added[j++]! });
      continue;
    }
    if (j >= added.length) {
      out.push({ removed: removed[i++]! });
      continue;
    }
    const di = matchOfRemoved[i];
    const ri = matchOfAdded.get(j);
    if (di === j) {
      out.push([removed[i]!, added[j]!] as const);
      i++;
      j++;
    } else if (di !== undefined && di > j) {
      out.push({ added: added[j++]! });
    } else if (ri !== undefined && ri > i) {
      out.push({ removed: removed[i++]! });
    } else if (di === undefined && ri === undefined) {
      out.push({ removed: removed[i++]! }, { added: added[j++]! });
    } else if (di !== undefined) {
      out.push({ removed: removed[i++]! });
    } else {
      out.push({ added: added[j++]! });
    }
  }
  return out;
}

/** Pairs prepared rows across a changed gap by similarity (best first) while the word-comparison budget allows, else in place. */
function pairRows(removed: PreparedRow[], added: PreparedRow[], limits: DiffLimits, budget: DiffBudget): (readonly [PreparedRow, PreparedRow] | PreparedRow)[] {
  const n = removed.length;
  const m = added.length;
  const positional = (): (readonly [PreparedRow, PreparedRow] | PreparedRow)[] => {
    const out: (readonly [PreparedRow, PreparedRow] | PreparedRow)[] = [];
    for (let k = 0; k < Math.max(n, m); k++) {
      const r = removed[k];
      const d = added[k];
      if (r && d) out.push([r, d]);
      else if (r) out.push(r);
      else if (d) out.push(d);
    }
    return out;
  };
  if (n === 0 || m === 0 || (n === 1 && m === 1)) return positional();
  const pairCost = n * m;
  const removedWords = removed.reduce((sum, row) => sum + row.words, 0);
  const addedWords = added.reduce((sum, row) => sum + row.words, 0);
  const estimate = m * removedWords + n * addedWords;
  if (pairCost > limits.cells || estimate > budget.pairing) return positional();
  budget.pairing -= estimate;
  const candidates: { ri: number; di: number; score: number }[] = [];
  for (let ri = 0; ri < n; ri++) {
    for (let di = 0; di < m; di++) {
      const score = rowSimilarity(removed[ri]!, added[di]!);
      if (score !== null) candidates.push({ ri, di, score });
    }
  }
  candidates.sort((x, y) => y.score - x.score || Math.abs(x.di - x.ri) - Math.abs(y.di - y.ri) || x.ri - y.ri);
  const matchOfRemoved = new Array<number | undefined>(n);
  const matchedAdded = new Set<number>();
  for (const c of candidates) {
    if (c.score <= 0 || matchOfRemoved[c.ri] !== undefined || matchedAdded.has(c.di)) continue;
    // Keep the matching order-preserving (no crossed pairs), so a side reads its rows in their original order.
    const crosses = matchOfRemoved.some((di, ri) => di !== undefined && ((ri < c.ri && di > c.di) || (ri > c.ri && di < c.di)));
    if (crosses) continue;
    matchOfRemoved[c.ri] = c.di;
    matchedAdded.add(c.di);
  }
  return mergeMatched(removed, added, matchOfRemoved).map((entry) => {
    if ("removed" in entry) return entry.removed;
    if ("added" in entry) return entry.added;
    return entry as readonly [PreparedRow, PreparedRow];
  });
}

/**
 * A removed and an added table diffed by row (LCS on rows), then unpaired rows paired by similarity (or place when the
 * gap is too large to score within the budget) when similar enough and diffed cell by cell word by word. Null (fall
 * back to whole tables) when the column count differs or a limit is hit.
 */
function diffTable(before: TableNode, after: TableNode, limits: DiffLimits, budget: DiffBudget, sets: MarkSets): TableRowDiff[] | null {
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
    const removed = a.slice(i, pi).map((row) => prepareRow(row, sets));
    const added = b.slice(j, pj).map((row) => prepareRow(row, sets));
    for (const item of pairRows(removed, added, limits, budget)) {
      if (!Array.isArray(item)) {
        const row = item as PreparedRow;
        rows.push(removed.includes(row) ? { kind: "removed", row: row.row } : { kind: "added", row: row.row });
        continue;
      }
      const [r, d] = item as readonly [PreparedRow, PreparedRow];
      const paired = diffRow(r, d, limits, budget);
      if (paired === "limit") return null;
      if (paired !== null) rows.push(paired);
      else {
        rows.push({ kind: "removed", row: r.row });
        rows.push({ kind: "added", row: d.row });
      }
    }
    if (pi < a.length) rows.push({ kind: "same", before: a[pi]!, after: b[pj]! });
    i = pi + 1;
    j = pj + 1;
  }
  return rows;
}

/** How many items (before and after together) a paired list may have; larger lists stand whole. */
export const MAX_PAIRED_LIST_ITEMS = 40;

/** One prepared list item: its one paragraph's tokens and word counts, and that paragraph's type/attributes. */
interface PreparedListItem {
  item: ListItemNode;
  shape: string;
  tokens: Token[];
  counts: Map<string, number>;
  words: number;
}

function prepareListItem(item: ListItemNode, sets: MarkSets): PreparedListItem | null {
  const content = (item as unknown as { content?: unknown }).content;
  if (!Array.isArray(content) || content.length !== 1) return null;
  const block = content[0] as RichBlock | undefined;
  if (block === undefined || block.type !== "paragraph") return null;
  const tokens = tokensOf(block, sets);
  const stats = wordStats(tokens);
  return {
    item,
    shape: canonical({ type: block.type, attrs: (block as { attrs?: JsonValue }).attrs ?? null } as JsonValue),
    tokens,
    counts: stats.counts,
    words: stats.words,
  };
}

function itemSimilarity(before: PreparedListItem, after: PreparedListItem): number | null {
  if (before.shape !== after.shape) return null;
  let kept = 0;
  for (const [key, n] of before.counts) kept += Math.min(n, after.counts.get(key) ?? 0);
  const words = Math.max(before.words, after.words);
  if (words > 0 && kept * 3 < words) return null;
  return words === 0 ? 0 : kept / words;
}

/** Pairs prepared list items across a gap: by similarity while the word-comparison budget allows, else in place. */
function pairListItems(removed: PreparedListItem[], added: PreparedListItem[], limits: DiffLimits, budget: DiffBudget): (readonly [PreparedListItem, PreparedListItem] | PreparedListItem)[] {
  const n = removed.length;
  const m = added.length;
  const positional = (): (readonly [PreparedListItem, PreparedListItem] | PreparedListItem)[] => {
    const out: (readonly [PreparedListItem, PreparedListItem] | PreparedListItem)[] = [];
    for (let k = 0; k < Math.max(n, m); k++) {
      const r = removed[k];
      const d = added[k];
      if (r && d) out.push([r, d]);
      else if (r) out.push(r);
      else if (d) out.push(d);
    }
    return out;
  };
  if (n === 0 || m === 0 || (n === 1 && m === 1)) return positional();
  const pairCost = n * m;
  const removedWords = removed.reduce((sum, item) => sum + item.words, 0);
  const addedWords = added.reduce((sum, item) => sum + item.words, 0);
  const estimate = m * removedWords + n * addedWords;
  if (pairCost > limits.cells || estimate > budget.pairing) return positional();
  budget.pairing -= estimate;
  const candidates: { ri: number; di: number; score: number }[] = [];
  for (let ri = 0; ri < n; ri++) {
    for (let di = 0; di < m; di++) {
      const score = itemSimilarity(removed[ri]!, added[di]!);
      if (score !== null) candidates.push({ ri, di, score });
    }
  }
  candidates.sort((x, y) => y.score - x.score || Math.abs(x.di - x.ri) - Math.abs(y.di - y.ri) || x.ri - y.ri);
  const matchOfRemoved = new Array<number | undefined>(n);
  for (const c of candidates) {
    if (c.score <= 0 || matchOfRemoved[c.ri] !== undefined || matchOfRemoved.includes(c.di)) continue;
    const crosses = matchOfRemoved.some((di, ri) => di !== undefined && ((ri < c.ri && di > c.di) || (ri > c.ri && di < c.di)));
    if (crosses) continue;
    matchOfRemoved[c.ri] = c.di;
  }
  return mergeMatched(removed, added, matchOfRemoved).map((entry) => {
    if ("removed" in entry) return entry.removed;
    if ("added" in entry) return entry.added;
    return entry as readonly [PreparedListItem, PreparedListItem];
  });
}

/** Two similar small lists (same type and attributes, each item one paragraph) paired item by item, or null to stand whole. */
function diffList(before: ListBlock, after: ListBlock, limits: DiffLimits, budget: DiffBudget, sets: MarkSets): ListItemDiff[] | null {
  if (before.type !== after.type) return null;
  if (canonical(((before as { attrs?: JsonValue }).attrs ?? null) as JsonValue) !== canonical(((after as { attrs?: JsonValue }).attrs ?? null) as JsonValue)) return null;
  const a = before.content ?? [];
  const b = after.content ?? [];
  if (a.length + b.length > MAX_PAIRED_LIST_ITEMS) return null;
  const preparedA = a.map((item) => prepareListItem(item, sets));
  const preparedB = b.map((item) => prepareListItem(item, sets));
  if (preparedA.some((item) => item === null) || preparedB.some((item) => item === null)) return null;
  const pa = preparedA as PreparedListItem[];
  const pb = preparedB as PreparedListItem[];
  const cost = { cells: 0 };
  const pairs = lcsWithin(
    a.map((item) => canonical(item as unknown as JsonValue)),
    b.map((item) => canonical(item as unknown as JsonValue)),
    Math.min(limits.cells, budget.left),
    cost,
  );
  if (pairs === null) return null;
  budget.left -= cost.cells;
  const items: ListItemDiff[] = [];
  let i = 0;
  let j = 0;
  for (const [pi, pj] of [...pairs, [a.length, b.length] as [number, number]]) {
    const removed = pa.slice(i, pi);
    const added = pb.slice(j, pj);
    for (const entry of pairListItems(removed, added, limits, budget)) {
      if (!Array.isArray(entry)) {
        const item = entry as PreparedListItem;
        items.push(removed.includes(item) ? { kind: "removed", item: item.item } : { kind: "added", item: item.item });
        continue;
      }
      const [r, d] = entry as readonly [PreparedListItem, PreparedListItem];
      if (r.shape !== d.shape) {
        items.push({ kind: "removed", item: r.item }, { kind: "added", item: d.item });
        continue;
      }
      const diff = wordsOf(r.tokens, d.tokens, limits, budget);
      if (diff === null) return null;
      if (diff.words > 0 && diff.kept * 3 < diff.words) {
        items.push({ kind: "removed", item: r.item }, { kind: "added", item: d.item });
      } else {
        items.push({ kind: "edited", before: r.item, after: d.item, spans: diff.spans });
      }
    }
    if (pi < a.length) items.push({ kind: "same", before: a[pi]!, after: b[pj]! });
    i = pi + 1;
    j = pj + 1;
  }
  // Very different small lists still pair their similar items; when none kept a word, leave the lists whole.
  const changed = items.some((item) => item.kind === "edited");
  if (!changed) return null;
  return items;
}

/** Whether a removed and an added block can be shown as one edited in place: text blocks of one type and attributes. */
function pairable(before: RichBlock, after: RichBlock): boolean {
  if (before.type !== after.type || !TEXT_BLOCKS.has(before.type)) return false;
  const attrs = (block: RichBlock) => canonical(((block as { attrs?: JsonValue }).attrs ?? null) as JsonValue);
  return attrs(before) === attrs(after);
}

/** The rows of `diffRichText` for the standard limits, kept by the before/after values so rendering and the change list share them. */
const DIFF_NULL = {};
const diffCache = new WeakMap<object, WeakMap<object, RichTextRow[]>>();

function cacheKey(value: JsonValue): object | null {
  return isObject(value) ? (value as object) : value === null ? DIFF_NULL : null;
}

/**
 * A rich-text change in reading order: unchanged blocks in runs, each removed block paired with the added block at the
 * same place in the gap between unchanged ones (when they are text blocks of one type and keep a third of their words)
 * and diffed word by word, the rest removed or added whole. Bounded by `limits`: a longer gap is shown whole.
 */
export function diffRichText(before: JsonValue, after: JsonValue, limits: DiffLimits = DIFF_LIMITS): RichTextRow[] {
  if (limits === DIFF_LIMITS) {
    const left = cacheKey(before);
    const right = cacheKey(after);
    if (left !== null && right !== null) {
      let byAfter = diffCache.get(left);
      if (byAfter === undefined) {
        byAfter = new WeakMap();
        diffCache.set(left, byAfter);
      }
      const hit = byAfter.get(right);
      if (hit !== undefined) return hit;
      const rows = computeDiffRichText(before, after, limits);
      byAfter.set(right, rows);
      return rows;
    }
  }
  return computeDiffRichText(before, after, limits);
}

function computeDiffRichText(before: JsonValue, after: JsonValue, limits: DiffLimits): RichTextRow[] {
  const a = blocksOf(before);
  const b = blocksOf(after);
  const pairs = lcsWithin(
    a.map((n) => canonical(n as unknown as JsonValue)),
    b.map((n) => canonical(n as unknown as JsonValue)),
    limits.cells,
  ) ?? [];
  const budget: DiffBudget = { left: limits.budget, pairing: limits.budget };
  const sets = markSets();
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
        const rowsDiff = diffTable(r as unknown as TableNode, d as unknown as TableNode, limits, budget, sets);
        if (rowsDiff !== null) {
          rows.push({ kind: "table", before: r as unknown as TableNode, after: d as unknown as TableNode, rows: rowsDiff });
          continue;
        }
      }
      if (r && d && (r.type === "bulletList" || r.type === "orderedList") && (d.type === "bulletList" || d.type === "orderedList")) {
        const itemsDiff = diffList(r as unknown as ListBlock, d as unknown as ListBlock, limits, budget, sets);
        if (itemsDiff !== null) {
          rows.push({ kind: "list", before: r as unknown as ListBlock, after: d as unknown as ListBlock, items: itemsDiff });
          continue;
        }
      }
      const spans = r && d && pairable(r, d) ? diffWords(r, d, limits, budget, sets) : null;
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

/** The rows of `diffComponents`, kept by the before/after lists (the values are treated as immutable, as `diffRichText` does). */
const COMPONENTS_EMPTY = {};
const componentDiffCache = new WeakMap<object, WeakMap<object, ComponentRow[]>>();

function componentsCacheKey(value: JsonValue | undefined): object {
  return Array.isArray(value) ? value : COMPONENTS_EMPTY;
}

/** A component list's change by component key: each key added, removed, changed, moved (same content, new place) or the same. */
export function diffComponents(before: JsonValue, after: JsonValue): ComponentRow[] {
  const left = componentsCacheKey(before);
  const right = componentsCacheKey(after);
  let byAfter = componentDiffCache.get(left);
  if (byAfter === undefined) {
    byAfter = new WeakMap();
    componentDiffCache.set(left, byAfter);
  }
  const hit = byAfter.get(right);
  if (hit !== undefined) return hit;
  const rows = computeDiffComponents(before, after);
  byAfter.set(right, rows);
  return rows;
}

function computeDiffComponents(before: JsonValue, after: JsonValue): ComponentRow[] {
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
export function changeKey(kind: string): "change.move" | "change.unpublish" | "change.delete" | "change.restore" | "change.create" | "change.visibility" | "change.publishUntil" | null {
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
    case "publishUntil":
      return "change.publishUntil";
    default:
      return null;
  }
}
