// What a reviewer sees in a field's change, worked out without rendering: which kind of value it is (from the
// content model when the manifest names the field, else from its shape), which top-level rich-text blocks changed,
// which components (by key) were added, removed, changed or moved, and which entries it references.
import type { JsonValue } from "@aronia-cms/client";
import type { BlockNode, ComponentLike, ComponentNode, RichText } from "@aronia-cms/richtext";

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

export type RowStatus = "same" | "added" | "removed";

export interface BlockRow {
  status: RowStatus;
  block: BlockNode | ComponentNode<ComponentLike>;
}

/** The two sides of a rich-text change, each top-level block marked same, removed (before) or added (after). */
export interface RichTextDiff {
  before: BlockRow[];
  after: BlockRow[];
}

/** The longest common subsequence of two lists of keys, as index pairs. */
function lcs(a: string[], b: string[]): [number, number][] {
  const table: number[][] = Array.from({ length: a.length + 1 }, () => new Array<number>(b.length + 1).fill(0));
  for (let i = a.length - 1; i >= 0; i--) {
    for (let j = b.length - 1; j >= 0; j--) {
      table[i]![j] = a[i] === b[j] ? table[i + 1]![j + 1]! + 1 : Math.max(table[i + 1]![j]!, table[i]![j + 1]!);
    }
  }
  const pairs: [number, number][] = [];
  let i = 0;
  let j = 0;
  while (i < a.length && j < b.length) {
    if (a[i] === b[j]) {
      pairs.push([i, j]);
      i++;
      j++;
    } else if (table[i + 1]![j]! >= table[i]![j + 1]!) {
      i++;
    } else {
      j++;
    }
  }
  return pairs;
}

function blocksOf(value: JsonValue): (BlockNode | ComponentNode<ComponentLike>)[] {
  return isRichText(value) ? (value as unknown as RichText<ComponentLike>).content : [];
}

/** Marks the top-level blocks of a rich-text change: unchanged ones on both sides, removed before, added after. */
export function diffRichText(before: JsonValue, after: JsonValue): RichTextDiff {
  const a = blocksOf(before);
  const b = blocksOf(after);
  const pairs = lcs(
    a.map((n) => canonical(n as unknown as JsonValue)),
    b.map((n) => canonical(n as unknown as JsonValue)),
  );
  const keptA = new Set(pairs.map(([i]) => i));
  const keptB = new Set(pairs.map(([, j]) => j));
  return {
    before: a.map((block, i) => ({ block, status: keptA.has(i) ? "same" : "removed" })),
    after: b.map((block, j) => ({ block, status: keptB.has(j) ? "same" : "added" })),
  };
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
