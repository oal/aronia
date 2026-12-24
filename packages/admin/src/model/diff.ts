// What a reviewer sees in a field's change, worked out without rendering: which kind of value it is (from the
// content model when the manifest names the field, else from its shape), which top-level rich-text blocks changed,
// which components (by key) were added, removed, changed or moved, and which entries it references.
import type { JsonValue } from "@aronia-cms/client";
import type { BlockNode, ComponentLike, ComponentNode, Mark, RichText } from "@aronia-cms/richtext";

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
  | { kind: "added"; block: RichBlock };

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

interface Token {
  text: string;
  marks: readonly Mark[];
  /** What it is matched by: its text and the link it is in, so a word whose link changed isn't the same word. */
  key: string;
  hardBreak?: true;
}

/** A text block's inline content as words and runs of space, each with its text node's marks (a token never spans two). `links`: a number for each link met, so keys stay short however long the addresses. */
function tokensOf(block: RichBlock, links: Map<string, number>): Token[] {
  const tokens: Token[] = [];
  const content = (block as { content?: JsonValue[] }).content ?? [];
  for (const node of content as unknown as ({ type: "text"; text: string; marks?: Mark[] } | { type: "hardBreak" })[]) {
    if (node.type === "hardBreak") tokens.push({ text: "\n", marks: [], key: "\u0000br", hardBreak: true });
    else if (node.type === "text") {
      const marks = node.marks ?? [];
      const link = linkKey(linkOf(marks));
      if (link && !links.has(link)) links.set(link, links.size);
      for (const piece of node.text.split(/(\s+)/)) if (piece.length > 0) tokens.push({ text: piece, marks, key: link ? `${piece}\u0000${links.get(link)}` : piece });
    }
  }
  return tokens;
}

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

/**
 * Two text blocks diffed word by word, or null when they aren't worth pairing (fewer than a third of the words kept)
 * or comparing them would cost more than `cells` (the cost is taken from `budget`).
 */
function diffWords(before: RichBlock, after: RichBlock, limits: DiffLimits, budget: { left: number }): InlineSpan[] | null {
  const links = new Map<string, number>();
  const a = tokensOf(before, links);
  const b = tokensOf(after, links);
  const cost = { cells: 0 };
  const pairs = lcsWithin(a.map((t) => t.key), b.map((t) => t.key), Math.min(limits.cells, budget.left), cost);
  if (pairs === null) return null;
  budget.left -= cost.cells;
  const kept = pairs.filter(([i]) => isWord(a[i]!)).length;
  const words = Math.max(a.filter(isWord).length, b.filter(isWord).length);
  if (words > 0 && kept * 3 < words) return null;
  const spans: InlineSpan[] = [];
  let i = 0;
  let j = 0;
  for (const [pi, pj] of [...pairs, [a.length, b.length] as [number, number]]) {
    while (i < pi) pushSpan(spans, "del", a[i++]!);
    while (j < pj) pushSpan(spans, "ins", b[j++]!);
    if (pi < a.length) {
      pushSpan(spans, "same", b[pj]!);
      i++;
      j++;
    }
  }
  return spans;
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
