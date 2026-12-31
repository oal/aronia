// The entry editor's unsent changes and how they become patches (docs/spec/13-admin.md#saving): field values set by
// path (`heading`, `seo.title`, `sections[k:7Hq2].headline`, `factBox.facts[k:f1].text`), list operations by key
// (insert, move, remove), the draft revision the form last saw, and what to do whenever the form takes a newer state of
// the draft (an answer, a read after a conflict or a refusal, a periodic refresh): a change whose path still holds the
// value it was based on goes on, against the new revision; one whose path someone else changed becomes a conflict that
// shows both values; nothing is written over another person's change unseen. Values the core refused stay in the form,
// held, until they are sent again or discarded. Pure state, no React, no calls.
import type { JsonValue } from "@aronia-cms/client";
import { canonical, isObject, type JsonObject } from "./diff.js";
import { joinTexts, type JoinedText } from "./joinText.js";
import { writesTo, type Write } from "./undo.js";

/** One step of a path: a field (of an entry, an object, a component or an item) or a list item by its key. */
export type Segment = { field: string } | { key: string };

// The core's patch-path rules (`Drafts`' segment pattern): a field key `[a-z][A-Za-z0-9]*`, an item key of 1 to 16
// characters from `[A-Za-z0-9_-]`, not starting with `_` or `-`.
const SEGMENT = /([a-z][A-Za-z0-9]*)|\[k:([A-Za-z0-9][A-Za-z0-9_-]{0,15})\]|\./g;

/** Reads a path (`sections[k:faq].items[k:q1].answer`) into its steps. */
export function parsePath(path: string): Segment[] {
  const out: Segment[] = [];
  for (const match of path.matchAll(SEGMENT)) {
    if (match[1] !== undefined) out.push({ field: match[1] });
    else if (match[2] !== undefined) out.push({ key: match[2] });
  }
  return out;
}

/** Writes steps back as a path. */
export function formatPath(segments: readonly Segment[]): string {
  let out = "";
  for (const s of segments) {
    if ("key" in s) out += `[k:${s.key}]`;
    else out += out.length === 0 ? s.field : `.${s.field}`;
  }
  return out;
}

/** A field's path inside an item (`{item}.{field}`), an object or a component (`{object}.{field}`). */
export function childPath(parent: string, field: string): string {
  return parent.length === 0 ? field : `${parent}.${field}`;
}

/** An item's path in a keyed list (`{list}[k:{key}]`). */
export function itemPath(list: string, key: string): string {
  return `${list}[k:${key}]`;
}

/** The top-level field a path starts with. */
export function topOf(path: string): string {
  const first = parsePath(path)[0];
  return first && "field" in first ? first.field : path;
}

/** Whether `path` is `parent` or inside it. */
export function isWithin(path: string, parent: string): boolean {
  return path === parent || path.startsWith(`${parent}.`) || path.startsWith(`${parent}[`);
}

/** Whether `path` is inside `parent` (and not `parent` itself). */
export function isInside(path: string, parent: string): boolean {
  return path !== parent && isWithin(path, parent);
}

/** What the path functions know of a field: its kind, its object type for `object` and `objects`, and whether it can hold null. */
export interface FieldShape {
  kind: string;
  object: string | null;
  nullable?: boolean;
}

/** Where a field is looked up: an entry or component type's fields, or a plain object's. */
export type Scope = { type: string } | { object: string };

/**
 * What the path functions need of the model: a single `component` field keeps its own fields under `fields`, like an
 * item does, so `factBox.title` is `factBox.fields.title` in the value. Without a shape, a path step into a field reads
 * the field directly (and only items keep their fields under `fields`).
 */
export interface Shape {
  root: Scope;
  field(scope: Scope, key: string): FieldShape | undefined;
}

/** Where a walk through the fields is, in the model. */
export interface Position {
  scope: Scope | null;
  /** The value keeps its fields under `fields` (an item, or a single component). */
  wrapped: boolean;
  field: FieldShape | undefined;
}

export function rootOf(shape: Shape | undefined): Position {
  return { scope: shape?.root ?? null, wrapped: false, field: undefined };
}

function typeScope(value: JsonValue | undefined): Scope | null {
  return isObject(value) && typeof value["type"] === "string" ? { type: value["type"] } : null;
}

export function intoField(shape: Shape | undefined, at: Position, key: string, value: JsonValue | undefined): Position {
  const field = shape && at.scope ? shape.field(at.scope, key) : undefined;
  if (field?.kind === "component") return { field, wrapped: true, scope: typeScope(value) };
  if (field?.kind === "object") return { field, wrapped: false, scope: field.object ? { object: field.object } : null };
  return { field, wrapped: false, scope: null };
}

export function intoItem(at: Position, item: JsonValue | undefined): Position {
  const scope = at.field?.kind === "objects" ? (at.field.object ? { object: at.field.object } : null) : typeScope(item);
  return { field: undefined, wrapped: true, scope };
}

/** The value at a path: `found` is false where a step leads nowhere (an item that isn't there, a holder that is null). */
function locate(fields: JsonObject, path: string, shape: Shape | undefined): { found: boolean; value: JsonValue | undefined; field?: FieldShape | undefined } {
  let current: JsonValue | undefined = fields;
  let at = rootOf(shape);
  for (const s of parsePath(path)) {
    if ("key" in s) {
      if (!Array.isArray(current)) return { found: false, value: undefined };
      const item: JsonValue | undefined = current.find((i) => isObject(i) && i["key"] === s.key);
      if (item === undefined) return { found: false, value: undefined };
      at = intoItem(at, item);
      current = item;
    } else {
      if (!isObject(current)) return { found: false, value: undefined };
      const holder: JsonValue | undefined = at.wrapped ? current["fields"] : current;
      if (!isObject(holder)) return { found: false, value: undefined };
      current = holder[s.field];
      at = intoField(shape, at, s.field, current);
    }
  }
  return { found: true, value: current, field: at.field };
}

/** The value at a path (undefined where the path leads nowhere). Items' and components' fields are under their `fields`. */
export function getAt(fields: JsonObject, path: string, shape?: Shape): JsonValue | undefined {
  return locate(fields, path, shape).value;
}

/** Whether a path can still be written: every item on the way is there, and what holds the last step is an object (or, for an item, a list). */
export function reachable(fields: JsonObject, path: string, shape?: Shape): boolean {
  const segments = parsePath(path);
  const last = segments[segments.length - 1];
  if (last === undefined) return false;
  if (segments.length === 1) return "field" in last;
  const parent = locate(fields, formatPath(segments.slice(0, -1)), shape);
  if (!parent.found) return false;
  if ("key" in last) return Array.isArray(parent.value) && parent.value.some((i) => isObject(i) && i["key"] === last.key);
  return isObject(parent.value);
}

function setIn(container: JsonValue | undefined, segments: readonly Segment[], value: JsonValue, at: Position, shape: Shape | undefined): JsonValue {
  const [head, ...rest] = segments;
  if (head === undefined) return value;
  if ("key" in head) {
    const list = Array.isArray(container) ? container : [];
    return list.map((item) => (isObject(item) && item["key"] === head.key ? setIn(item, rest, value, intoItem(at, item), shape) : item));
  }
  const obj: JsonObject = isObject(container) ? container : {};
  if (at.wrapped) {
    const inner = isObject(obj["fields"]) ? obj["fields"] : {};
    const child = inner[head.field];
    return { ...obj, fields: { ...inner, [head.field]: setIn(child, rest, value, intoField(shape, at, head.field, child), shape) } };
  }
  const child = obj[head.field];
  return { ...obj, [head.field]: setIn(child, rest, value, intoField(shape, at, head.field, child), shape) };
}

/** The fields with the value at a path replaced (a new object; the input isn't changed). */
export function setAt(fields: JsonObject, path: string, value: JsonValue, shape?: Shape): JsonObject {
  const result = setIn(fields, parsePath(path), value, rootOf(shape), shape);
  return isObject(result) ? result : fields;
}

/** A list operation, as entries.update's `ops` takes it. */
export type ListOp =
  | { op: "insert"; path: string; value: JsonObject; after?: string; before?: string }
  | { op: "move"; path: string; key: string; after?: string; before?: string }
  | { op: "remove"; path: string; key: string };

/**
 * An unsent change: a value set (or unset) at a path, with the value it was based on, or a list operation (a removal
 * with the item as it was when removed, so removing an item someone else changed meanwhile is a conflict too). `back`:
 * Undo wrote it, so where someone else changed the place first, theirs stays and nothing is asked.
 */
export type Change = (
  | { kind: "set"; path: string; value: JsonValue; base: JsonValue | undefined }
  | { kind: "unset"; path: string; value: JsonValue; base: JsonValue | undefined }
  | { kind: "op"; op: ListOp; base?: JsonValue | undefined }
) & { back?: true };

/** A list item's key. */
export function keyOf(item: JsonValue | undefined): string | null {
  return isObject(item) && typeof item["key"] === "string" ? item["key"] : null;
}

/** The key an operation acts on (an insert's item's key). */
export function opKey(op: ListOp): string {
  return op.op === "insert" ? String(op.value["key"]) : op.key;
}

/** What a change writes: a value's path, or the path of the item a list operation acts on. */
export function pathOf(change: Change): string {
  return change.kind === "op" ? itemPath(change.op.path, opKey(change.op)) : change.path;
}

/** Whether a change takes out the item, or clears the single value, at a path. */
export function isRemovalAt(change: Change, path: string): boolean {
  return pathOf(change) === path && (change.kind === "op" ? change.op.op === "remove" : change.kind === "unset" || change.value === null);
}

/** Applies a list operation to a list (a new array). Unknown keys leave the list as it is. */
export function applyOp(list: readonly JsonValue[], op: ListOp): JsonValue[] {
  const items = [...list];
  const place = (item: JsonValue, after?: string, before?: string) => {
    const anchor = after ?? before;
    const at = anchor === undefined ? -1 : items.findIndex((i) => keyOf(i) === anchor);
    if (at < 0) items.push(item);
    else items.splice(after !== undefined ? at + 1 : at, 0, item);
  };
  switch (op.op) {
    case "insert":
      place(op.value, op.after, op.before);
      return items;
    case "move": {
      const from = items.findIndex((i) => keyOf(i) === op.key);
      if (from < 0) return items;
      const [item] = items.splice(from, 1);
      place(item!, op.after, op.before);
      return items;
    }
    case "remove":
      return items.filter((i) => keyOf(i) !== op.key);
  }
}

function applyChange(fields: JsonObject, change: Change, shape: Shape | undefined): JsonObject {
  if (change.kind !== "op") return setAt(fields, change.path, change.value, shape);
  const list = getAt(fields, change.op.path, shape);
  return setAt(fields, change.op.path, applyOp(Array.isArray(list) ? list : [], change.op), shape);
}

/** Fields with changes applied in order. */
export function applyChanges(fields: JsonObject, changes: readonly Change[], shape?: Shape): JsonObject {
  return changes.reduce((acc, change) => applyChange(acc, change, shape), fields);
}

function depthOf(path: string): number {
  return [...path].filter((c) => c === "." || c === "[").length;
}

/**
 * Fields with a batch applied the way the core applies a patch (`FieldOps`, `Drafts.Prepare`): the list operations
 * first, in order, then the values, outer paths first. The core's index-based problem pointers (`/fields/sections/0/…`)
 * count items in this view, not in the draft before the batch.
 */
export function applyAsPatch(fields: JsonObject, changes: readonly Change[], shape?: Shape): JsonObject {
  const ops = changes.filter((c) => c.kind === "op");
  const values = changes
    .filter((c) => c.kind !== "op")
    .map((c, i) => ({ c, i }))
    .sort((a, b) => depthOf(pathOf(a.c)) - depthOf(pathOf(b.c)) || a.i - b.i)
    .map(({ c }) => c);
  return applyChanges(applyChanges(fields, ops, shape), values, shape);
}

/** entries.update's patch members. */
export interface Patch {
  set?: { [path: string]: JsonValue };
  unset?: string[];
  ops?: ListOp[];
}

/** The patch for a batch of changes: sets and unsets by path, then the list operations in order. */
export function toPatch(changes: readonly Change[]): Patch {
  const set: { [path: string]: JsonValue } = {};
  const unset: string[] = [];
  const ops: ListOp[] = [];
  for (const change of changes) {
    if (change.kind === "set") set[change.path] = change.value;
    else if (change.kind === "unset") unset.push(change.path);
    else ops.push(change.op);
  }
  const patch: Patch = {};
  if (Object.keys(set).length > 0) patch.set = set;
  if (unset.length > 0) patch.unset = unset;
  if (ops.length > 0) patch.ops = ops;
  return patch;
}

/**
 * A change the form couldn't send because someone else changed what it was based on: yours and theirs, side by side.
 * `gone`: what it was in (an item, a component) isn't there any more, so yours can only be shown, not kept. `op`: a
 * removal of an item someone else changed meanwhile (Keep yours removes it anyway).
 */
export interface FieldConflict {
  path: string;
  /** What a rich text of yours was made from: what each changed is told by it (`joinTexts`). */
  base?: JsonValue | undefined;
  mine: JsonValue;
  theirs: JsonValue | undefined;
  gone?: boolean;
  unset?: boolean;
  op?: ListOp;
  /** What the person typed in the field since: shown there, and sent only once they say so (`keepTyped`). */
  typed?: { value: JsonValue; unset?: boolean };
  /** The person was writing here as it came: the field goes on showing yours, and what they type goes into it. */
  stays?: true;
}

/** What the form shows at a conflict in place of theirs, or undefined where it shows theirs. */
function shownOver(c: FieldConflict): JsonValue | undefined {
  if (c.gone) return undefined;
  return c.typed ? c.typed.value : c.stays ? (sidesOf(c)?.pick("mine") ?? c.mine) : undefined;
}

/** The two rich texts of a conflict put together, with a side's words where both changed the same; null for another value. */
export function sidesOf(c: FieldConflict, newKey?: () => string): JoinedText | null {
  return c.gone || c.op || c.unset || c.theirs === undefined ? null : joinTexts(c.base, c.mine, c.theirs, newKey);
}

/** What keeping both writes: their text and yours after it. Null where two values can't stand one after the other. */
export function bothOf(c: FieldConflict, newKey?: () => string): JsonValue | null {
  const sides = sidesOf(c, newKey);
  if (sides) return sides.pick("both");
  if (c.gone || c.op || c.unset || typeof c.mine !== "string" || typeof c.theirs !== "string" || c.mine.trim() === "" || c.theirs.trim() === "") return null;
  return `${c.theirs.trimEnd()}\n\n${c.mine.trimStart()}`;
}

/** What `rebase` decided. */
export interface Rebased {
  /** Changes that still apply to the new draft: send them, against the new revision. */
  resend: Change[];
  /** Values that collide with what someone else wrote. */
  conflicts: FieldConflict[];
}

/**
 * A value as what it is, without what the core expands into it on every read (docs/spec/06-api.md#entries-components-and-references-on-the-wire): a
 * reference or asset stub (`{ id, type, sys: { title, url }, … }`) is its `id`; a shared component (`sys.ref` an entry
 * id) is its key, type and ref, not its entry's fields; an embedded component's `sys: { ref: null }` and an internal
 * link's `url` (the linked entry's address) go, as does an external link's `url` (its `href` again). Those change when
 * a referenced entry is published, without a write to this entry, so comparing them would make conflicts of nothing.
 */
export function identityOf(value: JsonValue | undefined): JsonValue | undefined {
  if (Array.isArray(value)) return value.map((v) => identityOf(v) ?? null);
  if (!isObject(value)) return value;
  const sys = value["sys"];
  if (typeof value["id"] === "string" && isObject(sys)) return { id: value["id"] };
  const out: JsonObject = {};
  const shared = isObject(sys) && typeof sys["ref"] === "string" ? sys["ref"] : null;
  for (const [key, inner] of Object.entries(value)) {
    if (key === "sys" && isObject(inner) && (inner["ref"] === null || shared !== null)) continue;
    if (key === "fields" && shared !== null) continue;
    if (key === "url" && ((value["kind"] === "internal" && isObject(value["ref"])) || (value["kind"] === "external" && inner === value["href"]))) continue;
    out[key] = identityOf(inner) ?? null;
  }
  if (shared !== null) out["ref"] = shared;
  return out;
}

/** Whether two values are the same, as far as this entry's draft goes (references by identity: `identityOf`). */
export function same(a: JsonValue | undefined, b: JsonValue | undefined): boolean {
  return canonical(identityOf(a ?? null)) === canonical(identityOf(b ?? null));
}

/** A reference or asset value by its id: a read carries `{ id, type, sys }`, a picker `{ id, type }`, and a list is an array of them. */
function referenceIdentityOf(value: JsonValue | undefined): JsonValue | undefined {
  if (Array.isArray(value)) return value.map((v) => referenceIdentityOf(v) ?? null);
  if (isObject(value) && typeof value["id"] === "string") return { id: value["id"] };
  return identityOf(value);
}

/**
 * Whether two values are the same at a field of this kind. Only reference and asset fields treat the short form
 * `{ id, type }` and the read stub as the same, whatever the rest of the object holds.
 */
function sameAt(a: JsonValue | undefined, b: JsonValue | undefined, fieldKind: string | undefined): boolean {
  if (fieldKind === "ref" || fieldKind === "refs" || fieldKind === "asset" || fieldKind === "assets") {
    return canonical(referenceIdentityOf(a ?? null)) === canonical(referenceIdentityOf(b ?? null));
  }
  return same(a, b);
}

/**
 * One change against a newer state of the draft. A value goes on (based on the value there now) when the path still
 * holds what it was based on, and is dropped when it already holds the value; two changes of a rich text in different blocks
 * are joined (`joinTexts`); otherwise it is a conflict. With `adopt`
 * (the path is inside what the form's own batch just wrote), the value there is the form's own, as the core
 * normalised it, and becomes the base. A list operation goes on while its keys are there (an insert whose anchor went
 * goes to the end, a move whose anchor went stays where it is); a removal of an item someone else changed is a conflict.
 */
function rebaseOne(change: Change, now: JsonObject, shape: Shape | undefined, adopt: boolean): { keep?: Change; conflict?: FieldConflict } {
  if (change.kind === "op") {
    const op = change.op;
    const item = itemPath(op.path, opKey(op));
    if (!reachable(now, op.path, shape)) {
      // The list's holder (an item, a component) went: an insert's content is shown, a move or a removal is moot.
      return op.op === "insert" ? { conflict: { path: item, mine: op.value, theirs: undefined, gone: true } } : {};
    }
    const list = getAt(now, op.path, shape);
    if (list !== undefined && list !== null && !Array.isArray(list)) return { conflict: { path: op.path, mine: null, theirs: list, gone: true } };
    const items = Array.isArray(list) ? list : [];
    const keys = new Set(items.map(keyOf));
    // An insert the list already holds has landed: sending it again would duplicate its item's key.
    if (op.op === "insert" && keys.has(opKey(op))) return {};
    if (op.op === "remove") {
      if (!keys.has(op.key)) return {};
      const current = items.find((i) => keyOf(i) === op.key);
      if (!adopt && change.base !== undefined && !sameAt(current, change.base, locate(now, op.path, shape).field?.kind)) {
        return { conflict: { path: item, mine: null, theirs: current, op } };
      }
      return { keep: { kind: "op", op, base: current } };
    }
    if (op.op === "move" && !keys.has(op.key)) return {};
    const anchorGone = (op.after !== undefined && !keys.has(op.after)) || (op.before !== undefined && !keys.has(op.before));
    if (!anchorGone) return { keep: change };
    if (op.op === "insert") return { keep: { kind: "op", op: { op: "insert", path: op.path, value: op.value } } };
    return {};
  }
  const unset = change.kind === "unset" ? { unset: true } : {};
  if (!reachable(now, change.path, shape)) return { conflict: { path: change.path, mine: change.value, theirs: undefined, gone: true, ...unset } };
  const current = getAt(now, change.path, shape);
  const kind = locate(now, change.path, shape).field?.kind;
  // What Undo takes back didn't land: nothing to write.
  if (change.back && sameAt(current, change.value, kind)) return {};
  if (adopt || sameAt(current, change.base, kind)) return { keep: { ...change, base: current } };
  if (sameAt(current, change.value, kind)) return {};
  const joined = change.kind === "set" ? joinTexts(change.base, change.value, current) : null;
  if (joined?.certain) return { keep: { ...change, value: joined.pick("mine"), base: current } };
  return { conflict: { path: change.path, ...(joined ? { base: change.base } : {}), mine: change.value, theirs: current, ...unset } };
}

/** Whether a change only moves an item: it holds nothing of what is in it. */
const isMove = (change: Change) => change.kind === "op" && change.op.op === "move";

/** Whether a change names other items, which may be ones the changes before it insert. */
const placing = (change: Change) => change.kind === "op" && change.op.op !== "remove";

/** Rebases changes on a newer state of the draft (see `rebaseOne`): what still applies, and the conflicts. */
export function rebase(changes: readonly Change[], now: JsonObject, shape?: Shape, adopt: (change: Change) => boolean = () => false): Rebased {
  const resend: Change[] = [];
  const conflicts: FieldConflict[] = [];
  let view = now;
  for (const change of changes) {
    const { keep, conflict } = rebaseOne(change, placing(change) ? view : now, shape, adopt(change));
    if (keep) {
      resend.push(change.back ? { ...keep, back: true } : keep);
      view = applyChange(view, keep, shape);
    }
    if (conflict && !change.back) conflicts.push(conflict);
  }
  return { resend, conflicts };
}

/**
 * Whether a change covers another: a value set whole (or an item removed) with the other inside it. Its base then
 * holds the other's effect when the other was on its way as it was made.
 */
function covers(outer: Change, inner: Change): boolean {
  return (outer.kind !== "op" || outer.op.op === "remove") && isInside(pathOf(inner), pathOf(outer));
}

/**
 * The most a batch holds: what `entries.update` takes in one call (docs/spec/06-api.md#input-limits). More goes in the
 * batches after it, in order, each written over the one before.
 */
export const BATCH_LIMITS = { ops: 1000, values: 2000 } as const;

/** How many of the changes, from the first, one batch takes. */
function batchLength(changes: readonly Change[], limits: { ops: number; values: number }): number {
  let [ops, values] = [0, 0];
  const over = changes.findIndex((c) => (c.kind === "op" ? ++ops > limits.ops : ++values > limits.values));
  return over < 0 ? changes.length : over;
}

/**
 * A change that isn't saved, to be made on another draft. `sent`: it was on its way. `typed`: what the person typed since over
 * the conflict it is in, made from `over`.
 */
export type KeptChange = Change & { sent?: boolean; typed?: { value: JsonValue; unset?: boolean; over: JsonValue | undefined } };

/** A batch on its way: the changes, the revision they are based on and the idempotency key a retry sends again. */
export interface Batch {
  changes: Change[];
  idempotencyKey: string;
  baseRevision: number;
}

/** Why the core refused a change: its code, reason and message (what the form shows beside the value). */
export interface Refusal {
  code: string;
  reason: string | null;
  message: string;
}

/** A change the core refused, held in the form (the value stays shown) until it is sent again or discarded. */
export interface Held {
  change: Change;
  refusal: Refusal;
}

/**
 * Changes of a draft (`base`) as they go without some items (by path): an operation placed beside one of them is placed
 * beside the nearest item that is left where it stood, so the order stays as shown and no operation names an item that
 * isn't there. Null for a move that then moves nothing. `goneAt`: the items without which each change goes (an item one
 * before it went without is moved from where the draft has it, so its move stays).
 */
function placedWithout(changes: readonly Change[], goneAt: (index: number) => ReadonlySet<string>, base: JsonObject, shape: Shape | undefined): (Change | null)[] {
  let view = base;
  return changes.map((change, i) => {
    const gone = goneAt(i);
    const earlier = view;
    view = applyChange(view, change, shape);
    if (change.kind !== "op" || change.op.op === "remove" || gone.has(pathOf(change))) return change;
    const { after, before, ...op } = change.op;
    if (!gone.has(itemPath(op.path, after ?? before ?? ""))) return change;
    const left = (fields: JsonObject): string[] => {
      const list = getAt(fields, op.path, shape);
      return (Array.isArray(list) ? list : []).flatMap((i) => keyOf(i) ?? []).filter((k) => !gone.has(itemPath(op.path, k)));
    };
    const keys = left(view);
    if (op.op === "move" && keys.join() === left(earlier).join() && !(i > 0 && goneAt(i - 1).has(pathOf(change)))) return null;
    const at = keys.indexOf(opKey(change.op));
    return { ...change, op: { ...op, ...(at > 0 ? { after: keys[at - 1]! } : keys.length > 1 ? { before: keys[1]! } : {}) } };
  });
}

/** The items these changes insert or move, by path. */
const placedBy = (changes: readonly Change[]): Set<string> => new Set(changes.flatMap((c) => (placing(c) ? [pathOf(c)] : [])));

/** The keys of the list at a path, in order. */
function keysIn(fields: JsonObject, path: string, shape: Shape | undefined): string[] {
  const list = getAt(fields, path, shape);
  return (Array.isArray(list) ? list : []).flatMap((i) => keyOf(i) ?? []);
}

/** An insert or a move with its item put where it is in a list (`keys`), beside none of `not`. */
function placedAt(change: Change, keys: readonly string[], not: ReadonlySet<string>): Change {
  if (change.kind !== "op" || change.op.op === "remove") return change;
  const { after: _, before: __, ...op } = change.op;
  const there = keys.filter((k) => !not.has(itemPath(op.path, k)));
  const at = there.indexOf(opKey(change.op));
  return { ...change, op: { ...op, ...(at > 0 ? { after: there[at - 1]! } : there.length > 1 ? { before: there[1]! } : {}) } };
}

/**
 * Refused changes as they go over these fields (the draft with what is sent and unsent) so that the lists stay in the
 * order shown: where they no longer do, or one is placed beside an item that isn't there by then, each item they insert
 * or move is placed again beside the one it was shown after.
 */
function heldAsShown(held: readonly Held[], under: JsonObject, shown: JsonObject, shape: Shape | undefined): Held[] {
  let out = [...held];
  const paths = new Set(held.flatMap(({ change: c }) => (c.kind === "op" && c.op.op !== "remove" ? [c.op.path] : [])));
  for (const path of paths) {
    // Those still to be placed are nothing to be placed beside.
    const left = placedBy(out.map((h) => h.change));
    const waiting = new Set(left);
    let view = under;
    let named = true;
    for (const { change } of out) {
      if (change.kind === "op" && change.op.op !== "remove" && change.op.path === path) {
        waiting.delete(pathOf(change));
        const anchor = change.op.after ?? change.op.before;
        if (anchor !== undefined && (waiting.has(itemPath(path, anchor)) || !keysIn(view, path, shape).includes(anchor))) named = false;
      }
      view = applyChange(view, change, shape);
    }
    const now = keysIn(view, path, shape);
    const keys = keysIn(shown, path, shape).filter((k) => now.includes(k));
    if (named && now.join() === keys.join()) continue;
    out = out.map((h) => {
      if (h.change.kind !== "op" || h.change.op.path !== path || !left.delete(pathOf(h.change))) return h;
      return { ...h, change: placedAt(h.change, keys, left) };
    });
  }
  return out;
}

/**
 * Adds a change to a list of unsent changes so the list stays one patch the core accepts: a value set again replaces
 * the earlier one (keeping what it was based on); a value or a list operation inside an item an earlier insert adds, or
 * inside a value set whole, goes into that value; a value set whole drops the earlier changes inside it; removing an
 * item drops the changes inside it (and, for an item only inserted here, the insert and its moves, sending nothing).
 * `base` is the draft the list applies to. A value set whole over changes of the form's own inside it is based on
 * what the draft holds there (those changes go with it), never on the form's unsaved values.
 */
function add(list: readonly Change[], change: Change, base: JsonObject, shape: Shape | undefined): Change[] {
  const view = applyChanges(base, list, shape);
  // A container written whole (an insert's item, a value set or unset) that the change is inside: it goes in there. A
  // list operation on a list set whole goes into that value too.
  const where = change.kind === "op" ? change.op.path : change.path;
  const holder = list.findIndex((c) =>
    c.kind === "op" ? c.op.op === "insert" && isInside(where, pathOf(c)) : change.kind === "op" ? isWithin(where, c.path) : isInside(where, c.path),
  );
  if (holder >= 0) {
    const container = list[holder]!;
    const after = applyChange(view, change, shape);
    const value = getAt(after, pathOf(container), shape);
    const { back: _, ...rest } = container;
    const own: Change = change.back ? container : rest;
    const folded: Change =
      own.kind === "op"
        ? { ...own, op: { ...(own.op as Extract<ListOp, { op: "insert" }>), value: isObject(value) ? value : (own.op as Extract<ListOp, { op: "insert" }>).value } }
        : { ...own, kind: "set", value: value ?? null };
    return list.map((c, i) => (i === holder ? folded : c));
  }
  if (change.kind !== "op") {
    const earlier = list.find((c): c is Extract<Change, { kind: "set" | "unset" }> => c.kind !== "op" && c.path === change.path);
    const kept = list.filter((c) => !(c.kind !== "op" && c.path === change.path) && !isInside(pathOf(c), change.path));
    const dropped = kept.length < list.length - (earlier ? 1 : 0);
    return [...kept, earlier ? { ...change, base: earlier.base } : dropped ? { ...change, base: getAt(base, change.path, shape) } : change];
  }
  const op = change.op;
  if (op.op === "remove") {
    const item = itemPath(op.path, op.key);
    const within = (c: Change) => isWithin(pathOf(c), item);
    // Its insert and its moves go with it, and what was placed beside it stays where it is shown.
    const placed = list.some((c) => c.kind === "op" && pathOf(c) === item) ? placedWithout(list, () => new Set([item]), base, shape) : list;
    const kept = placed.filter((c): c is Change => c !== null && !within(c));
    if (list.some((c) => c.kind === "op" && c.op.op === "insert" && pathOf(c) === item)) return kept;
    // Like a value set whole: over the form's own changes inside the item, the removal is based on the draft's item.
    return [...kept, list.some(within) ? { ...change, base: getAt(base, item, shape) } : change];
  }
  // Beside an item that isn't there (its insert was refused, or taken back): as when someone else took it out (`rebaseOne`).
  const { after, before, ...rest } = op;
  const anchor = after ?? before;
  if (anchor === undefined || getAt(view, itemPath(op.path, anchor), shape) !== undefined) return [...list, change];
  return rest.op === "insert" ? [...list, { ...change, op: rest }] : [...list];
}

/** A list of changes made consistent, as `add` keeps it (used when changes come back from a batch). */
export function normalise(changes: readonly Change[], base: JsonObject, shape?: Shape): Change[] {
  let out: Change[] = [];
  for (const change of changes) out = add(out, change, base, shape);
  return out;
}

/**
 * The form's draft as it stands: what the server last answered (`server`, at `revision`), the batch being sent, the
 * changes the core refused (held, still shown), and the changes not sent yet; plus the conflicts waiting for the
 * person's choice. What the form shows is the server's fields with the batch, the unsent changes and the held ones
 * applied. Held changes come last, whatever comes of a batch: they share no value with the others (typing at one sends
 * it again), and only where their items stand depends on those, so no unsent change is placed beside an item a held one
 * inserts or moves, and those items are placed again (`keepOrder`) whenever something changes the lists under them.
 */
export class EditBuffer {
  server: JsonObject;
  revision: number;
  pending: Change[] = [];
  inflight: Batch | null = null;
  held: Held[] = [];
  conflicts = new Map<string, FieldConflict>();
  /** What Undo took back of the batch on its way, where, and what the form showed after it. */
  private undone: { sent: ReadonlySet<Change>; paths: readonly string[]; shown: JsonObject } | null = null;
  readonly shape: Shape | undefined;
  private readonly newKey: () => string;
  /** The most of each a batch takes (a test makes them small). */
  limits: { ops: number; values: number } = BATCH_LIMITS;
  /** Whether the person is writing at a path now: a conflict there leaves their text in the field. */
  writingAt: ((path: string) => boolean) | null = null;
  /**
   * A newer state of the draft read while a batch was on its way. The batch's answer is taken instead when it is newer;
   * when it is older (a retry answered from the idempotency record, written before the read), this one is the base.
   */
  private later: { fields: JsonObject; revision: number } | null = null;

  constructor(server: JsonObject, revision: number, newKey: () => string = () => crypto.randomUUID(), shape?: Shape) {
    this.server = server;
    this.revision = revision;
    this.newKey = newKey;
    this.shape = shape;
  }

  /**
   * The batch on its way doesn't land, and Undo took back some of it since: that was never written, so it is dropped, and
   * what the form shows there (the undoing, and anything typed since) is worked out again from the draft. Returns what
   * is left of the batch.
   */
  private notLanded(): { change: Change; index: number }[] {
    const sent = (this.inflight?.changes ?? []).map((change, index) => ({ change, index }));
    if (this.undone === null) return sent;
    const { sent: taken, paths, shown: after } = this.undone;
    // Refused changes are none of it (Undo dropped those there): only their items are placed again after.
    const { held } = this;
    const all = this.local();
    this.held = [];
    const at = (c: Change) => paths.some((p) => isWithin(pathOf(c), p) || ((c.kind !== "op" || c.op.op === "remove") && isInside(p, pathOf(c))));
    const shown = this.local();
    const typed = this.pending.filter((c) => !c.back && at(c));
    const rest = sent.filter(({ change }) => !taken.has(change));
    this.undone = null;
    if (this.inflight) this.inflight = { ...this.inflight, changes: rest.map((r) => r.change) };
    this.pending = this.pending.filter((c) => !at(c));
    // Typed in a component or an item Undo had put back, it is in that value: only what changed there since is the person's.
    const since = (c: Change): Change[] => {
      const path = pathOf(c);
      const top = topOf(path);
      if (c.kind === "op" ? c.op.op !== "insert" : !this.holdsOthers(path)) return [c];
      const made = writesTo(this.shape, top, after[top], shown[top]).map((w): Change => (w.kind === "op" ? w : { kind: w.unset ? "unset" : "set", path: w.path, value: w.value, base: undefined }));
      return made.some((w) => !isMove(w) && isWithin(path, pathOf(w))) ? [c] : made.filter((w) => isInside(pathOf(w), path));
    };
    const made = typed.flatMap(since);
    // (A move wrote nothing in its item.)
    const own = (path: string) => made.some((c) => isWithin(pathOf(c), path) || (!isMove(c) && isWithin(path, pathOf(c))));
    for (const top of Object.keys(shown)) {
      for (const w of writesTo(this.shape, top, this.local()[top], shown[top])) this.write(w, !own(w.kind === "op" ? itemPath(w.op.path, opKey(w.op)) : w.path));
    }
    // Typed as the draft had it: still the person's, should someone else have written there.
    for (const c of made) {
      if (c.kind !== "op" && !this.pending.some((p) => !isMove(p) && isWithin(c.path, pathOf(p))) && reachable(this.local(), c.path, this.shape)) this.push({ ...c, base: getAt(this.sentView(), c.path, this.shape) });
    }
    this.held = held;
    this.keepOrder(all);
    return rest;
  }

  /** What the form shows. */
  local(): JsonObject {
    return this.over(this.server);
  }

  /** What the form would show over these fields of the draft. */
  over(fields: JsonObject): JsonObject {
    return this.withTyped(applyChanges(fields, [...(this.inflight?.changes ?? []), ...this.pending, ...this.held.map((h) => h.change)], this.shape));
  }

  /** These fields with what was typed over conflicts, which waits for a decision. */
  private withTyped(fields: JsonObject): JsonObject {
    return [...this.conflicts.values()].reduce((acc, c) => {
      const shown = shownOver(c);
      return shown !== undefined && reachable(acc, c.path, this.shape) ? setAt(acc, c.path, shown, this.shape) : acc;
    }, fields);
  }

  /** Whether typing at a path is typing over a conflict there: a component or a list has places of its own inside it. */
  private overConflict(path: string): FieldConflict | null {
    const c = this.conflicts.get(path);
    if (!c || c.gone || c.op) return null;
    return this.holdsOthers(path) ? null : c;
  }

  /** Whether what is at a path has places of its own inside it: a component, an object, or a list or an item of them. */
  private holdsOthers(path: string): boolean {
    const { kind } = locate(this.server, path, this.shape).field ?? {};
    return kind === "component" || kind === "components" || kind === "object" || kind === "objects";
  }

  /** Whether a conflict leaves the person's text in the field: only a text they are writing, never what has other fields in it. */
  private staysAt(c: FieldConflict): boolean {
    if (c.gone || c.op || !this.writingAt?.(c.path) || this.holdsOthers(c.path)) return false;
    const isText = (value: JsonValue | undefined) => typeof value === "string" || (isObject(value) && value["type"] === "doc");
    return isText(c.mine) || isText(c.theirs);
  }

  /** What the form shows but for the refused changes. */
  private withoutRefused(): JsonObject {
    return applyChanges(this.sentView(), this.pending, this.shape);
  }

  /** Puts the items refused changes insert or move back where `shown` has them. */
  private keepOrder(shown: JsonObject): void {
    if (this.held.some((h) => placing(h.change))) this.held = heldAsShown(this.held, this.withoutRefused(), shown, this.shape);
  }

  /** What the form shows without these refused changes. */
  withoutHeld(dropped: ReadonlySet<Held>): JsonObject {
    const under = this.withoutRefused();
    const held = heldAsShown(this.held.filter((h) => !dropped.has(h)), under, this.local(), this.shape);
    return this.withTyped(applyChanges(under, held.map((h) => h.change), this.shape));
  }

  /** Whether a change was made before what is undone, and stays where `was` still holds it. */
  private earlier(c: Change, was: JsonObject, before: ReadonlySet<string>): boolean {
    if (!before.has(pathOf(c))) return false;
    const value = getAt(was, pathOf(c), this.shape);
    if (c.kind !== "op") return sameAt(value, c.value, locate(this.server, c.path, this.shape).field?.kind);
    if (c.op.op === "remove") return value === undefined;
    const anchor = c.op.after ?? c.op.before;
    return c.op.op === "insert" && sameAt(value, c.op.value, locate(this.server, c.op.path, this.shape).field?.kind)
      && (anchor === undefined || getAt(was, itemPath(c.op.path, anchor), this.shape) !== undefined);
  }

  /** Whether Undo at these paths has an unsent change of the person's, or one on its way, to take back beyond what was unsaved before it opened and what Undo already took back. */
  takesBack(paths: readonly string[], was: JsonObject, before: ReadonlySet<string>): boolean {
    const at = (path: string) => paths.some((p) => isWithin(path, p));
    // A move changes the list's order, not a value: a move made after the field opened is what Undo writes.
    return [...this.pending, ...(this.inflight?.changes ?? [])].some(
      (c) => !c.back && !this.undone?.sent.has(c) && !(c.kind === "op" && c.op.op === "move") && at(pathOf(c)) && !this.earlier(c, was, before),
    );
  }

  /**
   * Undo, at or inside these paths: what isn't saved goes (unsent, refused, in conflict), and these writes go out. Values
   * on their way that `was` doesn't hold are taken back too: should they not land, nothing is asked about them. `before`:
   * the places with something unsaved from before what is undone, which stays where `was` still holds it.
   */
  undo(paths: readonly string[], was: JsonObject, before: ReadonlySet<string>, writes: () => readonly Write[]): readonly Write[] {
    const at = (path: string) => paths.some((p) => isWithin(path, p));
    const earlier = (c: Change): boolean => this.earlier(c, was, before);
    const all = this.local();
    this.pending = normalise(this.pending.filter((c) => !at(pathOf(c)) || earlier(c)), this.sentView(), this.shape);
    this.held = this.held.filter((h) => !at(pathOf(h.change)));
    this.keepOrder(all);
    for (const path of [...this.conflicts.keys()]) if (at(path)) this.conflicts.delete(path);
    let took = false;
    if (this.inflight) {
      const taken = this.inflight.changes.filter((c) => at(pathOf(c)) && !earlier(c));
      // Only a change of the batch taken back belongs to what Undo showed: typing elsewhere stays out of it.
      if (taken.length > 0) {
        this.undone = { sent: new Set([...(this.undone?.sent ?? []), ...taken]), paths: [...(this.undone?.paths ?? []), ...paths], shown: {} };
        took = true;
      }
    }
    const written = writes();
    for (const write of written) this.write(write, true);
    if (took && this.undone) this.undone = { ...this.undone, shown: this.withoutRefused() };
    return written;
  }

  private write(write: Write, back: boolean): void {
    if (write.kind === "op") this.op(write.op, back);
    else this.set(write.path, write.value, write.unset, back);
  }

  /** Whether anything is waiting to be sent (or on its way). */
  get dirty(): boolean {
    return this.pending.length > 0 || this.inflight !== null;
  }

  /** Whether anything typed isn't saved: waiting, on its way, refused and held, or in a conflict. */
  get unsaved(): boolean {
    return this.dirty || this.held.length > 0 || this.conflicts.size > 0;
  }

  /** The server's fields with the batch on its way: what an unsent change is based on. */
  private sentView(): JsonObject {
    return applyChanges(this.server, this.inflight?.changes ?? [], this.shape);
  }

  private push(made: Change): void {
    const shown = made.kind === "op" ? applyChange(this.local(), made, this.shape) : null;
    // Placed beside an item only a refused change puts there: beside the nearest one that stands there without it.
    const refused = placedBy(this.held.map((h) => h.change));
    const [change] = placedWithout([made], () => refused, this.local(), this.shape);
    if (change) this.pending = add(this.pending, change, this.sentView(), this.shape);
    if (shown) this.keepOrder(shown);
  }

  /** Held changes the new change touches go back to the unsent ones first: typing there again sends them again. */
  private release(path: string): void {
    this.sendAgain((h) => isWithin(pathOf(h.change), path) || isWithin(path, pathOf(h.change)));
  }

  /** Puts held changes with the unsent ones, their items where they are shown. */
  private sendAgain(which: (h: Held) => boolean): void {
    const chosen = this.held.filter(which);
    if (chosen.length === 0) return;
    const shown = this.local();
    this.held = this.held.filter((h) => !chosen.includes(h));
    const left = placedBy([...this.held, ...chosen].map((h) => h.change));
    const again = chosen.map(({ change }) => {
      if (change.kind !== "op" || change.op.op === "remove") return change;
      left.delete(pathOf(change));
      const { path, after, before } = change.op;
      return left.has(itemPath(path, after ?? before ?? "")) ? placedAt(change, keysIn(shown, path, this.shape), left) : change;
    });
    this.pending = normalise([...this.pending, ...again], this.sentView(), this.shape);
    this.keepOrder(shown);
  }

  /** Sets (or unsets) a value; typed over a conflict it waits there, so a key never decides one. The lists are replaced, never changed in place, so what the form shows can be cached by identity. */
  set(path: string, value: JsonValue, unset = false, back = false): void {
    const over = back ? null : this.overConflict(path);
    if (over !== null) {
      const { unset: _, ...rest } = over;
      this.conflicts.set(path, over.stays && !over.typed ? { ...rest, mine: value, ...(unset ? { unset } : {}) } : { ...over, typed: { value, ...(unset ? { unset } : {}) } });
      return;
    }
    for (const key of [...this.conflicts.keys()]) if (isWithin(key, path)) this.conflicts.delete(key);
    this.release(path);
    this.push({ kind: unset ? "unset" : "set", path, value, base: getAt(this.sentView(), path, this.shape), ...(back ? { back } : {}) });
  }

  /** Queues a list operation (a removal remembers the item as it was). */
  op(op: ListOp, back = false): void {
    const item = itemPath(op.path, opKey(op));
    // Removing an item settles the conflicts inside it too.
    for (const key of [...this.conflicts.keys()]) if (key === item || (op.op === "remove" && isWithin(key, item))) this.conflicts.delete(key);
    this.release(item);
    this.push({ kind: "op", op, ...(op.op === "remove" ? { base: getAt(this.sentView(), item, this.shape) } : {}), ...(back ? { back } : {}) });
  }

  /**
   * Starts sending: the unsent changes, the first ones up to the core's limits, become the batch on its way (null when
   * there is nothing, or a batch is out). What is left was made after them, so it stands as typed while they were out.
   */
  take(): Batch | null {
    if (this.inflight !== null || this.pending.length === 0) return null;
    const length = batchLength(this.pending, this.limits);
    this.inflight = { changes: this.pending.slice(0, length), idempotencyKey: this.newKey(), baseRevision: this.revision };
    this.pending = this.pending.slice(length);
    return this.inflight;
  }

  /** Records conflicts (a later one at a path replaces an earlier one: its `mine` is the latest typed) and returns them, one per path. */
  private note(conflicts: readonly FieldConflict[]): FieldConflict[] {
    // One open already whose item is gone from the draft since can't be answered with yours any more.
    const shown = this.local();
    for (const [path, c] of this.conflicts) {
      if (c.gone || reachable(shown, path, this.shape)) continue;
      const { theirs: _, op, ...mine } = c;
      if (op) this.conflicts.delete(path);
      else this.conflicts.set(path, { ...mine, theirs: undefined, gone: true });
    }
    // Saved again by someone since: theirs is what the draft holds now, so nobody chooses over a text they weren't shown.
    for (const [path, c] of this.conflicts) {
      const theirs = getAt(this.server, path, this.shape);
      if (!c.gone && !c.op && !sameAt(theirs, c.theirs, locate(this.server, path, this.shape).field?.kind)) this.conflicts.set(path, { ...c, theirs });
    }
    const byPath = new Map<string, FieldConflict>();
    for (const c of conflicts) byPath.set(c.path, this.staysAt(c) ? { ...c, stays: true } : c);
    for (const c of byPath.values()) this.conflicts.set(c.path, c);
    return [...byPath.values()];
  }

  /**
   * Unsent and held changes rebased on a newer state of the draft, the unsent ones after `first` (what of a batch goes
   * again); `adopt` marks those inside what the form itself just wrote.
   */
  private rebaseRest(adopt: (change: Change) => boolean, first: readonly Change[] = [], keepHeld?: (change: Change) => boolean): FieldConflict[] {
    const now = applyChanges(this.server, first, this.shape);
    const { resend, conflicts } = rebase(this.pending, now, this.shape, adopt);
    this.pending = normalise([...first, ...resend], this.server, this.shape);
    this.prune();
    const held: Held[] = [];
    // (An item is placed beside those the changes before it, unsent and held, leave.)
    let view = applyChanges(this.server, this.pending, this.shape);
    for (const h of this.held) {
      if (keepHeld?.(h.change) === true) {
        held.push(h);
        view = applyChange(view, h.change, this.shape);
        continue;
      }
      const r = rebaseOne(h.change, placing(h.change) ? view : now, this.shape, adopt(h.change));
      if (r.keep) {
        held.push({ ...h, change: r.keep });
        view = applyChange(view, r.keep, this.shape);
      }
      if (r.conflict) conflicts.push(r.conflict);
    }
    this.held = held;
    return conflicts;
  }

  /**
   * The batch was written: the server's answer is the new base. Every change not sent yet is rebased on it, so a path
   * someone else changed meanwhile (their change is in the answer) becomes a conflict instead of being written over.
   */
  succeeded(answer: JsonObject, answered: number): FieldConflict[] {
    // A read newer than the answer holds the batch too (it was written at the answer's revision), and maybe more since.
    const { fields, revision } = this.newest(answer, answered);
    // What the batch wrote: values set and items inserted (a move or a removal writes no value, so it adopts nothing).
    // Read later, a place adopts only what nobody wrote there since the answer.
    const sent = (this.inflight?.changes ?? []).flatMap((c) => (c.kind !== "op" || c.op.op === "insert" ? [pathOf(c)] : []));
    const unchanged = (c: Change) => fields === answer
      || sameAt(getAt(fields, pathOf(c), this.shape), getAt(answer, pathOf(c), this.shape), locate(fields, pathOf(c), this.shape).field?.kind);
    this.inflight = null;
    this.undone = null;
    this.server = fields;
    this.revision = Math.max(this.revision, revision);
    return this.note(this.rebaseRest((c) => sent.some((s) => isWithin(pathOf(c), s)) && unchanged(c)));
  }

  /**
   * The draft changed under the batch (a `conflict`, or a refusal over a draft that moved): with the draft read again,
   * the batch's changes that still apply go back to be sent first, the rest of what wasn't saved is rebased on them, and
   * the collisions are returned to be shown (with the latest value typed as yours). Changes in fields someone else has
   * (`claimed`) are held as they were typed instead of being rebased: they meet the draft once the field is the
   * person's again.
   */
  conflicted(read: JsonObject, readAt: number, claimed?: (change: Change) => boolean): FieldConflict[] {
    const { fields: now, revision } = this.newest(read, readAt);
    let sent = this.notLanded().map((s) => s.change);
    this.inflight = null;
    const heldSent = claimed === undefined ? [] : sent.filter(claimed);
    if (claimed !== undefined) sent = sent.filter((c) => !claimed(c));
    const heldPending = claimed === undefined ? [] : this.pending.filter(claimed);
    if (claimed !== undefined) this.pending = this.pending.filter((c) => !claimed(c));
    // A rich text typed on while it was on its way is one change since what was sent was made from: joined in two steps,
    // the first one's words would be neither the draft's nor the person's.
    this.pending = this.pending.map((p) => {
      const s = p.back || p.kind === "op" ? undefined : sent.find((c) => c.kind !== "op" && c.path === p.path);
      if (!s || s.kind === "op" || p.kind === "op" || joinTexts(s.base, p.value, getAt(now, p.path, this.shape)) === null) return p;
      sent = sent.filter((c) => c !== s);
      return { ...p, base: s.base };
    });
    this.server = now;
    this.revision = Math.max(this.revision, revision);
    const first = rebase(sent, now, this.shape);
    // Written over whole (or removed) since: the collision is with that, which is what the form shows.
    // Typed over since with what the draft holds: that is what the person wants there, and there is nothing to ask.
    const settled = (c: FieldConflict, p: Change) => !c.gone && p.kind !== "op" && !p.back && p.path === c.path
      && sameAt(p.value, c.theirs, locate(this.server, p.path, this.shape).field?.kind);
    const collisions = first.conflicts.filter((c) => !this.pending.some((p) => ((p.kind !== "op" || p.op.op === "remove") && isInside(c.path, pathOf(p))) || settled(c, p)));
    // Theirs is what the draft holds, without what of the batch is sent again.
    const rest = this.rebaseRest(() => false, first.resend, claimed).map((c) => (c.gone ? c : { ...c, theirs: getAt(now, c.path, this.shape) }));
    const leased = { code: "refused", reason: "draftLeased", message: "" };
    // What was typed in one field while the batch was out folds into one held change per path.
    const heldTogether = normalise([...heldSent, ...heldPending], this.server, this.shape);
    this.held = [...this.held, ...heldTogether.map((change) => ({ change, refusal: leased }))];
    return this.note([...collisions, ...rest]);
  }

  /**
   * The draft read again from outside (a periodic refresh, a takeover): taken only when it is newer than what the form
   * has and nothing is on its way (that batch's answer is newer still); what isn't saved is rebased on it. `again`: also one
   * the form has, of which it left something out.
   */
  refresh(fields: JsonObject, revision: number, again = false): FieldConflict[] {
    if (again ? revision < this.revision : revision <= this.revision) return [];
    if (this.inflight !== null) {
      if (this.later === null || revision > this.later.revision) this.later = { fields, revision };
      return [];
    }
    this.server = fields;
    this.revision = revision;
    return this.note(this.rebaseRest(() => false));
  }

  /** The batch didn't arrive (a dropped connection, an error): it stays, to be sent again with the same key. */
  failed(): void {
    // Kept as it is: `retry` sends it again.
  }

  /** The batch to send again after a failure (the same idempotency key, so a retry writes once). */
  retry(): Batch | null {
    return this.inflight;
  }

  /**
   * The batch was refused for good. The changes the refusal names (by index; all of them when it names none) are held,
   * with their values still shown; the rest go back to be sent first.
   */
  refuse(named: ReadonlySet<number>, refusalOf: (change: Change, index: number) => Refusal): Held[] {
    const sent = this.notLanded();
    const shown = this.local();
    this.inflight = null;
    const all = named.size === 0;
    const refused = sent.filter(({ index }) => all || named.has(index));
    // A refused move of an item moved (or taken out) again since: nothing is left of it. An item put in and moved since
    // is held as put in, where it is shown.
    const made = [...sent.map((s) => s.change), ...this.pending];
    const inserted = placedBy(refused.map((r) => r.change).filter((c) => !isMove(c)));
    const moot = (c: Change, i: number) => isMove(c) && (inserted.has(pathOf(c)) || (refused.some((r) => r.change === c) && made.slice(i + 1).some((n) => n.kind === "op" && pathOf(n) === pathOf(c))));
    const kept = refused.filter(({ change }) => !moot(change, made.indexOf(change)));
    // What goes on is placed beside none of the items that refused changes put where they are at that point.
    const gone: ReadonlySet<string>[] = [];
    for (const c of made) {
      const now = new Set(gone[gone.length - 1] ?? inserted);
      if (isMove(c) && !inserted.has(pathOf(c))) refused.some((r) => r.change === c) ? now.add(pathOf(c)) : now.delete(pathOf(c));
      gone.push(now);
    }
    const placed = placedWithout(made, (i) => gone[i]!, this.server, this.shape).map((c, i) => (c === null || moot(made[i]!, i) ? null : c));
    const left = (c: Change | null): c is Change => c !== null;
    const rest = placed.slice(0, sent.length).filter((c, i): c is Change => left(c) && !refused.includes(sent[i]!));
    let held = kept.map(({ change, index }) => ({ change, refusal: refusalOf(change, index) }));
    // What was typed since at a refused change's place: a value set again there replaces it (based on what the draft
    // holds), and changes inside it (a value in a refused insert's item) go into it.
    let pending = placed.slice(sent.length).filter(left);
    held = held.flatMap((h) => {
      const at = pathOf(h.change);
      // A refused insert taken out again since: nothing is left of it.
      const since = h.change.kind === "op" && h.change.op.op === "insert" ? pending.find((c) => c.kind === "op" && c.op.op === "remove" && pathOf(c) === at) : undefined;
      if (since) {
        pending = pending.filter((c) => c !== since);
        return [];
      }
      const again = h.change.kind === "op" ? undefined : pending.find((c) => c.kind !== "op" && c.path === at);
      if (again) {
        pending = pending.map((c) => (c === again ? { ...again, base: (h.change as Extract<Change, { kind: "set" | "unset" }>).base } : c));
        return [];
      }
      // A move holds no values: what was typed in its item since goes on being sent.
      if (isMove(h.change)) return [h];
      const within = pending.filter((c) => isInside(pathOf(c), at) || (c.kind === "op" && isWithin(c.op.path, at)));
      if (within.length === 0) return [h];
      const folded = normalise([h.change, ...within], this.server, this.shape);
      if (folded.length !== 1) return [h];
      pending = pending.filter((c) => !within.includes(c));
      return [{ ...h, change: folded[0]! }];
    });
    // A value set whole (or an item removed) since, over a refused change, is based on the draft without it.
    pending = pending.map((c) => (held.some((h) => covers(c, h.change)) ? { ...c, base: getAt(this.server, pathOf(c), this.shape) } : c));
    this.held = [...this.held, ...held];
    this.pending = normalise([...rest, ...pending], this.server, this.shape);
    this.prune();
    this.keepOrder(shown);
    // A newer state read while the batch was out is taken now, as a refresh would have been.
    const later = this.later;
    this.later = null;
    if (later) this.refresh(later.fields, later.revision);
    return held;
  }

  /** The newer of an answer and a state read while the batch was on its way (which is then used up). */
  private newest(fields: JsonObject, revision: number): { fields: JsonObject; revision: number } {
    const later = this.later;
    this.later = null;
    return later !== null && later.revision > revision ? later : { fields, revision };
  }

  /** Held changes inside an item a waiting change removes, or inside a value it sets whole, are moot: they go. */
  private prune(): void {
    this.held = this.held.filter((h) => !this.pending.some((c) => covers(c, h.change)));
  }

  /** Sends held changes again (those at or inside `path`, or all). */
  releaseHeld(path?: string): void {
    this.sendAgain((h) => path === undefined || isWithin(pathOf(h.change), path));
  }

  /** Whether the draft as read has every one of these changes in it. (Of a move it can't be told.) */
  isIn(changes: readonly Change[], fields: JsonObject): boolean {
    return changes.every((change) => {
      if (change.kind !== "op") return sameAt(getAt(fields, change.path, this.shape) ?? null, change.value ?? null, locate(fields, change.path, this.shape).field?.kind);
      return !isMove(change) && (getAt(fields, pathOf(change), this.shape) !== undefined) === (change.op.op === "insert");
    });
  }

  /** Whether the item or value at a path stands in an unsent change that holds more than it, or isn't sent itself. */
  holdsUnsent(path: string): boolean {
    return getAt(this.sentView(), path, this.shape) === undefined ||
      this.pending.some((c) => isInside(path, pathOf(c)) && (c.kind === "op" ? c.op.op === "insert" : c.kind === "set"));
  }

  /**
   * Takes back an unsent removal of a list item: its remove op goes, and the item is shown again as `item` was.
   * Returns false when no unsent removal of that item is waiting.
   */
  takeBackRemoval(opPath: string, key: string, item: JsonObject): boolean {
    const itemAt = itemPath(opPath, key);
    const match = (c: Change) => isRemovalAt(c, itemAt);
    let found = false;
    if (this.pending.some(match)) {
      this.pending = normalise(this.pending.filter((c) => !match(c)), this.sentView(), this.shape);
      found = true;
    }
    if (this.held.some((h) => match(h.change))) {
      this.held = this.held.filter((h) => !match(h.change));
      found = true;
    }
    if (!found) return false;
    const shown = getAt(this.local(), itemAt, this.shape);
    if (shown === undefined) {
      // It was inserted here and removed here: put it back at the end.
      this.pending = add(this.pending, { kind: "op", op: { op: "insert", path: opPath, value: item } }, this.sentView(), this.shape);
    } else if (!same(shown, item)) {
      // Keep what was typed in it before it was removed.
      this.pending = add(this.pending, { kind: "set", path: itemAt, value: item, base: getAt(this.sentView(), itemAt, this.shape) }, this.sentView(), this.shape);
    }
    return true;
  }

  /**
   * Takes back an unsent removal of a single value (a component cleared to null): its clear goes, and the value
   * is shown as `item` was. Returns false when no unsent removal there is waiting.
   */
  takeBackValueRemoval(path: string, item: JsonValue): boolean {
    const match = (c: Change) => isRemovalAt(c, path);
    let found = false;
    if (this.pending.some(match)) {
      this.pending = normalise(this.pending.filter((c) => !match(c)), this.sentView(), this.shape);
      found = true;
    }
    if (this.held.some((h) => match(h.change))) {
      this.held = this.held.filter((h) => !match(h.change));
      found = true;
    }
    if (!found) return false;
    if (!same(getAt(this.local(), path, this.shape), item)) {
      this.pending = add(this.pending, { kind: "set", path, value: item, base: getAt(this.sentView(), path, this.shape) }, this.sentView(), this.shape);
    }
    return true;
  }

  /**
   * Takes back a removal whose failed write is waiting for a retry: the remove (or clear) leaves the failed batch
   * or held changes, so it is never sent again. Returns false when no such change is waiting.
   */
  takeBackFailedRemoval(path: string): boolean {
    const match = (c: Change) => isRemovalAt(c, path);
    let found = false;
    if (this.inflight !== null) {
      const changes = this.inflight.changes.filter((c) => !match(c));
      if (changes.length !== this.inflight.changes.length) {
        this.inflight = changes.length === 0 ? null : { ...this.inflight, changes, idempotencyKey: this.newKey() };
        found = true;
      }
    }
    if (this.held.some((h) => match(h.change))) {
      this.held = this.held.filter((h) => !match(h.change));
      found = true;
    }
    if (!found) return false;
    this.keepOrder(this.local());
    return true;
  }

  /** Drops held changes (those at or inside `path`, or all): the form shows the saved values there. */
  discardHeld(path?: string): void {
    const shown = this.local();
    this.held = this.held.filter((h) => !(path === undefined || isWithin(pathOf(h.change), path)));
    this.keepOrder(shown);
  }

  /** Keeps yours after a conflict: set again (or removed again) on the draft as it is now. A value whose place went can't be. */
  keepMine(path: string): void {
    const conflict = this.conflicts.get(path);
    if (!conflict || conflict.gone) return;
    this.conflicts.delete(path);
    if (conflict.op) this.op(conflict.op);
    else this.set(path, sidesOf(conflict)?.pick("mine") ?? conflict.mine, conflict.unset === true);
  }

  /** Keeps both after a conflict in a text: what is saved, and yours after it. */
  keepBoth(path: string): void {
    const conflict = this.conflicts.get(path);
    const both = conflict ? bothOf(conflict, this.newKey) : null;
    if (both === null) return;
    this.conflicts.delete(path);
    this.set(path, both);
  }

  /** Keeps what was typed in the field since the conflict came: a third value, sent now. */
  keepTyped(path: string): void {
    const conflict = this.conflicts.get(path);
    if (!conflict?.typed || conflict.gone) return;
    this.conflicts.delete(path);
    this.set(path, conflict.typed.value, conflict.typed.unset === true);
  }

  /** Takes theirs after a conflict: yours goes, but for what you changed in a rich text where they didn't. */
  takeTheirs(path: string): void {
    const conflict = this.conflicts.get(path);
    this.conflicts.delete(path);
    const text = conflict ? sidesOf(conflict)?.pick("theirs") : undefined;
    if (text !== undefined && !same(text, getAt(this.server, path, this.shape))) this.set(path, text);
  }

  /**
   * A value typed over a place someone else changed since the person saw it: a conflict at once (yours and theirs),
   * never a change to send. What was waiting or held at the place is what was typed there before: it goes with it.
   */
  collide(path: string, mine: JsonValue): FieldConflict {
    const at = (c: Change) => c.kind !== "op" && c.path === path;
    this.pending = this.pending.filter((c) => !at(c));
    this.held = this.held.filter((h) => !at(h.change));
    const conflict: FieldConflict = { path, mine, theirs: getAt(this.server, path, this.shape), ...(reachable(this.server, path, this.shape) ? {} : { gone: true }) };
    this.conflicts.set(path, conflict);
    return conflict;
  }

  /** Changes of a value at a path that were based on `from` are based on `to`: what the person saw there as they typed. */
  basedOn(path: string, from: JsonValue | undefined, to: JsonValue | undefined): void {
    const move = (c: Change): Change => (c.kind !== "op" && c.path === path && sameAt(c.base, from, locate(this.server, path, this.shape).field?.kind) ? { ...c, base: to } : c);
    this.pending = this.pending.map(move);
    if (this.inflight) this.inflight = { ...this.inflight, changes: this.inflight.changes.map(move) };
  }

  /**
   * What isn't saved as changes, each with what it was made from, to be made on another draft (`takeUp`). Those on their way
   * are marked: they may be saved though no answer came, and what was typed after them is based on them.
   * A value that waits for a choice goes as the person's, with what was typed over it: met by another value there, it waits
   * for one again.
   */
  unsavedChanges(): KeptChange[] {
    const waiting = [...this.conflicts.values()].flatMap((c): KeptChange[] => {
      if (c.op) return [];
      return [{ kind: c.unset ? "unset" : "set", path: c.path, value: c.mine, base: "base" in c ? c.base : c.mine, ...(c.typed ? { typed: { ...c.typed, over: c.theirs } } : {}) }];
    });
    const sent = (this.inflight?.changes ?? []).map((c): KeptChange => ({ ...c, sent: true }));
    return [...sent, ...this.pending, ...this.held.map((h) => h.change), ...waiting];
  }

  /** Goes on over another draft, whatever its revision, with these changes made on it as after a conflict. */
  takeUp(changes: readonly KeptChange[], fields: JsonObject, revision: number): FieldConflict[] {
    this.clear();
    this.undone = null;
    this.server = fields;
    this.revision = revision;
    // An item there already was saved after all.
    const left = changes.filter((c) => c.kind !== "op" || c.op.op !== "insert" || getAt(fields, pathOf(c), this.shape) === undefined);
    const part = (sent: boolean) => left.filter((c) => (c.sent === true) === sent).map(({ sent: _, typed: __, ...c }): Change => c);
    this.inflight = { changes: part(true), idempotencyKey: this.newKey(), baseRevision: revision };
    this.pending = part(false);
    const conflicts = this.conflicted(fields, revision);
    for (const { path, typed } of left.flatMap((c) => (c.kind !== "op" && c.typed ? [{ path: c.path, typed: c.typed }] : []))) {
      const { over, ...value } = typed;
      const met = this.conflicts.get(path);
      if (met) this.conflicts.set(path, { ...met, typed: value });
      else {
        // Nothing to choose any more: it is a change like another, of what the person saw as they typed it.
        const again = rebase([{ kind: value.unset ? "unset" : "set", path, value: value.value, base: over }], this.local(), this.shape);
        this.pending = normalise([...this.pending, ...again.resend], fields, this.shape);
        conflicts.push(...this.note(again.conflicts));
      }
    }
    return conflicts;
  }

  /** Drops everything that isn't saved: the form shows the draft as it was last read. */
  clear(): void {
    this.pending = [];
    this.inflight = null;
    this.held = [];
    this.conflicts = new Map();
    this.later = null;
  }
}
