// Undo changes of a field open over the page (M23): takes back what the person changed since it opened (`was` to
// `last`), and nothing else. A list is undone item by item (`entries.update`'s operations by key, as the list's own
// editor writes), so what someone else did to its other items meanwhile stays.
import type { JsonValue } from "@aronia-cms/client";
import { isObject, type JsonObject } from "../../model/diff.js";
import { childPath, itemPath, same, type ListOp } from "../../model/patch.js";

export interface UndoWriter {
  /** Sets a value back; undefined: what it held was nothing at all (the field goes back to its default). */
  set: (path: string, value: JsonValue | undefined) => void;
  op: (op: ListOp) => void;
}

type Item = JsonObject & { key: string };

function keyed(value: JsonValue | undefined): Item[] | null {
  if (!Array.isArray(value)) return null;
  const items = value.filter((v): v is Item => isObject(v) && typeof v["key"] === "string");
  return items.length === value.length ? items : null;
}

/** An item whose fields are written at their own paths (not a shared component, whose fields are its entry's). */
function open(item: JsonObject): boolean {
  const sys = item["sys"];
  return isObject(item["fields"]) && typeof item["ref"] !== "string" && !(isObject(sys) && typeof sys["ref"] === "string");
}

/** Takes the change from `was` to `last` back at a path. */
export function undoChange(path: string, was: JsonValue | undefined, last: JsonValue | undefined, write: UndoWriter): void {
  if (same(was, last)) return;
  const before = keyed(was);
  const after = keyed(last);
  if (before !== null && after !== null && before.length + after.length > 0) {
    undoList(path, before, after, write);
    return;
  }
  if (path.endsWith("]") && isObject(was) && isObject(last)) undoFields(path, was, last, write);
  else write.set(path, was);
}

function undoFields(path: string, was: JsonObject, last: JsonObject, write: UndoWriter): void {
  const before = isObject(was["fields"]) ? was["fields"] : {};
  const after = isObject(last["fields"]) ? last["fields"] : {};
  for (const key of new Set([...Object.keys(before), ...Object.keys(after)])) undoChange(childPath(path, key), before[key], after[key], write);
}

function undoList(path: string, before: readonly Item[], after: readonly Item[], write: UndoWriter): void {
  const had = new Map(before.map((i) => [i.key, i]));
  for (const item of after) if (!had.has(item.key)) write.op({ op: "remove", path, key: item.key });
  // What the list holds as the operations go, so each item is put back right after the one before it.
  const now = after.filter((i) => had.has(i.key)).map((i) => i.key);
  before.forEach((item, i) => {
    const after = before[i - 1]?.key;
    const at = now.indexOf(item.key);
    const place = after !== undefined ? { after } : now.length > 0 && now[0] !== item.key ? { before: now[0]! } : {};
    if (at < 0) write.op({ op: "insert", path, value: item, ...place });
    else if (at !== i) write.op({ op: "move", path, key: item.key, ...place });
    else return;
    if (at >= 0) now.splice(at, 1);
    now.splice(i, 0, item.key);
  });
  for (const item of after) {
    const was = had.get(item.key);
    if (was && open(was) && open(item)) undoFields(itemPath(path, item.key), was, item, write);
  }
}
