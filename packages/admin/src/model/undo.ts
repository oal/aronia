// Undo changes of a field open over the page (M23, docs/spec/13-admin.md#on-the-page), as one three-way
// merge: `was`, what the field would hold without what the person changed, is merged with every change that isn't theirs
// as it comes, so undoing is writing what still differs from it. What someone else wrote is in `was` by then, and stays.
// Lists merge item by item and objects field by field, as `entries.update` writes them; anything else is one value. The
// session keeps the tracking (`EditorSession.trackUndo`). Pure, as patch.ts.
import type { JsonValue } from "@aronia-cms/client";
import { isObject, type JsonObject } from "./diff.js";
import { joinTexts } from "./joinText.js";
import { childPath, intoField, intoItem, itemPath, keyOf, rootOf, same, type ListOp, type Position, type Shape } from "./patch.js";

type Value = JsonValue | undefined;
type Win = "ours" | "theirs";

/** What writes a value back: a value at a path (or the field's default, for one that can't hold null), or a list operation. */
export type Write = { kind: "set"; path: string; value: JsonValue; unset: boolean } | { kind: "op"; op: ListOp };

const eq = (a: Value, b: Value) => a === b || same(a, b);

function listOf(at: Position, value: Value): readonly JsonValue[] | null {
  if (at.field?.kind !== "components" && at.field?.kind !== "objects") return null;
  if (value === null || value === undefined) return [];
  return Array.isArray(value) && value.every((i) => keyOf(i) !== null) ? value : null;
}

/** What holds the fields of an object, an item or a single component, where they are this entry's to write. */
function fieldsIn(at: Position, value: Value): JsonObject | null {
  if (!isObject(value) || (!at.wrapped && at.field?.kind !== "object")) return null;
  if (!at.wrapped) return value;
  const sys = value["sys"];
  const shared = typeof value["ref"] === "string" || (isObject(sys) && typeof sys["ref"] === "string");
  return !shared && isObject(value["fields"]) ? value["fields"] : null;
}

/** Whether two holders are the same one (a component replaced by another is another value). */
const sameHolder = (at: Position, a: Value, b: Value) => !at.wrapped || (isObject(a) && isObject(b) && a["key"] === b["key"] && a["type"] === b["type"]);

/** Another component put in its place still takes a change made inside the one before (the change went there). */
const sameType = (a: Value, b: Value) => isObject(a) && isObject(b) && a["type"] === b["type"];

function mergeAt(shape: Shape | undefined, at: Position, base: Value, ours: Value, theirs: Value, win: Win, whole: boolean, saved: Value): Value {
  if (eq(theirs, base)) return ours;
  if (eq(ours, base) || eq(ours, theirs)) return theirs;
  const [b, o, t] = [listOf(at, base), listOf(at, ours), listOf(at, theirs)];
  if (b && o && t) return mergeList(shape, at, b, o, t, win, whole, listOf(at, saved) ?? []);
  const [bf, of, tf] = [fieldsIn(at, base), fieldsIn(at, ours), fieldsIn(at, theirs)];
  if (!bf || !of || !tf || !sameHolder(at, base, ours) || (at.wrapped && !sameType(base, theirs)) || (whole && !sameHolder(at, base, theirs))) {
    // Changes of a rich text in different blocks: both.
    const joined = joinTexts(base, ours, theirs);
    if (joined?.certain) return joined.pick("mine");
    return win === "ours" ? ours : (saved ?? theirs);
  }
  const sf = sameHolder(at, theirs, saved) ? fieldsIn(at, saved) : null;
  const fields: JsonObject = {};
  for (const key of new Set([...Object.keys(tf), ...Object.keys(of)])) {
    const value = mergeAt(shape, intoField(shape, at, key, tf[key]), bf[key], of[key], tf[key], win, whole, sf?.[key]);
    if (value !== undefined) fields[key] = value;
  }
  return at.wrapped ? { ...(theirs as JsonObject), fields } : fields;
}

function mergeList(shape: Shape | undefined, at: Position, base: readonly JsonValue[], ours: readonly JsonValue[], theirs: readonly JsonValue[], win: Win, whole: boolean, saved: readonly JsonValue[]): JsonValue[] {
  const byKey = (list: readonly JsonValue[]) => new Map(list.map((i) => [keyOf(i)!, i]));
  const [b, o, t, s] = [byKey(base), byKey(ours), byKey(theirs), byKey(saved)];
  const merged = new Map<string, JsonValue>();
  for (const key of new Set([...t.keys(), ...o.keys()])) {
    const [inBase, inOurs, inTheirs] = [b.get(key), o.get(key), t.get(key)];
    if (inOurs !== undefined && inTheirs !== undefined) merged.set(key, mergeAt(shape, intoItem(at, inTheirs), inBase, inOurs, inTheirs, win, whole, s.get(key)) ?? inTheirs);
    // On one side only: new there, or taken out on the other, which stands unless this side changed it and wins.
    else if (inTheirs !== undefined) {
      if (inBase === undefined) merged.set(key, inTheirs);
      else if (win === "theirs" && !eq(inTheirs, inBase)) merged.set(key, s.get(key) ?? inTheirs);
    } else if (inBase === undefined || (win === "ours" && !eq(inOurs, inBase))) merged.set(key, inOurs!);
  }
  // The order of the side that moved something (the winner's, where both did), each item only the other has right after
  // the nearest one before it there (or last, where it is last there).
  const common = (list: Map<string, JsonValue>) => [...list.keys()].filter((k) => b.has(k) && o.has(k) && t.has(k)).join();
  const [oursMoved, theirsMoved] = [common(o) !== common(b), common(t) !== common(b)];
  const [first, other] = oursMoved && (win === "ours" || !theirsMoved) ? [o, t] : [t, o];
  const order = [...first.keys()].filter((k) => merged.has(k));
  const others = [...other.keys()].filter((k) => merged.has(k));
  others.forEach((key, i) => {
    if (first.has(key)) return;
    if (!others.slice(i).some((k) => first.has(k))) order.push(key);
    else order.splice(i === 0 ? 0 : order.indexOf(others[i - 1]!) + 1, 0, key);
  });
  return order.map((k) => merged.get(k)!);
}

/**
 * A top field's value with two changes of `base` in it, `ours` and `theirs`; where both changed the same value (or one
 * changed an item the other took out), `win` says whose stands. `whole`: a component `theirs` put in another's place is
 * theirs whole, and takes no change made inside the one before. `saved`: the field without what isn't saved, which
 * `theirs` may hold too: where theirs stands over `ours`, it stands as it is there.
 */
export function merge(shape: Shape | undefined, field: string, base: Value, ours: Value, theirs: Value, win: Win, whole = false, saved?: Value): Value {
  return mergeAt(shape, intoField(shape, rootOf(shape), field, theirs), base, ours, theirs, win, whole, saved);
}

function writesAt(shape: Shape | undefined, at: Position, path: string, from: Value, to: Value, out: Write[]): void {
  if (eq(from, to)) return;
  const [f, t] = [listOf(at, from), listOf(at, to)];
  if (f && t) {
    const wanted = new Map(t.map((i) => [keyOf(i)!, i]));
    for (const item of f) if (!wanted.has(keyOf(item)!)) out.push({ kind: "op", op: { op: "remove", path, key: keyOf(item)! } });
    // What the list holds as the operations go: each item right after the one before it.
    const now = f.map((i) => keyOf(i)!).filter((k) => wanted.has(k));
    [...wanted].forEach(([key, item], i) => {
      if (now[i] === key) return;
      const place = i > 0 ? { after: now[i - 1]! } : now.length > 0 ? { before: now[0]! } : {};
      const at = now.indexOf(key);
      out.push({ kind: "op", op: at < 0 ? { op: "insert", path, value: item as JsonObject, ...place } : { op: "move", path, key, ...place } });
      if (at >= 0) now.splice(at, 1);
      now.splice(i, 0, key);
    });
    for (const item of f) {
      const back = wanted.get(keyOf(item)!);
      if (back !== undefined) writesIn(shape, intoItem(at, back), itemPath(path, keyOf(item)!), item, back, out);
    }
  } else if (!writesIn(shape, at, path, from, to, out)) {
    // Null where the field can't hold it is its default, which the core restores on `unset` only.
    const unset = to === undefined || (to === null && at.field?.nullable === false);
    out.push({ kind: "set", path, value: to ?? null, unset });
  }
}

/** The writes inside an object, an item or a component; false where the two aren't the same one. */
function writesIn(shape: Shape | undefined, at: Position, path: string, from: Value, to: Value, out: Write[]): boolean {
  const [f, t] = [fieldsIn(at, from), fieldsIn(at, to)];
  if (!f || !t || !sameHolder(at, from, to)) return false;
  for (const key of new Set([...Object.keys(t), ...Object.keys(f)])) writesAt(shape, intoField(shape, at, key, t[key]), childPath(path, key), f[key], t[key], out);
  return true;
}

/** What to write for a top field that holds `from` to hold `to`. */
export function writesTo(shape: Shape | undefined, field: string, from: Value, to: Value): Write[] {
  const out: Write[] = [];
  writesAt(shape, intoField(shape, rootOf(shape), field, to), field, from, to, out);
  return out;
}
