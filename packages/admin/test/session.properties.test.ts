// Model-based property test of the editor's saving (EditorSession over EditBuffer, docs/spec/13-admin.md#saving).
// A simulated host implements entries.update's patch semantics as the core does (ops by key applied first, sets on
// top, outer paths first; badPath, not_found (no pointer, as the core's) and badInput refusals with the core's pointers;
// a refused value named by an index-based `/fields/…` pointer counted in the draft with the patch applied; conflicts per
// top-level field since the patch's base revision; a closed changeset; idempotency keys). It keeps the draft as the core
// stores it and expands it on every read as the core does: a reference is a stub with its entry's published title, a
// shared component carries its entry's fields, an embedded one `sys: { ref: null }`, so publishing a referenced entry
// changes what a read returns without a write to this entry. A second writer ("Kari") changes the draft between the
// form's steps. Random interleavings of typing, references chosen, list operations, sends, answers (lost requests, lost
// responses, retries), Kari's writes, referenced entries published, stale and fresh refreshes, conflict choices,
// refused changes and the form's own writes through other operations (restoring a version, resolving a conflict marker:
// `serverWrite`), and edits in place on the preview's page (which keeps the text it showed as the edit started, maybe a
// newer state than the form has read) check:
//
// - no write of Kari's is ever overwritten unseen: every value (or item) the form's accepted patches change was what
//   the form based the change on;
// - the form never shows an older state of the draft than it already showed;
// - every value typed ends up saved, waiting, held as refused (still shown), or shown in a conflict, never lost;
// - every patch is one the core's grammar accepts (no set inside an item the patch removes, no op on a value the
//   patch also sets, set and unset apart), and names no item that the draft it is based on, with the operations before
//   it, doesn't have;
// - a list operation shows the list with only that done to it, what is written alone is saved in the order shown, and
//   neither a send nor what comes of it (an answer, a refusal, a conflict elsewhere, trying again) changes the order;
// - every conflict the form shows is at a place another writer changed (a referenced entry published is no change), and
//   none is over a value the person typed over since with what the draft holds;
// - a refusal's message is held on the change it names (its index-based pointers read against the patched draft), and
//   the change it names is held.
//
// ARONIA_PROPERTY_ITERATIONS runs it longer (the default keeps the suite fast); a failure prints a seed that
// Last, a formatted text two people write in, which is joined block by block: no word of either goes unless someone took it out
// or chose against it, also over a reload.
// ARONIA_PROPERTY_SEED replays.
import fc from "fast-check";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { AroniaError, type JsonValue } from "@aronia-cms/client";
import { describe, expect, it } from "vitest";
import { canonical, isObject, type JsonObject } from "../src/model/diff.js";
import { identityOf, isWithin, parsePath, pathOf, topOf, type Change, type EditBuffer, type KeptChange, type ListOp, type Patch, type Segment, type Shape } from "../src/model/patch.js";
import { EditorSession, type Choice, type Entry } from "../src/editor/session.js";
import type { Lease } from "../src/editor/lease.js";
import { sessionOptions } from "../src/editor/useFormValue.js";
import { readForm } from "../src/model/form.js";
import { matchedHost, matchedIds, matchedManifest, matchedWorld } from "../testing/matchedFixtures.js";
import { fakeHost, servicesFor } from "../testing/fakeHost.js";

// ---- The model: an article with text, a component list, an object and a single component holding a list and an object.

type Kind = { kind: "text" } | { kind: "ref" } | { kind: "components" } | { kind: "component" } | { kind: "object"; object: string } | { kind: "objects"; object: string };

const TYPES: { [type: string]: { [field: string]: Kind } } = {
  article: {
    heading: { kind: "text" },
    summary: { kind: "text" },
    author: { kind: "ref" },
    sections: { kind: "components" },
    seo: { kind: "object", object: "SeoMeta" },
    box: { kind: "component" },
  },
  hero: { headline: { kind: "text" } },
  quote: { text: { kind: "text" } },
  factBox: { title: { kind: "text" }, facts: { kind: "objects", object: "Fact" }, source: { kind: "object", object: "Source" } },
};
const OBJECTS: { [object: string]: { [field: string]: Kind } } = { SeoMeta: { title: { kind: "text" } }, Fact: { text: { kind: "text" } }, Source: { name: { kind: "text" } } };

const shape: Shape = {
  root: { type: "article" },
  field: (scope, key) => {
    const kind = ("type" in scope ? TYPES[scope.type] : OBJECTS[scope.object])?.[key];
    return kind ? { kind: kind.kind, object: "object" in kind ? kind.object : null } : undefined;
  },
};

/** The draft as the core stores it: a reference by id, a shared component by its entry (`ref`). */
const start = (): JsonObject => ({
  heading: "Hello",
  summary: "Sum",
  author: { id: "A1" },
  sections: [
    { key: "s1", type: "hero", fields: { headline: "H1" } },
    { key: "s2", type: "quote", fields: { text: "Q1" } },
    { key: "s3", type: "hero", ref: "R1" },
  ],
  seo: { title: "T" },
  box: { key: "b1", type: "factBox", fields: { title: "Box", facts: [{ key: "f1", fields: { text: "F1" } }], source: { name: "N" } } },
});

const BAD_MESSAGE = "BAD isn't allowed";

// ---- The host's own navigation (written apart from the admin's path functions, from the model's tables).

const clone = <T extends JsonValue>(v: T): T => JSON.parse(JSON.stringify(v)) as T;
const same = (a: JsonValue | undefined, b: JsonValue | undefined) => canonical(a ?? null) === canonical(b ?? null);

/** A value as the core stores it (what a write keeps of what a read expanded): a stub is its id, a shared component its ref, an embedded one without `sys`. */
function stored(value: JsonValue | undefined): JsonValue | undefined {
  if (Array.isArray(value)) return value.map((v) => stored(v) ?? null);
  if (!isObject(value)) return value;
  if (typeof value["id"] === "string") return { id: value["id"] };
  const sys = value["sys"];
  if (isObject(sys) && typeof sys["ref"] === "string") return { key: value["key"] ?? null, type: value["type"] ?? null, ref: sys["ref"] };
  const out: JsonObject = {};
  for (const [k, v] of Object.entries(value)) if (k !== "sys") out[k] = stored(v) ?? null;
  return out;
}

/** Whether two values are the same draft content (the host's own comparison, apart from the admin's). */
const sameStored = (a: JsonValue | undefined, b: JsonValue | undefined) => same(stored(a), stored(b));

/** Whether an item is a shared component (its fields are its entry's: not this entry's to write). */
const isShared = (item: JsonValue | undefined) => isObject(item) && (typeof item["ref"] === "string" || (isObject(item["sys"]) && typeof item["sys"]["ref"] === "string"));

interface Place {
  fields: { [field: string]: Kind } | undefined;
  wrapped: boolean;
  list: Kind | undefined;
}

const ROOT: Place = { fields: TYPES["article"], wrapped: false, list: undefined };

function placeOfField(kind: Kind | undefined, value: JsonValue | undefined): Place {
  if (kind?.kind === "component") return { fields: isObject(value) && typeof value["type"] === "string" ? TYPES[value["type"]] : undefined, wrapped: true, list: undefined };
  if (kind?.kind === "object") return { fields: OBJECTS[kind.object], wrapped: false, list: undefined };
  return { fields: undefined, wrapped: false, list: kind };
}

function placeOfItem(list: Kind | undefined, item: JsonValue): Place {
  if (list?.kind === "objects") return { fields: OBJECTS[list.object], wrapped: true, list: undefined };
  return { fields: isObject(item) && typeof item["type"] === "string" ? TYPES[item["type"]] : undefined, wrapped: true, list: undefined };
}

/** The value at a path, and whether every step on the way is there (the core's path resolution). */
function hostGet(fields: JsonObject, path: string): { found: boolean; value: JsonValue | undefined } {
  let current: JsonValue | undefined = fields;
  let place = ROOT;
  for (const s of parsePath(path)) {
    if ("key" in s) {
      if (!Array.isArray(current)) return { found: false, value: undefined };
      const item: JsonValue | undefined = current.find((i) => isObject(i) && i["key"] === s.key);
      if (item === undefined) return { found: false, value: undefined };
      place = placeOfItem(place.list, item);
      current = item;
      continue;
    }
    if (!isObject(current)) return { found: false, value: undefined };
    const holder: JsonValue | undefined = place.wrapped ? current["fields"] : current;
    const kind = place.fields?.[s.field];
    if (!isObject(holder) || !kind) return { found: false, value: undefined };
    current = holder[s.field];
    place = placeOfField(kind, current);
  }
  return { found: true, value: current };
}

const FAIL = Symbol("unreachable");

function put(current: JsonValue | undefined, segments: readonly Segment[], value: JsonValue, place: Place): JsonValue | typeof FAIL {
  const [head, ...rest] = segments;
  if (head === undefined) return value;
  if ("key" in head) {
    if (!Array.isArray(current)) return FAIL;
    const index = current.findIndex((i) => isObject(i) && i["key"] === head.key);
    if (index < 0) return FAIL;
    const next = put(current[index], rest, value, placeOfItem(place.list, current[index]!));
    if (next === FAIL) return FAIL;
    return current.map((item, i) => (i === index ? next : item));
  }
  if (!isObject(current)) return FAIL;
  const holder: JsonValue | undefined = place.wrapped ? current["fields"] : current;
  const kind = place.fields?.[head.field];
  if (!isObject(holder) || !kind) return FAIL;
  const next = put(holder[head.field], rest, value, placeOfField(kind, holder[head.field]));
  if (next === FAIL) return FAIL;
  const written = { ...holder, [head.field]: next };
  return place.wrapped ? { ...current, fields: written } : written;
}

function hostSet(fields: JsonObject, path: string, value: JsonValue): JsonObject | null {
  const next = put(fields, parsePath(path), value, ROOT);
  return next === FAIL || !isObject(next) ? null : next;
}

/** The JSON pointer (below the fields) of the value a path names: `/sections/2/fields/headline`. Null where it leads nowhere. */
function hostPointer(fields: JsonObject, path: string): string | null {
  let current: JsonValue | undefined = fields;
  let place = ROOT;
  let pointer = "";
  for (const s of parsePath(path)) {
    if ("key" in s) {
      if (!Array.isArray(current)) return null;
      const index = current.findIndex((i) => isObject(i) && i["key"] === s.key);
      if (index < 0) return null;
      place = placeOfItem(place.list, current[index]!);
      current = current[index];
      pointer += `/${index}`;
      continue;
    }
    if (!isObject(current)) return null;
    const holder: JsonValue | undefined = place.wrapped ? current["fields"] : current;
    if (!isObject(holder)) return null;
    pointer += place.wrapped ? `/fields/${s.field}` : `/${s.field}`;
    current = holder[s.field];
    place = placeOfField(place.fields?.[s.field], current);
  }
  return pointer;
}

/** The pointers (below `prefix`) of every BAD value in a value. */
function badPointers(value: JsonValue | undefined, prefix: string): string[] {
  if (value === "BAD") return [prefix];
  if (Array.isArray(value)) return value.flatMap((v, i) => badPointers(v, `${prefix}/${i}`));
  if (isObject(value)) return Object.entries(value).flatMap(([k, v]) => badPointers(v, `${prefix}/${k}`));
  return [];
}

/** A `/fields/…` pointer as a path by keys, read against these fields (the host's own reading, for the form's `locate`). */
function hostLocate(pointer: string, fields: JsonObject): string | null {
  const parts = pointer.split("/").slice(1);
  if (parts[0] !== "fields") return null;
  let current: JsonValue | undefined = fields;
  let path = "";
  for (const part of parts.slice(1)) {
    if (Array.isArray(current)) {
      const item: JsonValue | undefined = current[Number(part)];
      if (!isObject(item) || typeof item["key"] !== "string") break;
      path += `[k:${item["key"]}]`;
      current = item;
      continue;
    }
    if (!isObject(current)) break;
    if (part === "fields" && typeof current["key"] === "string") {
      current = current["fields"];
      continue;
    }
    path += path.length === 0 ? part : `.${part}`;
    current = current[part];
  }
  return path.length > 0 ? path : null;
}

const inside = (path: string, outer: string) => path.length > outer.length && path.startsWith(outer) && (path[outer.length] === "." || path[outer.length] === "[");
const depth = (path: string) => [...path].filter((c) => c === "." || c === "[").length;
const containsBad = (v: JsonValue | undefined): boolean =>
  v === "BAD" || (Array.isArray(v) ? v.some(containsBad) : isObject(v) ? Object.values(v).some(containsBad) : false);

function problem(status: number, code: "usage" | "not_found" | "conflict" | "validation" | "unavailable" | "refused", reason: string, errors: { pointer: string; code: string; message: string }[] = []) {
  return new AroniaError({ title: reason, status, code, reason, detail: `${code}/${reason}`, hint: null, fix: null, errors });
}

// ---- The simulated host.

interface Violation {
  kind: string;
  detail: string;
}

class Host {
  /** The draft as stored. */
  fields = start();
  /** The draft of the entry's other language, whose matched lists carry with this language's writes. */
  other = start();
  revision = 3;
  fieldRevision = new Map<string, number>();
  history: { revision: number; fields: JsonObject }[] = [{ revision: 3, fields: start() }];
  closed = false;
  stored = new Map<string, { fields: JsonObject; revision: number }>();
  violations: Violation[] = [];
  /** Referenced entries as published: authors' titles, the shared component's fields. */
  titles: { [id: string]: string } = { A1: "Ann", A2: "Bo" };
  shared: { [id: string]: JsonObject } = { R1: { headline: "Shared" } };
  /** Places (by key path) another writer changed: Kari, or the form's own writes through other operations. */
  othersChanged = new Set<string>();
  /** The revisions such a write made. */
  othersRevisions: number[] = [];
  /** Keys for items the other language adds. */
  private otherItem = 0;
  /** The form's last patch: refused for a BAD value (with the places named), refused otherwise, or written. */
  lastOwn: { refused: "bad" | "other" | null; bad: string[] } = { refused: null, bad: [] };
  /** Whether the form has shown this value at this path (in a field, or as theirs in a conflict). */
  seen: (path: string, value: JsonValue | undefined) => boolean = () => true;
  /** Told what the form sends, as it does. */
  sends: (changes: readonly Change[]) => void = () => {};
  /** For places last typed on the page: the values the page has shown there (it doesn't follow the draft while edited). */
  onPage = new Map<string, Set<string>>();

  /** The draft as a read returns it: references as stubs, components with `sys`, shared ones with their entry's fields. */
  expand(fields: JsonObject): JsonObject {
    const component = (item: JsonValue): JsonValue => {
      if (!isObject(item)) return item;
      if (typeof item["ref"] === "string") return { key: item["key"] ?? null, type: item["type"] ?? null, sys: { ref: item["ref"] }, fields: clone(this.shared[item["ref"]] ?? {}) };
      return { ...clone(item), sys: { ref: null } };
    };
    const out = clone(fields);
    if (isObject(out["author"]) && typeof out["author"]["id"] === "string") {
      const id = out["author"]["id"];
      out["author"] = { id, type: "author", sys: { title: this.titles[id] ?? null, url: null } };
    }
    if (Array.isArray(out["sections"])) out["sections"] = out["sections"].map(component);
    if (isObject(out["box"])) out["box"] = component(out["box"]);
    return out;
  }

  entry(fields: JsonObject, revision: number): Entry {
    return {
      id: "e1",
      type: "article",
      locale: "en",
      sys: { site: "main", revision, status: "changed", title: null, updatedAt: `2026-12-01T10:00:${String(revision % 60).padStart(2, "0")}Z`, leases: [] },
      fields: this.expand(fields),
    } as unknown as Entry;
  }

  commit(fields: JsonObject, changed: readonly string[]): void {
    if (changed.length === 0) return;
    // The number between was taken by a write in another layer (a changeset's): this view never shows it.
    this.revision += 2;
    for (const f of changed) this.fieldRevision.set(f, this.revision);
    this.fields = fields;
    this.history.push({ revision: this.revision, fields: clone(fields) });
  }

  /**
   * A write carries a matched list's structural change (items added, removed or reordered) to the other language's
   * draft, keeping that language's own texts, as the core does. Here the fake entry's sections and the facts in its
   * single component are the matched lists; their keys and order in both languages must stay the same.
   */
  private carryToOther(after: JsonObject): void {
    this.other = this.mirrored(after, this.other);
    this.checkCarriedKeys();
  }

  /** The target language's list structure as `after` has it, keeping the target's own texts by key. */
  private mirrored(after: JsonObject, target: JsonObject): JsonObject {
    const next = clone(target);
    const mirrorObject = (written: JsonValue | undefined, previous: JsonValue | undefined): JsonValue => {
      if (written === null || written === undefined) return null;
      if (!isObject(written)) return clone(previous ?? written);
      return isObject(previous) ? clone(previous) : { name: null };
    };
    const mirror = (list: JsonValue | undefined, previous: JsonValue | undefined, objects: boolean): JsonValue => {
      if (!Array.isArray(list)) return clone(previous ?? []);
      const old = Array.isArray(previous) ? previous : [];
      return list.map((item, index) => {
        if (!isObject(item)) return item;
        const key = typeof item["key"] === "string" ? item["key"] : String(index);
        const found = old.find((other) => isObject(other) && other["key"] === key);
        if (objects) {
          return { key, fields: found && isObject(found) && isObject(found["fields"]) ? clone(found["fields"]) : { text: null } };
        }
        if (typeof item["ref"] === "string") return { ...clone(item) };
        const type = typeof item["type"] === "string" ? item["type"] : null;
        if (found && isObject(found) && found["type"] === type) return { ...clone(found), key, type };
        const written = isObject(item["fields"]) ? item["fields"] : {};
        const fields: JsonObject = type === "factBox"
          ? {
              title: null,
              facts: mirror(written["facts"], [], true),
              source: mirrorObject(written["source"], null),
            }
          : type === "hero" ? { headline: null } : type === "quote" ? { text: null } : {};
        return { key: item["key"] ?? null, type, fields };
      });
    };
    if (Array.isArray(after["sections"])) next["sections"] = mirror(after["sections"], next["sections"], false);
    if (isObject(after["box"])) {
      const type = typeof after["box"]["type"] === "string" ? after["box"]["type"] : null;
      const afterFields = isObject(after["box"]["fields"]) ? after["box"]["fields"] : {};
      if (isObject(next["box"]) && next["box"]["type"] === type) {
        const box = clone(next["box"]) as JsonObject;
        const fields: JsonObject = isObject(box["fields"])
          ? (box["fields"] as JsonObject)
          : type === "factBox"
            ? { title: null, facts: [], source: null }
            : type === "hero"
              ? { headline: null }
              : type === "quote"
                ? { text: null }
                : {};
        if (Array.isArray(afterFields["facts"])) fields["facts"] = mirror(afterFields["facts"], fields["facts"] ?? [], true);
        if ("source" in afterFields) fields["source"] = mirrorObject(afterFields["source"], fields["source"]);
        box["key"] = after["box"]["key"] ?? box["key"] ?? null;
        box["fields"] = fields;
        next["box"] = box;
      } else {
        const fields: JsonObject = type === "factBox"
          ? {
              title: null,
              facts: mirror(afterFields["facts"], [], true),
              source: mirrorObject(afterFields["source"], null),
            }
          : type === "hero" ? { headline: null } : type === "quote" ? { text: null } : {};
        next["box"] = { key: after["box"]["key"] ?? null, type, fields };
      }
    } else if (after["box"] === null) {
      next["box"] = null;
    }
    return next;
  }

  /** Versions of the other language as they stood before a write, by id. */
  private readonly versions = new Map<string, JsonObject>();
  private versionCount = 0;
  rememberOther(fields: JsonObject): string {
    const id = `v${++this.versionCount}`;
    this.versions.set(id, clone(fields));
    return id;
  }
  restoreOtherVersion(id: string): void {
    const saved = this.versions.get(id);
    if (saved !== undefined) this.restoreOther(saved);
  }

  /** What another language held before an undo: current items and values win, missing ones come back. */
  restoreOther(saved: JsonObject): void {
    const merge = (current: JsonValue | undefined, before: JsonValue): JsonValue => {
      if (current === null || current === undefined) return clone(before);
      if (Array.isArray(current) && Array.isArray(before)) {
        const out = current.map((item) => clone(item));
        for (const item of before) {
          if (isObject(item) && typeof item["key"] === "string") {
            const at = out.findIndex((one) => isObject(one) && one["key"] === item["key"]);
            if (at >= 0) out[at] = merge(out[at], item);
            else out.push(clone(item));
          }
        }
        return out;
      }
      if (isObject(current) && isObject(before)) {
        const out: JsonObject = clone(current);
        for (const [key, value] of Object.entries(before)) out[key] = key in out ? merge(out[key], value) : clone(value);
        return out;
      }
      return clone(current);
    };
    const next: JsonObject = clone(this.other);
    for (const [key, value] of Object.entries(saved)) next[key] = merge(next[key], value);
    this.other = next;
  }

  private checkCarriedKeys(): void {
    // The invariant: every list both languages share has the same item keys in the same order.
    const lists: [string, string][] = [["sections", "sections"]];
    if (isObject(this.fields["box"])) lists.push(["box.facts", "box.facts"]);
    for (const [here, there] of lists) {
      const [a, b] = [keysAt(this.fields, here), keysAt(this.other, there)];
      if (a.join() !== b.join()) this.violations.push({ kind: "carriedKeys", detail: `${here}: ${a.join()} ≠ ${b.join()}` });
    }
  }

  /** A write in the other language carries its structure into this tab's draft, which the form then reads. */
  writeInOther(list: string, what: number, pick: number, value: string): void {
    const before = this.fields;
    const source = clone(this.other);
    const at = list === "sections"
      ? (Array.isArray(source["sections"]) ? source["sections"] : [])
      : (isObject(source["box"]) && isObject(source["box"]["fields"]) && Array.isArray((source["box"]["fields"] as JsonObject)["facts"]) ? ((source["box"]["fields"] as JsonObject)["facts"] as JsonValue[]) : []);
    const listNow = [...at];
    if (what === 0) {
      const key = `t${++this.otherItem}`;
      const item: JsonValue = list === "sections"
        ? { key, type: pick % 2 === 0 ? "hero" : "quote", fields: pick % 2 === 0 ? { headline: value } : { text: value } }
        : { key, fields: { text: value } };
      listNow.splice(pick % (listNow.length + 1), 0, item);
    } else if (what === 1) {
      if (listNow.length > 0) listNow.splice(pick % listNow.length, 1);
    } else if (listNow.length > 1) {
      const [item] = listNow.splice(pick % listNow.length, 1);
      listNow.splice(pick % listNow.length, 0, item!);
    }
    if (list === "sections") source["sections"] = listNow;
    else if (isObject(source["box"]) && isObject(source["box"]["fields"])) (source["box"]["fields"] as JsonObject)["facts"] = listNow;
    this.other = source;
    this.fields = this.mirrored(this.other, this.fields);
    this.checkCarriedKeys();
    // The other language's write changed these places in this view, as another writer's does.
    for (const path of new Set([...placesOf(before), ...placesOf(this.fields)])) {
      const a = hostGet(before, path);
      const b = hostGet(this.fields, path);
      if (a.found !== b.found || !same(a.value, b.value)) this.othersChanged.add(path);
    }
    const changed = Object.keys(TYPES["article"]!).filter((f) => !same(before[f], this.fields[f]));
    this.commit(this.fields, changed);
    if (changed.length > 0) this.othersRevisions.push(this.revision);
  }

  /** The other languages a write changed, as the result names them. */
  carried(changed: readonly string[]): { locale: string; revision: number; changedFields: string[] }[] {
    return changed.length > 0 ? [{ locale: "nb", revision: this.revision, changedFields: [...changed] }] : [];
  }

  /** A write from outside the form's buffer (Kari's, or the form's own other operations): applied, committed, and its places noted. */
  external(patch: Patch): void {
    const before = this.fields;
    const { fields, changed } = this.apply(patch, this.revision, false);
    for (const path of new Set([...placesOf(before), ...placesOf(fields)])) {
      const a = hostGet(before, path);
      const b = hostGet(fields, path);
      if (a.found !== b.found || !same(a.value, b.value)) this.othersChanged.add(path);
    }
    this.fields = fields;
    this.carryToOther(fields);
    this.commit(fields, changed);
    if (changed.length > 0) this.othersRevisions.push(this.revision);
  }

  /**
   * entries.update as the core applies it (FieldOps, then Drafts.Prepare and the merge). `own` marks a patch of the
   * form's (its self-consistency is checked: a refusal of its own making is a violation; one over a stale view is the
   * host doing its job).
   */
  apply(patch: Patch, baseRevision: number, own: boolean): { fields: JsonObject; changed: string[] } {
    if (own) this.lastOwn = { refused: "other", bad: [] };
    if (this.closed && own) throw problem(409, "conflict", "changesetNotOpen");
    const set: { [path: string]: JsonValue } = { ...(patch.set ?? {}) };
    const unset = patch.unset ?? [];
    const ops = patch.ops ?? [];
    const flaw = (detail: string) => {
      if (own) this.violations.push({ kind: "grammar", detail });
    };
    // An item that isn't there: the host doing its job over a stale view, unless the draft the patch is based on, with
    // the operations before it, doesn't have it either.
    const missing = (i: number, key: string) => {
      const { path } = ops[i]!;
      const base = this.history.find((h) => h.revision === baseRevision)?.fields;
      const list = base && hostGet(base, path);
      if (list?.found) {
        const keys = new Set(keysAt(base!, path));
        for (const op of ops.slice(0, i)) if (op.path === path) op.op === "remove" ? keys.delete(op.key) : keys.add(op.op === "insert" ? String(op.value["key"]) : op.key);
        const op = ops[i]!;
        if (!keys.has(key) || (op.op === "move" && op.key === key && (op.after ?? op.before) === key)) flaw(`'${key}' isn't in '${path}' where ${JSON.stringify(op)} names it`);
      }
      return problem(404, "not_found", "component");
    };
    // Ops first, each turned into the whole list at its path (read from the stored draft).
    const result: { [path: string]: JsonValue } = { ...set };
    const opPaths: string[] = [];
    ops.forEach((op, i) => {
      if ((op.path in result && !opPaths.includes(op.path)) || unset.includes(op.path)) {
        flaw(`'${op.path}' is both set and changed by an op`);
        throw problem(400, "usage", "badPath", [{ pointer: `/ops/${i}/path`, code: "badPath", message: "also in set" }]);
      }
      const outer = [...Object.keys(set), ...unset].find((p) => inside(op.path, p));
      if (outer !== undefined) {
        flaw(`'${op.path}' is inside '${outer}', which the patch also writes whole`);
        throw problem(400, "usage", "badPath", [{ pointer: `/ops/${i}/path`, code: "badPath", message: "inside a value also written" }]);
      }
      let list: JsonValue[];
      if (opPaths.includes(op.path)) list = [...(result[op.path] as JsonValue[])];
      else {
        const at = hostGet(this.fields, op.path);
        // The core's not_found names no pointer: the form can't tell which change it is about.
        if (!at.found) throw problem(404, "not_found", "component");
        if (at.value !== null && at.value !== undefined && !Array.isArray(at.value)) {
          flaw(`'${op.path}' isn't a list`);
          throw problem(400, "usage", "badPath", [{ pointer: `/ops/${i}/path`, code: "badPath", message: "not a list" }]);
        }
        list = Array.isArray(at.value) ? [...at.value] : [];
      }
      const indexOf = (key: string) => list.findIndex((item) => isObject(item) && item["key"] === key);
      const position = () => {
        if (op.op !== "remove" && op.after !== undefined) {
          const at = indexOf(op.after);
          if (at < 0) throw missing(i, op.after);
          return at + 1;
        }
        if (op.op !== "remove" && op.before !== undefined) {
          const at = indexOf(op.before);
          if (at < 0) throw missing(i, op.before);
          return at;
        }
        return list.length;
      };
      if (op.op === "insert") {
        if (indexOf(String(op.value["key"])) >= 0) {
          flaw(`'${op.path}' already has an item with the key '${String(op.value["key"])}'`);
          throw problem(400, "usage", "badInput", [{ pointer: `/ops/${i}/value/key`, code: "badInput", message: "key taken" }]);
        }
        list.splice(position(), 0, stored(clone(op.value)) ?? null);
      } else {
        const from = indexOf(op.key);
        if (from < 0) throw missing(i, op.key);
        const [item] = list.splice(from, 1);
        if (op.op === "move") list.splice(position(), 0, item!);
      }
      result[op.path] = list;
      opPaths.push(op.path);
    });
    // Then the values, outer paths first, each resolved against what the outer ones wrote.
    if (Object.keys(set).some((p) => unset.includes(p))) {
      flaw("a path in both set and unset");
      throw problem(400, "usage", "badInput");
    }
    const given = [...Object.entries(result).map(([path, value]) => ({ path, value })), ...unset.map((path) => ({ path, value: null as JsonValue }))].sort(
      (a, b) => depth(a.path) - depth(b.path),
    );
    let view = clone(this.fields);
    for (const g of given) {
      const next = hostSet(view, g.path, stored(clone(g.value)) ?? null);
      if (next === null) {
        // A path the draft has, which the patch's own outer writes took away, is the patch's flaw; one the draft
        // doesn't have any more is a stale view, which the host refuses and the form reads again.
        if (hostSet(this.fields, g.path, null) !== null) flaw(`'${g.path}' doesn't resolve against what the patch itself writes`);
        throw problem(400, "usage", "badPath", [{ pointer: `/set/${g.path}`, code: "badPath", message: "no such place" }]);
      }
      view = next;
    }
    // A value the core refuses: named by index-based pointers into the draft as the patch leaves it, for the first
    // value (outer paths first) that holds one, as the core normalises them in that order.
    for (const g of given) {
      const at = hostPointer(view, g.path);
      if (at === null) continue;
      const bad = badPointers(pointerGet(view, at), at);
      if (bad.length === 0) continue;
      if (own) this.lastOwn = { refused: "bad", bad: bad.map((p) => hostLocate(`/fields${p}`, view) ?? p) };
      throw problem(400, "validation", "fieldInvalid", bad.map((p) => ({ pointer: `/fields${p}`, code: "fieldInvalid", message: BAD_MESSAGE })));
    }
    const changed = Object.keys(TYPES["article"]!).filter((f) => !same(view[f], this.fields[f]));
    // A revision this view never showed was read in another one: the core refuses it, and the form must never send one.
    if (own && !this.history.some((h) => h.revision === baseRevision)) this.violations.push({ kind: "otherView", detail: `base revision ${baseRevision}, never shown here` });
    if (baseRevision > this.revision) throw problem(409, "conflict", "revisionMismatch");
    const conflicts = changed.filter((f) => (this.fieldRevision.get(f) ?? 0) > baseRevision);
    if (conflicts.length > 0) {
      throw problem(409, "conflict", "fieldConflict", conflicts.map((f) => ({ pointer: `/set/${f}`, code: "fieldConflict", message: `'${f}' changed` })));
    }
    if (own) this.lastOwn = { refused: null, bad: [] };
    return { fields: view, changed };
  }

  /** The form's entries.update: applied (once per idempotency key), with the overwrite check on what the batch was based on. */
  trace: string[] = [];

  update(patch: Patch, baseRevision: number, key: string, batch: readonly Change[]): Entry {
    this.trace.push(`update base=${baseRevision} rev=${this.revision} ${JSON.stringify(patch)} batch=${JSON.stringify(batch)}`);
    const replay = this.stored.get(key);
    if (replay) return this.entry(replay.fields, replay.revision);
    const { fields, changed } = this.apply(patch, baseRevision, true);
    // Every text value the patch changes or takes away was shown to the person at that path: nothing of Kari's goes unseen.
    for (const path of textPaths(this.fields)) {
      const before = hostGet(this.fields, path).value;
      const after = hostGet(fields, path).value;
      if (!same(before, after) && !this.seen(path, before)) {
        this.violations.push({ kind: "unseen", detail: `${path}: ${canonical(before)}, never shown, written over with ${canonical(after)}` });
      }
    }
    // And every value or item it changes was what the form based the change on (as stored: a stub's title, or a shared
    // component's fields, changing with its entry's publishing is no change to this draft).
    for (const change of batch) {
      if (change.kind === "op") {
        if (change.op.op !== "remove" || change.base === undefined) continue;
        const before = hostGet(this.fields, pathOf(change)).value;
        if (!sameStored(before, change.base)) this.violations.push({ kind: "overwrite", detail: `removed ${pathOf(change)}, changed meanwhile to ${canonical(before)}` });
        continue;
      }
      const before = hostGet(this.fields, change.path).value;
      const after = hostGet(fields, change.path).value;
      if (!same(before, after) && !sameStored(before, change.base)) {
        this.violations.push({ kind: "overwrite", detail: `${change.path}: ${canonical(before)} written over with ${canonical(after)}, based on ${canonical(change.base)}` });
      }
    }
    for (const path of Object.keys(patch.set ?? {})) {
      const before = hostGet(this.fields, path).value;
      const saw = this.onPage.get(path);
      if (saw && !same(before, hostGet(fields, path).value) && !saw.has(canonical(before ?? null))) {
        this.violations.push({ kind: "unseenOnPage", detail: `${path}: ${canonical(before ?? null)}, never shown on the page, written over from it` });
      }
    }
    this.fields = fields;
    this.carryToOther(fields);
    this.commit(fields, changed);
    this.stored.set(key, { fields: clone(this.fields), revision: this.revision });
    return this.entry(this.fields, this.revision);
  }
}

/** The value at a JSON pointer below the fields. */
function pointerGet(fields: JsonObject, pointer: string): JsonValue | undefined {
  let current: JsonValue | undefined = fields;
  for (const part of pointer.split("/").slice(1)) {
    if (Array.isArray(current)) current = current[Number(part)];
    else if (isObject(current)) current = current[part];
    else return undefined;
  }
  return current;
}

/** The places a change by another writer is noted at: text values, items of the lists, and the values set whole. */
function placesOf(fields: JsonObject): string[] {
  const out = [...textPaths(fields), "author", "seo", "box", "box.source"];
  for (const list of listsOf(fields)) for (const key of keysAt(fields, list)) out.push(`${list}[k:${key}]`);
  return out;
}

// ---- A fake Authoring API whose answers the test releases one at a time.

interface Outstanding {
  operation: string;
  input: { [key: string]: JsonValue };
  key: string | null;
  batch: readonly Change[];
  resolve: (value: unknown) => void;
  reject: (error: unknown) => void;
}

function fakeApi(host: Host, sessionRef: { current: EditorSession | null }) {
  const queue: Outstanding[] = [];
  const call = (operation: string, input?: { [key: string]: JsonValue }, options?: { idempotencyKey?: string }): Promise<unknown> => {
    if (operation === "entries.events") return Promise.resolve({ items: [], next: null });
    if (operation === "drafts.checkpoint") return Promise.resolve({ versions: [], dryRun: false });
    if (operation === "entries.update") host.sends(sessionRef.current?.buffer.inflight?.changes ?? []);
    return new Promise((resolve, reject) => {
      queue.push({ operation, input: input ?? {}, key: options?.idempotencyKey ?? null, batch: sessionRef.current?.buffer.inflight?.changes ?? [], resolve, reject });
    });
  };
  return { api: { call: call as unknown as AuthoringClient["call"] } as AuthoringClient, queue };
}

async function settle(): Promise<void> {
  for (let i = 0; i < 60; i++) await Promise.resolve();
}

// ---- Commands (abstract picks, read against the state when they run).

type Command =
  | { c: "type"; pick: number; value: string }
  | { c: "both"; value: string }
  | { c: "unset"; pick: number }
  | { c: "insert"; list: number; anchor: number; value: string }
  | { c: "remove"; list: number; pick: number }
  | { c: "move"; list: number; pick: number; to: number }
  | { c: "box"; value: string }
  | { c: "send" }
  | { c: "answer"; how: "ok" | "lost" | "lostAnswer" }
  | { c: "retry" }
  | { c: "kari"; what: number; pick: number; value: string; here?: boolean }
  | { c: "other"; list: number; what: number; pick: number; value: string }
  | { c: "refresh"; back: number }
  | { c: "close"; closed: boolean }
  | { c: "keep"; pick: number }
  | { c: "theirs"; pick: number }
  | { c: "retryHeld" }
  | { c: "discardHeld"; pick: number }
  | { c: "own"; pick: number; value: string }
  | { c: "ref"; pick: number }
  | { c: "publish"; what: number; value: string }
  | { c: "pageStart"; pick: number; fresh: boolean }
  | { c: "pageType"; value: string }
  | { c: "pageEnd"; cancel: boolean }
  | { c: "fieldOpen"; pick: number; widen: boolean }
  | { c: "fieldUndo" }
  | { c: "fieldClose" }
  | { c: "saved" }
  /** Kari claims a top field, while the person writes in it (`writing`) or not; and the person gets it back. */
  | { c: "claim"; pick: number; writing: boolean }
  | { c: "getBack"; pick: number }
  | { c: "leaveField" };

/** What Kari may claim. */
const CLAIMABLE = ["heading", "summary", "sections", "box", "seo", "author"];
const KARIS: Lease = { locale: "en", layer: null, field: null, actor: { kind: "user", id: "kari", client: "aronia-admin" }, name: "Kari", since: "2026-12-01T10:00:00Z", expiresAt: "2026-12-01T10:02:00Z" };

const OLA = ["A", "B", "C", "", "BAD", "Kx"];
const KARI = ["K1", "K2", "A"];
const AUTHORS = ["A1", "A2", null] as const;

const command: fc.Arbitrary<Command> = fc.oneof(
  { weight: 6, arbitrary: fc.record({ c: fc.constant("type" as const), pick: fc.nat(40), value: fc.constantFrom(...OLA) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("both" as const), value: fc.constantFrom(...OLA) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("unset" as const), pick: fc.nat(40) }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("insert" as const), list: fc.nat(1), anchor: fc.nat(5), value: fc.constantFrom(...OLA) }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("remove" as const), list: fc.nat(1), pick: fc.nat(5) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("move" as const), list: fc.nat(1), pick: fc.nat(5), to: fc.nat(5) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("box" as const), value: fc.constantFrom(...OLA) }) },
  { weight: 5, arbitrary: fc.constant({ c: "send" as const }) },
  { weight: 6, arbitrary: fc.record({ c: fc.constant("answer" as const), how: fc.constantFrom("ok" as const, "ok" as const, "ok" as const, "lost" as const, "lostAnswer" as const) }) },
  { weight: 1, arbitrary: fc.constant({ c: "retry" as const }) },
  { weight: 4, arbitrary: fc.record({ c: fc.constant("kari" as const), what: fc.nat(10), pick: fc.nat(40), value: fc.constantFrom(...KARI) }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("other" as const), list: fc.nat(1), what: fc.nat(3), pick: fc.nat(5), value: fc.constantFrom(...KARI) }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("refresh" as const), back: fc.nat(4) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("close" as const), closed: fc.boolean() }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("keep" as const), pick: fc.nat(5) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("theirs" as const), pick: fc.nat(5) }) },
  { weight: 1, arbitrary: fc.constant({ c: "retryHeld" as const }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("discardHeld" as const), pick: fc.nat(5) }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("own" as const), pick: fc.nat(40), value: fc.constantFrom(...KARI) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("ref" as const), pick: fc.nat(2) }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("publish" as const), what: fc.nat(2), value: fc.constantFrom("P1", "P2", "P3") }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("pageStart" as const), pick: fc.nat(40), fresh: fc.boolean() }) },
  { weight: 4, arbitrary: fc.record({ c: fc.constant("pageType" as const), value: fc.constantFrom(...OLA) }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("pageEnd" as const), cancel: fc.boolean() }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("fieldOpen" as const), pick: fc.nat(40), widen: fc.boolean() }) },
  { weight: 3, arbitrary: fc.constant({ c: "fieldUndo" as const }) },
  { weight: 2, arbitrary: fc.constant({ c: "fieldClose" as const }) },
);

/** Two people who choose, change and take out the same component, and add and take out what is in a list and an object. */
const inComponents: fc.Arbitrary<Command> = fc.oneof(
  { weight: 5, arbitrary: fc.record({ c: fc.constant("box" as const), value: fc.constantFrom(...OLA) }) },
  { weight: 6, arbitrary: fc.record({ c: fc.constant("type" as const), pick: fc.nat(40), value: fc.constantFrom(...OLA) }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("insert" as const), list: fc.nat(1), anchor: fc.nat(5), value: fc.constantFrom(...OLA) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("remove" as const), list: fc.nat(1), pick: fc.nat(5) }) },
  { weight: 5, arbitrary: fc.record({ c: fc.constant("kari" as const), what: fc.constantFrom(0, 5, 6, 8, 8, 8, 9), pick: fc.nat(40), value: fc.constantFrom(...KARI) }) },
  { weight: 3, arbitrary: fc.constant({ c: "send" as const }) },
  { weight: 5, arbitrary: fc.record({ c: fc.constant("answer" as const), how: fc.constantFrom("ok" as const, "ok" as const, "lost" as const, "lostAnswer" as const) }) },
  { weight: 2, arbitrary: fc.constant({ c: "saved" as const }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("refresh" as const), back: fc.constant(0) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constantFrom("keep" as const, "theirs" as const), pick: fc.nat(5) }) },
);

/** What happens around one field open over the page: the person's changes there and the other writer's, mostly in it too. */
const inField: fc.Arbitrary<Command> = fc.oneof(
  { weight: 5, arbitrary: fc.record({ c: fc.constant("type" as const), pick: fc.nat(40), value: fc.constantFrom(...OLA) }) },
  { weight: 3, arbitrary: fc.record({ c: fc.constant("insert" as const), list: fc.nat(1), anchor: fc.nat(5), value: fc.constantFrom(...OLA) }) },
  { weight: 3, arbitrary: fc.record({ c: fc.constant("remove" as const), list: fc.nat(1), pick: fc.nat(5) }) },
  { weight: 3, arbitrary: fc.record({ c: fc.constant("move" as const), list: fc.nat(1), pick: fc.nat(5), to: fc.nat(5) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("box" as const), value: fc.constantFrom(...OLA) }) },
  { weight: 6, arbitrary: fc.constant({ c: "saved" as const }) },
  { weight: 5, arbitrary: fc.constant({ c: "send" as const }) },
  { weight: 8, arbitrary: fc.record({ c: fc.constant("answer" as const), how: fc.constantFrom("ok" as const, "ok" as const, "ok" as const, "lost" as const, "lostAnswer" as const) }) },
  { weight: 2, arbitrary: fc.constant({ c: "retry" as const }) },
  { weight: 5, arbitrary: fc.record({ c: fc.constant("kari" as const), what: fc.nat(10), pick: fc.nat(40), value: fc.constantFrom(...KARI), here: fc.constant(true) }) },
  { weight: 4, arbitrary: fc.record({ c: fc.constant("refresh" as const), back: fc.constant(0) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constantFrom("keep" as const, "theirs" as const, "discardHeld" as const), pick: fc.nat(5) }) },
  { weight: 1, arbitrary: fc.record({ c: fc.constant("fieldOpen" as const), pick: fc.nat(40), widen: fc.constant(true) }) },
  { weight: 4, arbitrary: fc.constant({ c: "fieldUndo" as const }) },
);
/** Someone else claims fields, writes in them and gives them up, while the person writes in those and the others. */
const withClaims: fc.Arbitrary<Command> = fc.oneof(
  { weight: 20, arbitrary: command.filter((c) => !["pageStart", "pageType", "pageEnd", "fieldOpen", "fieldUndo", "fieldClose"].includes(c.c)) },
  { weight: 4, arbitrary: fc.record({ c: fc.constant("claim" as const), pick: fc.nat(5), writing: fc.boolean() }) },
  { weight: 3, arbitrary: fc.record({ c: fc.constant("getBack" as const), pick: fc.nat(5) }) },
  { weight: 2, arbitrary: fc.constant({ c: "leaveField" as const }) },
);
/** The same two fields for both, so that they meet there. */
const inClaimed: fc.Arbitrary<Command> = fc.oneof(
  { weight: 6, arbitrary: fc.record({ c: fc.constant("type" as const), pick: fc.nat(1), value: fc.constantFrom(...OLA) }) },
  { weight: 5, arbitrary: fc.record({ c: fc.constant("kari" as const), what: fc.constant(0), pick: fc.nat(1), value: fc.constantFrom(...KARI) }) },
  { weight: 4, arbitrary: fc.record({ c: fc.constant("claim" as const), pick: fc.nat(1), writing: fc.boolean() }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("getBack" as const), pick: fc.nat(1) }) },
  { weight: 2, arbitrary: fc.constant({ c: "leaveField" as const }) },
  { weight: 4, arbitrary: fc.record({ c: fc.constant("refresh" as const), back: fc.nat(1) }) },
  { weight: 5, arbitrary: fc.constant({ c: "send" as const }) },
  { weight: 7, arbitrary: fc.record({ c: fc.constant("answer" as const), how: fc.constantFrom("ok" as const, "ok" as const, "ok" as const, "lost" as const, "lostAnswer" as const) }) },
  { weight: 1, arbitrary: fc.constant({ c: "retryHeld" as const }) },
  { weight: 1, arbitrary: fc.constant({ c: "retry" as const }) },
);
/** A few steps, then a field opened and worked on. */
const onField = fc.tuple(fc.array(command, { maxLength: 6 }), fc.nat(40), fc.array(inField, { minLength: 6, maxLength: 30 })).map(([before, pick, then]): Command[] => [...before, { c: "fieldClose" }, { c: "fieldOpen", pick, widen: false }, ...then]);

/** Paths something may read before there is anything there. */
const UNSET_PATHS = ["heading", "summary", "author", "sections", "seo", "seo.title", "sections[k:missing].headline", "box", "box.title", "box.source.name"];

/** Every path with a value under these fields, the way the form addresses them. */
function valuePaths(value: JsonValue | undefined, at = ""): string[] {
  const out = at ? [at] : [];
  if (Array.isArray(value)) {
    for (const item of value) {
      if (isObject(item) && typeof item["key"] === "string") out.push(...valuePaths(isObject(item["fields"]) ? item["fields"] : item, `${at}[k:${item["key"]}]`));
    }
  } else if (isObject(value)) {
    const fields = at && isObject(value["fields"]) ? value["fields"] : value;
    for (const [key, inner] of Object.entries(fields)) if (!at || (key !== "key" && key !== "type")) out.push(...valuePaths(inner, at ? `${at}.${key}` : key));
  }
  return out;
}

/** The text paths a form over these fields can write (the host's navigation, so the test doesn't trust the admin's): a shared component's are its entry's. */
function textPaths(fields: JsonObject): string[] {
  const out = ["heading", "summary"];
  if (isObject(fields["seo"])) out.push("seo.title");
  for (const item of Array.isArray(fields["sections"]) ? fields["sections"] : []) {
    if (!isObject(item) || isShared(item)) continue;
    out.push(`sections[k:${String(item["key"])}].${item["type"] === "hero" ? "headline" : "text"}`);
  }
  const box = fields["box"];
  if (isObject(box) && isObject(box["fields"])) {
    out.push("box.title");
    if (isObject(box["fields"]["source"])) out.push("box.source.name");
    for (const fact of Array.isArray(box["fields"]["facts"]) ? box["fields"]["facts"] : []) {
      if (isObject(fact)) out.push(`box.facts[k:${String(fact["key"])}].text`);
    }
  }
  return out;
}

function listsOf(fields: JsonObject): string[] {
  return isObject(fields["box"]) ? ["sections", "box.facts"] : ["sections"];
}

function keysAt(fields: JsonObject, list: string): string[] {
  const value = hostGet(fields, list).value;
  return (Array.isArray(value) ? value : []).flatMap((i) => (isObject(i) && typeof i["key"] === "string" ? [i["key"]] : []));
}

/** What can be open over the page: a top field, an object or component in one, a list item, a text in any of them. */
const openable = (fields: JsonObject): string[] => [...placesOf(fields), "sections", ...(isObject(fields["box"]) ? ["box.facts"] : [])];

/** Every text, by path: what Undo is held to (beside the order of the lists, `ordersOf`). */
const textsOf = (fields: JsonObject) => new Map(textPaths(fields).map((p) => [p, hostGet(fields, p).value ?? null]));

/** What the lists hold, in order, by path (a list in a component by the component's key, as another one is another list). */
const ordersOf = (fields: JsonObject) => new Map(listsOf(fields).map((list) => [list === "sections" || !isObject(fields["box"]) ? list : `${list} ${String(fields["box"]["key"])}`, keysAt(fields, list)]));

const pickOf = <T>(items: readonly T[], n: number): T | undefined => (items.length === 0 ? undefined : items[n % items.length]);

type OpenInTest = { path: string; mine: Set<string>; before: Map<string, JsonValue>; start: JsonValue | undefined; others: boolean; waiting: string[]; undone: boolean; order: Map<string, string[]>; moved: Set<string>; theirs: Set<string> } | null;

/** How often the property's runs undid something, so the property can't pass by never getting there. */
const undone = { mine: 0, besideOthers: 0 };

async function run(commands: readonly Command[], limits?: EditBuffer["limits"], stays = false): Promise<void> {
  const host = new Host();
  const ref: { current: EditorSession | null } = { current: null };
  const { api, queue } = fakeApi(host, ref);
  let keys = 0;
  const session = new EditorSession(api, { entry: "e1", locale: "en", changeset: null }, host.entry(host.fields, host.revision), {
    delay: 1e9,
    shape,
    locate: hostLocate,
    newKey: () => `k${++keys}`,
  });
  ref.current = session;
  /** Whose fields are Kari's now. */
  const claimed = new Map<string, Lease>();
  /** Nothing in a field someone else has claimed is ever sent. */
  host.sends = (changes) => {
    for (const c of changes) if (claimed.has(topOf(pathOf(c)))) host.violations.push({ kind: "sentUnderClaim", detail: `${pathOf(c)} was sent while Kari has ${topOf(pathOf(c))}` });
  };
  if (limits) session.buffer.limits = limits;
  // The person is in the field a conflict comes in (`stays`).
  if (stays) session.buffer.writingAt = () => true;
  // What reads a path shows what it last read, and reads again only when told (`useFormValueAt`): every path the draft
  // ever had, and some it hasn't yet, must show the value it has now after every command.
  const shownBy = new Map<string, string>();
  const readAll = () => {
    for (const path of [...UNSET_PATHS, ...valuePaths(session.values)]) {
      if (shownBy.has(path)) continue;
      const read = () => shownBy.set(path, canonical(session.valueAt(path) ?? null));
      read();
      session.subscribeValue(path, read);
    }
  };
  readAll();
  const noneStale = () => {
    for (const [path, shows] of shownBy) {
      const now = canonical(session.valueAt(path) ?? null);
      if (now !== shows) host.violations.push({ kind: "stale", detail: `${path} shows ${shows}, and is ${now}` });
    }
    readAll();
  };
  // A refusal's problems held on the changes they name: a held change carrying a BAD value's message is at (or around)
  // a place the host named, and every place the host named has its change held.
  const refuse = session.buffer.refuse.bind(session.buffer);
  session.buffer.refuse = (named, refusalOf) => {
    const sent = session.buffer.inflight?.changes ?? [];
    if (host.lastOwn.refused === "bad" && !sent.some((c, i) => (named.size === 0 || named.has(i)) && refusalOf(c, i).reason === "draftLeased")) {
      const related = (c: Change, place: string) => isWithin(place, pathOf(c)) || isWithin(pathOf(c), place);
      const held = sent.filter((_, i) => named.size === 0 || named.has(i));
      sent.forEach((c, i) => {
        if ((named.size === 0 || named.has(i)) && refusalOf(c, i).message === BAD_MESSAGE && !host.lastOwn.bad.some((place) => related(c, place))) {
          host.violations.push({ kind: "pinned", detail: `${pathOf(c)} held with the message for ${host.lastOwn.bad.join(", ")}` });
        }
      });
      for (const place of host.lastOwn.bad) {
        if (!held.some((c) => related(c, place))) host.violations.push({ kind: "unnamed", detail: `the refused value at ${place} wasn't held` });
      }
    }
    return refuse(named, refusalOf);
  };
  // Sending changes nothing of what the form shows, neither a value nor a list's order, whatever is refused and held.
  const take = session.buffer.take.bind(session.buffer);
  session.buffer.take = () => {
    const before = session.buffer.local();
    const batch = take();
    const after = session.buffer.local();
    const count = (op: boolean) => (batch?.changes ?? []).filter((c) => (c.kind === "op") === op).length;
    if (limits && (count(true) > limits.ops || count(false) > limits.values)) host.violations.push({ kind: "batchTooLarge", detail: JSON.stringify(batch!.changes) });
    if (!same(before, after)) host.violations.push({ kind: "shownBySending", detail: `${canonical(before)} -> ${canonical(after)}` });
    return batch;
  };
  // Nor does what comes of it change the order of what is still shown, in a list nobody else touched meanwhile (#297).
  const keepsOrder = <T,>(what: string, untouched: (list: string, server: JsonObject) => boolean, step: () => T): T => {
    const { buffer } = session;
    const [server, before] = [buffer.server, ordersOf(buffer.local())];
    const result = step();
    const after = ordersOf(buffer.local());
    for (const [list, keys] of before) {
      const now = after.get(list);
      if (!now || !untouched(list, server)) continue;
      const [was, is] = [keys.filter((k) => now.includes(k)), now.filter((k) => keys.includes(k))];
      if (was.join() !== is.join()) host.violations.push({ kind: `orderBy${what}`, detail: `${list}: ${keys.join()} -> ${now.join()}` });
    }
    return result;
  };
  const sameList = (list: string, server: JsonObject) => ordersOf(server).get(list)?.join() === ordersOf(session.buffer.server).get(list)?.join();
  const refusing = session.buffer.refuse;
  session.buffer.refuse = (named, refusalOf) => keepsOrder("Refusal", sameList, () => refusing(named, refusalOf));
  const conflicted = session.buffer.conflicted.bind(session.buffer);
  session.buffer.conflicted = (read, revision) => keepsOrder("Conflict", sameList, () => conflicted(read, revision));
  const succeeded = session.buffer.succeeded.bind(session.buffer);
  session.buffer.succeeded = (answer, revision) => {
    const base = session.buffer.revision;
    // A list the form kept behind the draft at the batch's base (a claimed field coming back) may take the draft's
    // order from the answer: that is the other writer's change, not a reorder by the answer.
    const based = host.history.find((h) => h.revision === base)?.fields;
    const keptBehind = (list: string, server: JsonObject) => based !== undefined && ordersOf(based).get(list)?.join() !== ordersOf(server).get(list)?.join();
    return keepsOrder("Answer", (list, server) => !keptBehind(list, server) && !host.othersRevisions.some((at) => at > base && at <= session.buffer.revision), () => succeeded(answer, revision));
  };
  // Nor does sending refused changes again, or discarding some (but for an item whose refused move goes).
  const releaseHeld = session.buffer.releaseHeld.bind(session.buffer);
  session.buffer.releaseHeld = (path) => keepsOrder("TryAgain", () => true, () => releaseHeld(path));
  const discardHeld = session.buffer.discardHeld.bind(session.buffer);
  session.buffer.discardHeld = (path) => {
    const moved = session.heldAt().some((h) => h.change.kind === "op" && h.change.op.op === "move" && (path === undefined || isWithin(pathOf(h.change), path)));
    keepsOrder("Discard", () => !moved, () => discardHeld(path));
  };
  let shown = session.buffer.revision;
  /** Values the form has shown, by text path (in its fields, or as theirs in a conflict). */
  const seen = new Map<string, Set<string>>();
  const see = (path: string, value: JsonValue | undefined) => {
    const set = seen.get(path) ?? new Set<string>();
    set.add(canonical(value ?? null));
    seen.set(path, set);
  };
  /** The other side of a conflict over a whole component since the field opened, by text path: Undo goes back to it. */
  const othersSide = new Map<string, Set<string>>();
  const look = () => {
    const values = session.values;
    for (const path of textPaths(values)) see(path, hostGet(values, path).value);
    for (const c of session.conflictList()) {
      if (c.theirs === undefined) continue;
      const placed = hostSet(host.fields, c.path, c.theirs) ?? hostSet(values, c.path, c.theirs);
      if (!placed) continue;
      for (const path of textPaths(placed)) {
        if (!isWithin(path, c.path)) continue;
        const { value } = hostGet(placed, path);
        see(path, value);
        if (path !== c.path) othersSide.set(path, (othersSide.get(path) ?? new Set()).add(canonical(value ?? null)));
      }
    }
  };
  host.seen = (path, value) => seen.get(path)?.has(canonical(value ?? null)) === true;
  look();
  let itemKeys = 0;
  // The field open over the page (as `FieldSurface` has it). Of every text: whether what the form shows there is the
  // person's since it opened (`mine`), and what it held without that (`before`). `start`: the whole top field then, while
  // nobody else changed it. `waiting`: the places with something unsaved from before. `undone`: Undo was the last thing
  // the person did.
  let field: OpenInTest = null;
  /** What Kari wrote since the field opened, by text path (null: taken out). */
  const karis = new Map<string, Set<string>>();
  /** What was written outside the form's buffer (Kari's, a restore) since the field opened, by text path: whose a value is. */
  const elsewhere = new Map<string, Set<string>>();
  /** The values the form's own accepted saves set since then, by path: the person's too, where someone wrote the same. */
  const accepted = new Map<string, Set<string>>();
  const external = (patch: Patch) => {
    const b = textsOf(host.fields);
    host.external(patch);
    const a = textsOf(host.fields);
    for (const path of new Set([...b.keys(), ...a.keys()])) {
      if (b.has(path) !== a.has(path) || !same(b.get(path), a.get(path))) for (const at of [karis, elsewhere]) at.set(path, (at.get(path) ?? new Set()).add(canonical(a.get(path) ?? null)));
    }
  };
  /** A list operation of the person's shows what it says: the list as it was shown, with only that done to it. */
  const operate = (op: ListOp) => {
    const before = keysAt(session.values, op.path);
    session.op(op);
    const key = op.op === "insert" ? String(op.value["key"]) : op.key;
    const expected = before.filter((k) => k !== key);
    if (op.op !== "remove") {
      const at = expected.indexOf(op.after ?? op.before ?? "");
      expected.splice(at < 0 ? expected.length : op.after !== undefined ? at + 1 : at, 0, key);
    }
    const now = keysAt(session.values, op.path);
    if (now.join() !== expected.join()) host.violations.push({ kind: "shownOrder", detail: `${JSON.stringify(op)} on ${before.join()} shows ${now.join()}` });
  };
  const closeField = () => {
    field = null;
    session.trackUndo(null);
  };
  /** The places the person can get to: those in the open field, while one is. */
  const reach = (places: string[]): string[] => {
    const free = places.filter((p) => !claimed.has(topOf(p)) || (session.goesOn !== null && isWithin(p, session.goesOn)));
    return field === null ? free : free.filter((p) => isWithin(p, field!.path));
  };
  /** Notes whose the changes are between two states of what the form shows. */
  const note = (was: JsonObject, now: JsonObject, own: boolean) => {
    if (field === null) return;
    const [c, d] = [ordersOf(was), ordersOf(now)];
    for (const list of new Set([...c.keys(), ...d.keys()])) if (c.get(list)?.join() !== d.get(list)?.join()) (own ? field.moved : field.theirs).add(list);
    const [a, b] = [textsOf(was), textsOf(now)];
    // The component the field opened with, or one the person chose since, can be shown again: its removal or replacement
    // met Kari's change in it. What the person saved in it before is in it too, and is theirs to undo. That is what
    // nobody else wrote. A value both wrote counts as the person's where the component was gone from the form: the
    // session reads the same drafts whoever wrote it last, so there (`karis`, at `fieldUndo`) either outcome passes.
    const start = field.start;
    const theirBox = (box: JsonValue | undefined) => isObject(box) && ((isObject(start) && start["key"] === box["key"]) || String(box["key"]).startsWith("own"));
    const backAgain = !theirBox(was["box"]) && theirBox(now["box"]);
    const stillMine = (path: string) => {
      const value = canonical(b.get(path) ?? null);
      return theirBox(now["box"]) && topOf(path) === "box" && (!elsewhere.get(path)?.has(value) || (backAgain && accepted.get(path)?.has(value) === true));
    };
    for (const path of new Set([...a.keys(), ...b.keys()])) {
      if (a.has(path) === b.has(path) && same(a.get(path), b.get(path))) continue;
      if (own || stillMine(path)) {
        field.mine.add(path);
        continue;
      }
      // A value or an item of theirs that isn't saved, shown again: still theirs.
      const { pending, inflight, held } = session.buffer;
      const unsaved = [...pending, ...(inflight?.changes ?? []), ...held.map((h) => h.change)];
      if (unsaved.some((c) => !c.back && (c.kind !== "op" || (c.op.op === "insert" && !field!.before.has(path))) && isWithin(path, pathOf(c)))) {
        field.mine.add(path);
        continue;
      }
      field.mine.delete(path);
      if (b.has(path)) field.before.set(path, b.get(path)!);
      else field.before.delete(path);
    }
    // A component back as someone else left it (its removal met theirs), or gone by theirs: what isn't in it, they took out.
    if (!own && isObject(was["box"]) !== isObject(now["box"])) {
      const removing = [...session.buffer.pending, ...(session.buffer.inflight?.changes ?? [])].filter((c) => !c.back && c.kind === "op" && c.op.op === "remove");
      for (const path of [...field.before.keys(), ...field.mine]) {
        // (Not what the person's own removal, still to be saved, takes out.)
        if (topOf(path) !== "box" || b.has(path) || removing.some((c) => isWithin(path, pathOf(c)))) continue;
        if (stillMine(path)) {
          field.mine.add(path);
          continue;
        }
        field.before.delete(path);
        field.mine.delete(path);
      }
    }
    const top = topOf(field.path);
    if (!own && !sameStored(was[top], now[top])) field.others = true;
    if (own) field.undone = false;
  };
  /** The edit open on the page (as `usePageEdits` runs it): its place, what it typed last, and what was typed there before. */
  /** Every value the person typed, by path: theirs, whatever the page shows. */
  const ours = new Map<string, Set<string>>();
  const mine = (path: string, value: JsonValue) => ours.set(path, (ours.get(path) ?? new Set()).add(canonical(value)));
  let onPage: { path: string; last: string | null; saw: Set<string>; before: { value: JsonValue; saved: boolean } | undefined } | null = null;
  /** Anything but the page's own edit ends it: the person's focus is elsewhere. */
  const offPage = () => {
    onPage = null;
    session.closePlace();
  };
  /** Values typed, by path (the latest), and whether the host has held them since. */
  const typed = new Map<string, { value: JsonValue; saved: boolean }>();
  const forget = (path: string) => {
    for (const p of [...typed.keys()]) if (isWithin(p, path)) typed.delete(p);
  };
  /** A value kept whole and changed inside since isn't what it was. */
  const changeIn = (path: string) => {
    for (const p of [...typed.keys()]) if (p !== path && isWithin(path, p)) typed.delete(p);
  };
  const markSaved = () => {
    for (const [path, t] of typed) if (!t.saved && sameStored(hostGet(host.fields, path).value, t.value)) t.saved = true;
  };
  /** The form read a draft where someone else had written the same: there is nothing of it left to send. */
  const markThere = () => {
    const { server, pending, inflight } = session.buffer;
    const waits = [...pending, ...(inflight?.changes ?? [])].map(pathOf);
    for (const [path, t] of typed) {
      if (!t.saved && !waits.some((w) => isWithin(path, w) || isWithin(w, path)) && sameStored(hostGet(server, path).value, t.value)) t.saved = true;
    }
  };
  const answer = async (how: "ok" | "lost" | "lostAnswer") => {
    const next = queue.shift();
    if (!next) return;
    if (next.operation === "entries.get") {
      if (how === "lost") next.reject(problem(503, "unavailable", "unreachable"));
      else next.resolve(host.entry(host.fields, host.revision));
      return;
    }
    const { set, unset, ops, baseRevision, restoreTexts } = next.input as { set?: { [path: string]: JsonValue }; unset?: string[]; ops?: ListOp[]; baseRevision: number; restoreTexts?: { [locale: string]: string | null } };
    const patch: Patch = { ...(set ? { set } : {}), ...(unset ? { unset } : {}), ...(ops ? { ops } : {}) };
    for (const id of Object.values(restoreTexts ?? {})) if (typeof id === "string") host.restoreOtherVersion(id);
    if (how === "lost") {
      next.reject(problem(503, "unavailable", "unreachable"));
      return;
    }
    try {
      const alone = host.revision === baseRevision;
      const otherBefore = clone(host.other);
      const entry = host.update(patch, baseRevision, next.key ?? "", next.batch);
      for (const [path, value] of Object.entries(set ?? {})) accepted.set(path, (accepted.get(path) ?? new Set()).add(canonical(value)));
      markSaved();
      const carried = host.carried(next.batch.map(pathOf).filter((p): p is string => typeof p === "string"));
      const undo = carried.length > 0 ? { operation: "entries.update", input: { restoreTexts: { nb: host.rememberOther(otherBefore) } } } : null;
      if (how === "lostAnswer") next.reject(problem(503, "unavailable", "timeout"));
      else next.resolve({ entry, warnings: [], otherLocales: carried, undo });
      // Written with nobody else's change in between: the lists are saved in the order the form shows them in.
      const { buffer } = session;
      if (alone && buffer.pending.length === 0 && buffer.held.length === 0 && buffer.conflicts.size === 0) {
        const [shows, has] = [ordersOf(session.values), ordersOf(host.fields)];
        for (const [list, keys] of shows) {
          // A field still kept as it was shown (someone else's claim, or its words waiting to be saved) may be
          // behind the draft on purpose: its list is compared once the form has taken the draft there.
          const top = topOf(list.split(" ")[0]!);
          if (claimed.has(top) || !sameStored(buffer.server[top], host.fields[top])) continue;
          if (has.get(list)?.join() !== keys.join()) host.violations.push({ kind: "savedOrder", detail: `${list}: shown ${keys.join()}, saved ${has.get(list)?.join()}` });
        }
      }
    } catch (error) {
      next.reject(error);
    }
  };
  const check = () => {
    // Every conflict shown is at a place another writer changed: a referenced entry published changes no place.
    for (const c of session.conflictList()) {
      if (![...host.othersChanged].some((p) => isWithin(p, c.path) || isWithin(c.path, p))) {
        host.violations.push({ kind: "falseConflict", detail: `a conflict at ${c.path} (theirs ${canonical(c.theirs ?? null)}, yours ${canonical(c.mine)}) nobody else made` });
      }
      // Nor is anything asked about a value the person typed over since with what the draft holds (#296).
      const latest = typed.get(c.path);
      if (!c.gone && !c.op && !c.typed && latest && !sameStored(latest.value, c.mine) && sameStored(latest.value, c.theirs)) {
        host.violations.push({ kind: "typedOver", detail: `a conflict at ${c.path} over ${canonical(c.mine)}, typed over since with theirs, ${canonical(latest.value)}` });
      }
    }
    if (field?.undone && !host.closed) {
      const at = (path: string) => isWithin(path, field!.path) || isWithin(field!.path, path);
      const left = [...session.heldAt().filter((h) => at(pathOf(h.change))), ...session.conflictList().filter((c) => at(c.path))];
      if (left.length > 0) host.violations.push({ kind: "leftByUndo", detail: `waits for the person after Undo: ${JSON.stringify(left)}` });
    }
    expect(host.violations, JSON.stringify(host.violations) + "\n" + host.trace.join("\n")).toEqual([]);
    expect(session.buffer.revision, "the form went back to an older draft").toBeGreaterThanOrEqual(shown);
    shown = session.buffer.revision;
  };

  const typedAt = (path: string, value: string) => {
    changeIn(path);
    // Typed back to what it held as the field opened: nothing changed, so nothing of it can be lost.
    const back = field !== null && field.before.has(path) && same(field.before.get(path), value);
    if (back) typed.delete(path);
    else typed.set(path, { value, saved: sameStored(hostGet(host.fields, path).value, value) });
  };

  for (const cmd of commands) {
    const values = session.values;
    /** What `note` saw last, where the command took several steps. */
    let noted: JsonObject | null = null;
    if (["type", "both", "unset", "ref", "insert", "remove", "move", "box", "keep", "theirs", "retryHeld", "discardHeld", "own"].includes(cmd.c)) {
      offPage();
      // What is sent from here on is (or may be) the form's own typing or choice, made over what the form shows.
      host.onPage.clear();
    }
    switch (cmd.c) {
      case "pageStart": {
        // The page shows the form's value, or (`fresh`) the draft as it is at the host, which the form may not have read.
        offPage();
        closeField();
        const path = pickOf(textPaths(values), cmd.pick);
        if (!path) break;
        const at = hostGet(cmd.fresh ? host.fields : values, path);
        if (!at.found || typeof at.value !== "string") break;
        see(path, at.value);
        // Opened again before what was typed there is sent: the page shows this too.
        host.onPage.get(path)?.add(canonical(at.value));
        onPage = { path, last: null, saw: new Set([canonical(at.value), canonical(hostGet(session.buffer.server, path).value ?? null), ...(ours.get(path) ?? [])]), before: typed.get(path) };
        session.openPlace(path, at.value);
        break;
      }
      case "pageType": {
        if (onPage === null || !textPaths(values).includes(onPage.path)) break;
        if (session.placeMoved) session.collide(cmd.value);
        else session.set(onPage.path, cmd.value);
        onPage.last = cmd.value;
        changeIn(onPage.path);
        onPage.saw.add(canonical(cmd.value));
        host.onPage.set(onPage.path, onPage.saw);
        typed.set(onPage.path, { value: cmd.value, saved: !session.placeMoved && sameStored(hostGet(host.fields, onPage.path).value, cmd.value) });
        break;
      }
      case "pageEnd": {
        if (onPage !== null && cmd.cancel && onPage.last !== null && textPaths(values).includes(onPage.path)) {
          if (session.placeMoved) {
            session.uncollide();
            // What it typed goes; a conflict that was there before is back.
            if (onPage.before && session.conflictAt(onPage.path)) typed.set(onPage.path, onPage.before);
            else typed.delete(onPage.path);
          } else if (sameStored(session.valueAt(onPage.path), onPage.last)) {
            const back = session.placeOrigin ?? null;
            session.set(onPage.path, back);
            typed.set(onPage.path, { value: back, saved: sameStored(hostGet(host.fields, onPage.path).value, back) });
          }
        }
        offPage();
        break;
      }
      case "type": {
        const path = pickOf(reach(textPaths(values)), cmd.pick);
        if (!path) break;
        session.set(path, cmd.value);
        // What is typed is what the field shows next: a conflict around it never hides it.
        if (!same(session.valueAt(path), cmd.value)) host.violations.push({ kind: "typedUnseen", detail: `${path}: typed ${canonical(cmd.value)}, shows ${canonical(session.valueAt(path) ?? null)}` });
        typedAt(path, cmd.value);
        break;
      }
      case "both": {
        // Two fields in one change, as the title and the slug made from it.
        const paths = reach(["heading", "summary"]);
        if (paths.length < 2) break;
        session.setMany(paths.map((path) => ({ path, value: cmd.value })));
        for (const path of paths) typedAt(path, cmd.value);
        break;
      }
      case "unset": {
        if (reach(["summary"]).length === 0) break;
        session.set("summary", null, true);
        typed.set("summary", { value: null, saved: sameStored(hostGet(host.fields, "summary").value, null) });
        break;
      }
      case "ref": {
        // A reference chosen in the picker: what the form sends is `{ id, type }`; reads return the stub.
        const id = AUTHORS[cmd.pick % AUTHORS.length]!;
        const value: JsonValue = id === null ? null : { id, type: "author" };
        if (reach(["author"]).length === 0) break;
        session.set("author", value);
        typed.set("author", { value, saved: sameStored(hostGet(host.fields, "author").value, value) });
        break;
      }
      case "publish": {
        // A referenced entry is published: its title (or the shared component's fields) changes in every read, with no
        // write to this entry, no new revision.
        if (cmd.what === 2) host.shared["R1"] = { headline: cmd.value };
        else host.titles[cmd.what === 0 ? "A1" : "A2"] = cmd.value;
        break;
      }
      case "insert": {
        const list = pickOf(reach(listsOf(values)), cmd.list);
        if (!list) break;
        const existing = keysAt(values, list);
        const anchor = pickOf(existing, cmd.anchor);
        const key = `n${++itemKeys}`;
        const value: JsonObject =
          list === "sections" ? { key, type: cmd.anchor % 2 === 0 ? "hero" : "quote", fields: cmd.anchor % 2 === 0 ? { headline: cmd.value } : { text: cmd.value } } : { key, fields: { text: cmd.value } };
        changeIn(`${list}[k:${key}]`);
        // Added at the end, after an item or (the item's menu, an insert point) before one.
        operate({ op: "insert", path: list, value, ...(anchor ? (cmd.anchor % 3 === 2 ? { before: anchor } : { after: anchor }) : {}) });
        const field = list === "sections" ? (cmd.anchor % 2 === 0 ? "headline" : "text") : "text";
        typed.set(`${list}[k:${key}].${field}`, { value: cmd.value, saved: false });
        break;
      }
      case "remove": {
        const list = pickOf(reach(listsOf(values)), cmd.list);
        if (!list) break;
        const key = pickOf(keysAt(values, list), cmd.pick);
        if (!key) break;
        changeIn(`${list}[k:${key}]`);
        if (field !== null) {
          const snapshot = session.valueAt(`${list}[k:${key}]`);
          if (snapshot !== undefined) session.trackRemoval(`${list}[k:${key}]`, snapshot, list, key);
        }
        operate({ op: "remove", path: list, key });
        forget(`${list}[k:${key}]`);
        break;
      }
      case "move": {
        const list = pickOf(reach(listsOf(values)), cmd.list);
        if (!list) break;
        const existing = keysAt(values, list);
        const key = pickOf(existing, cmd.pick);
        const others = existing.filter((k) => k !== key);
        const anchor = pickOf(others, cmd.to);
        if (!key || !anchor) break;
        changeIn(`${list}[k:${key}]`);
        operate({ op: "move", path: list, key, ...(cmd.to % 2 === 0 ? { before: anchor } : { after: anchor }) });
        break;
      }
      case "box": {
        // The single component: removed when there is one, chosen (with a title) when there isn't.
        if (reach(["box"]).length === 0) break;
        if (isObject(values["box"])) {
          session.set("box", null);
          forget("box");
        } else {
          session.set("box", { key: `own${++itemKeys}`, type: "factBox", fields: { title: cmd.value, facts: [], source: { name: "S" } } });
          forget("box");
          typed.set("box.title", { value: cmd.value, saved: false });
          mine("box.source.name", "S");
        }
        break;
      }
      case "send":
        void session.flush();
        break;
      case "answer":
        await answer(cmd.how);
        break;
      case "retry":
        if (session.state === "unsaved") void session.retry();
        break;
      case "fieldOpen": {
        offPage();
        const wider = cmd.widen && field !== null ? field.path.replace(/(\[k:[^\]]+\]|\.\w+)(\.\w+)?$/, "") : null;
        if (field !== null && wider !== null && wider !== field.path) {
          field.path = wider;
          session.trackUndo([wider]);
          break;
        }
        closeField();
        const path = pickOf(openable(values), cmd.pick);
        if (!path || !hostGet(values, path).found) break;
        const { pending, inflight, held, conflicts } = session.buffer;
        session.trackUndo([path]);
        karis.clear();
        elsewhere.clear();
        accepted.clear();
        // Written before it opened and not read yet: Kari's as much.
        const [read, there] = [textsOf(session.buffer.server), textsOf(host.fields)];
        for (const path of new Set([...read.keys(), ...there.keys()])) {
          if (read.has(path) !== there.has(path) || !same(read.get(path), there.get(path))) karis.set(path, new Set([canonical(there.get(path) ?? null)]));
        }
        // (The form may read a state on the way there first.)
        for (const h of host.history.filter((h) => h.revision > session.buffer.revision)) {
          const at = textsOf(h.fields);
          for (const path of new Set([...read.keys(), ...at.keys()])) {
            if (read.has(path) !== at.has(path) || !same(read.get(path), at.get(path))) elsewhere.set(path, (elsewhere.get(path) ?? new Set()).add(canonical(at.get(path) ?? null)));
          }
        }
        othersSide.clear();
        field = {
          path,
          mine: new Set(),
          before: textsOf(values),
          start: values[topOf(path)],
          others: false,
          waiting: [...[...pending, ...(inflight?.changes ?? []), ...held.map((h) => h.change)].map(pathOf), ...conflicts.keys()],
          undone: false,
          order: ordersOf(values),
          moved: new Set(),
          theirs: new Set(),
        };
        break;
      }
      case "saved":
        // Everything sent and answered, and the draft read again: what Kari wrote shows.
        if (host.closed) break;
        for (let i = 0; i < 20 && (session.dirty || queue.length > 0); i++) {
          const before = session.values;
          if (queue.length > 0) await answer("ok");
          else if (session.state === "unsaved") void session.retry();
          else void session.flush();
          await settle();
          note(before, session.values, false);
          noted = session.values;
          look();
          markThere();
        }
        session.refreshed(host.entry(host.fields, host.revision));
        break;
      case "fieldClose":
        closeField();
        break;
      case "fieldUndo": {
        if (field === null) break;
        offPage();
        const f = field as NonNullable<OpenInTest>;
        const offered = session.canUndo;
        const overConflict = new Set(session.conflictList().flatMap((c) => (c.typed ? [c.path] : [])));
        session.undo();
        const [was, now] = [textsOf(values), textsOf(session.values)];
        const sameBox = isObject(f.start) && isObject(values["box"]) && f.start["key"] === values["box"]["key"];
        // The component chosen in place of another, taken out since, is back with someone else's change in it.
        const { box } = session.values;
        const otherBox = f.others && isObject(box) && !(isObject(f.start) && f.start["key"] === box["key"]);
        for (const path of new Set([...was.keys(), ...now.keys(), ...f.before.keys()])) {
          if (f.waiting.some((w) => isWithin(path, w) || isWithin(w, path))) continue;
          // Typed over a conflict, the same as theirs or not: what they saved is what comes back.
          if (overConflict.has(path) && same(now.get(path), hostGet(session.buffer.server, path).value)) continue;
          const kept = was.has(path) === now.has(path) && same(was.get(path), now.get(path));
          // What the person changed holds what Kari wrote there (the same value, maybe): that may stand.
          if (f.mine.has(path) && karis.get(path)?.has(canonical(now.get(path) ?? null))) continue;
          // Theirs in a conflict stands too, where someone else wrote it: that side is the draft, which holds what the person saved as well.
          const left = now.has(path) ? canonical(now.get(path)!) : null;
          if (f.mine.has(path) && left !== null && othersSide.get(path)?.has(left) && elsewhere.get(path)?.has(left)) continue;
          if (f.mine.has(path) ? kept : !kept) {
            const back = f.before.has(path) === now.has(path) && same(f.before.get(path), now.get(path));
            // A component chosen in place of another is one value: with someone else's change in it, it stays.
            if (back || (kept && topOf(path) === "box" && !sameBox && f.others)) continue;
            host.violations.push({ kind: f.mine.has(path) ? "notUndone" : "undoneOthers", detail: `${path}: ${canonical(was.get(path) ?? null)} -> ${canonical(now.get(path) ?? null)}, which held ${canonical(f.before.get(path) ?? null)}` });
          } else if (f.mine.has(path) && !(otherBox && topOf(path) === "box") && (f.before.has(path) !== now.has(path) || !same(f.before.get(path), now.get(path)))) {
            host.violations.push({ kind: "undoneWrong", detail: `${path}: back to ${canonical(now.get(path) ?? null)}, which held ${canonical(f.before.get(path) ?? null)}` });
          }
        }
        // The lists' order, of the items in them both before and after (which those are, the texts say): as it showed
        // where the person moved nothing, and as it was when the field opened where nobody else did.
        if (f.waiting.length === 0) {
          const [before, after] = [ordersOf(values), ordersOf(session.values)];
          for (const [list, keys] of after) {
            const wanted = !f.moved.has(list) ? before.get(list) : !f.theirs.has(list) ? f.order.get(list) : undefined;
            if (wanted && wanted.filter((k) => keys.includes(k)).join() !== keys.filter((k) => wanted.includes(k)).join()) {
              host.violations.push({ kind: "undoneOrder", detail: `${list}: ${before.get(list)?.join()} -> ${keys.join()}, which was ${f.order.get(list)?.join()}` });
            }
          }
        }
        if (!f.others && f.waiting.length === 0 && ![...karis.keys()].some((p) => topOf(p) === topOf(f.path))) {
          expect(sameStored(session.values[topOf(f.path)], f.start), `Undo alone gave ${canonical(session.values[topOf(f.path)] ?? null)}, which was ${canonical(f.start ?? null)}`).toBe(true);
        }
        expect(session.canUndo, "Undo is still offered after it").toBe(false);
        if (offered) undone[f.others ? "besideOthers" : "mine"]++;
        forget(topOf(f.path));
        field = { ...f, mine: new Set(), before: now, start: session.values[topOf(f.path)], others: false, undone: f.waiting.length === 0 && !host.closed, order: ordersOf(session.values), moved: new Set(), theirs: new Set() };
        break;
      }
      case "other": {
        if (field !== null) break;
        const list = pickOf(listsOf(host.fields), cmd.list);
        if (!list) break;
        host.writeInOther(list, cmd.what, cmd.pick, cmd.value);
        session.refreshed(host.entry(host.fields, host.revision));
        markSaved();
        break;
      }
      case "kari": {
        // Kari writes straight to the host, against its current revision.
        const f = host.fields;
        // `here`: in the field open in the form, where it has such a place.
        const near = (places: string[]) => {
          const some = cmd.here && field !== null ? places.filter((p) => isWithin(p, topOf(field!.path))) : [];
          return some.length > 0 ? some : places;
        };
        const lists = near(listsOf(f));
        let patch: Patch;
        if (cmd.what <= 4) patch = { set: { [pickOf(near(textPaths(f)), cmd.pick)!]: cmd.value } };
        else if (cmd.what === 5) {
          const list = pickOf(lists, cmd.pick)!;
          const key = `kari${++itemKeys}`;
          patch = { ops: [{ op: "insert", path: list, value: list === "sections" ? { key, type: "quote", fields: { text: cmd.value } } : { key, fields: { text: cmd.value } } }] };
        } else if (cmd.what === 6) {
          const list = pickOf(lists, cmd.pick)!;
          const key = pickOf(keysAt(f, list), cmd.pick);
          if (!key) break;
          patch = { ops: [{ op: "remove", path: list, key }] };
        } else if (cmd.what === 7) {
          const list = pickOf(lists, cmd.pick)!;
          const existing = keysAt(f, list);
          const key = pickOf(existing, cmd.pick);
          const anchor = existing.find((k) => k !== key);
          if (!key || !anchor) break;
          patch = { ops: [{ op: "move", path: list, key, before: anchor }] };
        } else if (cmd.what === 8) {
          patch = { set: { box: isObject(f["box"]) ? null : { key: `kb${++itemKeys}`, type: "factBox", fields: { title: cmd.value, facts: [], source: { name: "K" } } } } };
        } else if (cmd.what === 9) patch = { set: { seo: { title: cmd.value } } };
        else patch = { set: { author: { id: cmd.pick % 2 === 0 ? "A1" : "A2" } } };
        external(patch);
        markSaved();
        break;
      }
      case "refresh": {
        const h = host.history[Math.max(0, host.history.length - 1 - cmd.back)]!;
        const asked = new Set(session.conflictList().map((c) => c.path));
        session.refreshed(host.entry(h.fields, h.revision));
        // What waits in a field Kari has stays as it was typed: nobody is asked about it before the field is the person's again.
        for (const c of session.conflictList()) if (claimed.has(topOf(c.path)) && !asked.has(c.path)) host.violations.push({ kind: "askedUnderClaim", detail: c.path });
        break;
      }
      case "close":
        host.closed = cmd.closed;
        if (cmd.closed && field !== null) field.undone = false;
        break;
      case "keep": {
        const c = pickOf(session.conflictList(), cmd.pick);
        if (!c) break;
        if (reach([c.path]).length === 0 || claimed.has(topOf(c.path))) break;
        // What was typed over it since is the third choice, and only this sends it.
        if (c.typed && !c.gone && cmd.pick % 2 === 0) {
          session.keepTyped(c.path);
          typed.set(c.path, { value: c.typed.value, saved: sameStored(hostGet(host.fields, c.path).value, c.typed.value) });
          break;
        }
        session.keepMine(c.path);
        // Yours set again whole (or removed again): what was typed inside since goes with the choice.
        if (!c.gone) forget(c.path);
        if (!c.op && !c.gone) typed.set(c.path, { value: c.mine, saved: sameStored(hostGet(host.fields, c.path).value, c.mine) });
        break;
      }
      case "theirs": {
        const c = pickOf(session.conflictList(), cmd.pick);
        if (!c) break;
        session.takeTheirs(c.path);
        forget(c.path);
        break;
      }
      case "retryHeld":
        session.retryHeld();
        break;
      case "claim": {
        const top = pickOf(CLAIMABLE, cmd.pick)!;
        if (claimed.has(top)) break;
        const at = cmd.writing ? (pickOf(textPaths(values).filter((p) => topOf(p) === top), cmd.pick) ?? null) : null;
        claimed.set(top, KARIS);
        session.setClaimed(new Map(claimed), at);
        // It takes text where the person is, and nowhere else in the field.
        const other = textPaths(values).find((p) => topOf(p) === top && !(session.goesOn !== null && isWithin(p, session.goesOn)));
        if (other !== undefined) {
          const before = session.valueAt(other);
          session.set(other, "typed in Kari's field");
          if (!same(session.valueAt(other) ?? null, before ?? null)) host.violations.push({ kind: "typedUnderClaim", detail: other });
        }
        break;
      }
      case "getBack": {
        const top = pickOf([...claimed.keys()], cmd.pick);
        if (top === undefined) break;
        claimed.delete(top);
        session.setClaimed(new Map(claimed));
        break;
      }
      case "leaveField":
        session.leaveField();
        break;
      case "own": {
        // A write of the person's own through another operation (a restore, a conflict resolved): typed values go
        // first, then it writes at the host's revision as it is then, then the form reads again (the read is answered
        // like any other, so typing can come in between).
        void session
          .serverWrite(async () => {
            const path = pickOf(textPaths(host.fields), cmd.pick);
            if (!path) return;
            external({ set: { [path]: cmd.value } });
            markSaved();
          })
          .catch(() => undefined);
        break;
      }
      case "discardHeld": {
        const h = pickOf(session.heldAt(), cmd.pick);
        if (!h) break;
        const at = pathOf(h.change);
        if (reach([at]).length === 0) break;
        session.discardHeld(at);
        forget(at);
        if (h.change.kind === "op") forget(h.change.op.path);
        break;
      }
    }
    for (const [path, t] of typed) mine(path, t.value);
    const after = session.values;
    const byPerson = ["type", "both", "unset", "ref", "insert", "remove", "move", "box", "keep", "theirs", "retryHeld", "discardHeld", "fieldOpen", "fieldUndo"].includes(cmd.c);
    if (byPerson && cmd.c !== "fieldOpen" && cmd.c !== "fieldUndo") note(values, after, true);
    await settle();
    note(noted ?? (byPerson ? after : values), session.values, false);
    look();
    markThere();
    noneStale();
    check();
  }

  // The person has every field again, so what waited for one goes.
  claimed.clear();
  session.setClaimed(new Map());
  await settle();

  // Quiet: the host stays open and answers everything, until nothing is waiting.
  host.closed = false;
  for (let i = 0; i < 60 && (session.dirty || queue.length > 0); i++) {
    if (queue.length > 0) await answer("ok");
    else if (session.state === "unsaved") void session.retry();
    else void session.flush();
    await settle();
    look();
    markThere();
    noneStale();
    check();
  }
  expect(session.dirty, "the form still had changes waiting after the host answered everything").toBe(false);

  // Every value typed is saved, held as refused (and still shown), or in a conflict.
  const held = session.heldAt();
  const conflicts = session.conflictList();
  for (const [path, t] of typed) {
    if (t.saved) continue;
    const isHeld = held.some((h) => isWithin(path, pathOf(h.change))) && sameStored(session.valueAt(path), t.value);
    const inConflict = conflicts.some((c) => (c.path === path ? sameStored(c.typed ? c.typed.value : c.mine, t.value) : isWithin(path, c.path)));
    expect(isHeld || inConflict, `the value typed at ${path} (${canonical(t.value)}) was lost: host ${canonical(hostGet(host.fields, path).value ?? null)}, form ${canonical(session.valueAt(path) ?? null)}`).toBe(true);
  }
  session.dispose();
}

const iterations = Number(process.env["ARONIA_PROPERTY_ITERATIONS"] ?? "") || 10_000;
const seed = process.env["ARONIA_PROPERTY_SEED"] ? Number(process.env["ARONIA_PROPERTY_SEED"]) : undefined;

describe("saving under concurrent edits (property)", () => {
  it(
    "never writes over another writer unseen, never goes back, never loses a typed value, and always sends a patch the core accepts",
    async () => {
      await fc.assert(
        fc.asyncProperty(fc.array(command, { minLength: 1, maxLength: 40 }), (commands) => run(commands)),
        { numRuns: iterations, ...(seed !== undefined ? { seed } : {}) },
      );
    },
    Math.max(120_000, iterations * 5),
  );

  it(
    "holds as much when one batch takes less than what waits",
    async () => {
      await fc.assert(
        fc.asyncProperty(fc.array(command, { minLength: 1, maxLength: 40 }), fc.integer({ min: 1, max: 3 }), fc.integer({ min: 1, max: 3 }), (commands, ops, values) => run(commands, { ops, values })),
        { numRuns: iterations, ...(seed !== undefined ? { seed } : {}) },
      );
    },
    Math.max(120_000, iterations * 5),
  );

  it(
    "holds as much when the text stays in the field that a conflict comes in",
    async () => {
      await fc.assert(
        fc.asyncProperty(fc.oneof(fc.array(command, { minLength: 1, maxLength: 40 }), fc.array(inComponents, { minLength: 4, maxLength: 40 })), (commands) => run(commands, undefined, true)),
        { numRuns: iterations, ...(seed !== undefined ? { seed } : {}) },
      );
    },
    Math.max(120_000, iterations * 5),
  );

  it(
    "never sends a word in a field someone else has claimed, and loses none of them, while the other fields save",
    async () => {
      await fc.assert(
        fc.asyncProperty(fc.oneof(fc.array(withClaims, { minLength: 1, maxLength: 40 }), fc.array(inClaimed, { minLength: 4, maxLength: 40 })), (commands) => run(commands)),
        { numRuns: iterations, ...(seed !== undefined ? { seed } : {}) },
      );
    },
    Math.max(120_000, iterations * 5),
  );

  const small = fc.record({ ops: fc.integer({ min: 1, max: 3 }), values: fc.integer({ min: 1, max: 3 }) });
  it.each([
    { batches: "", limits: fc.constant(undefined) },
    { batches: ", when one batch takes less than what waits", limits: small },
  ])(
    "Undo in a field open over the page takes back the person's changes only, whoever else writes there, and nothing it writes is refused$batches",
    async ({ limits }) => {
      undone.mine = undone.besideOthers = 0;
      await fc.assert(
        fc.asyncProperty(onField, limits, (commands, most) => run(commands, most)),
        { numRuns: iterations, ...(seed !== undefined ? { seed } : {}) },
      );
      // It was tried, alone and with another writer in the same field.
      expect(undone.mine).toBeGreaterThan(iterations / 20);
      expect(undone.besideOthers).toBeGreaterThan(iterations / 50);
    },
    Math.max(120_000, iterations * 5),
  );

  it("carries a new item to the other language with defaults, not the writer's texts", () => {
    const host = new Host();
    host.external({
      ops: [
        {
          op: "insert",
          path: "sections",
          value: {
            key: "n1",
            type: "factBox",
            fields: { title: "Writer title", facts: [{ key: "f9", fields: { text: "Writer fact" } }], source: { name: "Writer source" } },
          },
        },
      ],
    });
    const sections = host.other["sections"] as JsonValue[];
    const fields = (sections.find((item) => isObject(item) && item["key"] === "n1") as JsonObject)["fields"] as JsonObject;
    expect(fields["title"] ?? null).toBeNull();
    const facts = fields["facts"] as JsonValue[];
    expect(facts.length).toBe(1);
    expect(((facts[0] as JsonObject)["fields"] as JsonObject)["text"] ?? null).toBeNull();
    expect(((fields["source"] as JsonObject)["name"] ?? null)).toBeNull();
  });

  it("brings in someone else's list order when a claimed field comes back during a conflict (#1190)", async () => {
    // Kari moves s3 to the front and claims sections while the form's insert is on its way and then removed; the
    // insert conflicts, sections comes back, and the next save's answer brings Kari's order in (seed -1818823031).
    await run([
      { c: "kari", what: 7, pick: 32, value: "K1" },
      { c: "insert", list: 0, anchor: 0, value: "A" },
      { c: "claim", pick: 3, writing: false },
      { c: "remove", list: 0, pick: 1 },
      { c: "claim", pick: 2, writing: false },
      { c: "both", value: "A" },
      { c: "publish", what: 0, value: "P1" },
    ]);
  });

  it("makes what is typed on the page a conflict once the form reads someone else's change there", async () => {
    // The page keeps "Hello" while it is edited; Kari's heading is read by the form in between (nothing typed yet).
    const kari: Command = { c: "kari", what: 0, pick: 0, value: "K1" };
    const read: Command = { c: "refresh", back: 0 };
    const type: Command = { c: "pageType", value: "B" };
    await run([{ c: "pageStart", pick: 0, fresh: false }, kari, read, type, { c: "send" }, { c: "answer", how: "ok" }, { c: "pageEnd", cancel: false }]);
    // Kari's heading met by a save while the edit goes on: what is typed next stays in the conflict.
    const ok: Command = { c: "answer", how: "ok" };
    await run([{ c: "pageStart", pick: 0, fresh: false }, { c: "pageType", value: "A" }, { ...kari, value: "K2" }, { c: "send" }, ok, ok, type, { c: "send" }, ok, { c: "pageEnd", cancel: false }]);
    // And when the page showed Kari's before the form read it, typing over it is an ordinary edit.
    await run([kari, { c: "pageStart", pick: 0, fresh: true }, type, read, { c: "send" }, { c: "answer", how: "ok" }, { c: "pageEnd", cancel: false }]);
    await run([kari, { c: "pageStart", pick: 0, fresh: true }, type, read, { c: "pageEnd", cancel: true }]);
    // Also when the edit ends before the form has read it: what was typed is still based on what the page showed.
    await run([kari, { c: "pageStart", pick: 0, fresh: true }, type, { c: "pageEnd", cancel: false }, { c: "send" }, ok, read, ok]);
  });

  it("takes a draft read while a batch was out when the batch's retry is answered from its idempotency record", async () => {
    // Kari writes, the batch lands but its answer is lost, the form's own write (a restore) lands and its read comes in
    // while the batch is still out; then something is typed where both wrote. The retry is answered as the batch was
    // first written (older than the read): the read is the base, so what was typed shows as a conflict, not as saved.
    await run([
      { c: "insert", list: 0, anchor: 0, value: "A" },
      { c: "own", pick: 20, value: "K1" },
      { c: "kari", what: 0, pick: 2, value: "A" },
      { c: "answer", how: "lostAnswer" },
      { c: "type", pick: 29, value: "A" },
      { c: "refresh", back: 0 },
    ]);
  });

  it("keeps what is typed in an item Undo puts back while its removal is on its way, should someone else have removed it", async () => {
    const ok: Command = { c: "answer", how: "ok" };
    const type: Command = { c: "type", pick: 0, value: "C" };
    await run([{ c: "fieldOpen", pick: 16, widen: false }, type, { c: "saved" }, { c: "kari", what: 6, pick: 0, value: "K1" }, { c: "remove", list: 0, pick: 0 }, { c: "send" }, { c: "fieldUndo" }, type, ok, ok, { c: "saved" }]);
  });

  it("makes what is typed on the page a conflict when someone else's change was read before the answer to the batch that wrote there", async () => {
    const ok: Command = { c: "answer", how: "ok" };
    const page = (value: string): Command => ({ c: "pageType", value });
    const theirsFirst = (pick: number): Command[] => [page("C"), { c: "send" }, { c: "answer", how: "lostAnswer" }, { c: "kari", what: 0, pick, value: "K1" }, { c: "refresh", back: 0 }, { c: "retry" }, ok, page("B"), { c: "send" }, ok];
    // In an item the same batch put in (the last section, n1), and in a field set directly.
    await run([{ c: "insert", list: 0, anchor: 2, value: "A" }, { c: "pageStart", pick: 5, fresh: false }, ...theirsFirst(5)]);
    await run([{ c: "pageStart", pick: 0, fresh: false }, ...theirsFirst(0)]);
  });

  it("doesn't bring undone text back when Undo is pressed again after a conflict over the component it is in", async () => {
    await run([
      { c: "fieldOpen", pick: 5, widen: false },
      { c: "type", pick: 0, value: "A" },
      { c: "saved" },
      { c: "fieldOpen", pick: 0, widen: true },
      { c: "fieldUndo" },
      { c: "send" },
      { c: "box", value: "A" },
      { c: "kari", what: 0, pick: 1, value: "K1", here: true },
      { c: "saved" },
      { c: "fieldUndo" },
    ]);
  });

  it("takes back a saved removal in a component whose replacement met someone else's change in it", async () => {
    // The box is open: its fact is taken out and saved, the box removed and another chosen, while Kari writes its title.
    // Theirs is shown, which has the fact taken out as well: Undo puts it back beside Kari's title (seed -1718384431).
    const replaced: Command[] = [
      { c: "box", value: "A" },
      { c: "kari", what: 0, pick: 0, value: "K1", here: true },
      { c: "box", value: "A" },
    ];
    const open: Command[] = [{ c: "fieldOpen", pick: 28, widen: false }, { c: "remove", list: 0, pick: 0 }];
    await run([...open, { c: "saved" }, ...replaced, { c: "saved" }, { c: "fieldUndo" }, { c: "saved" }]);
    // The same where the form read Kari's by itself, not after a refused save.
    await run([...open, { c: "saved" }, ...replaced, { c: "refresh", back: 0 }, { c: "fieldUndo" }, { c: "saved" }]);
    // And where the removal is on its way as the box is replaced: written, with Kari's read before its answer.
    const ok: Command = { c: "answer", how: "ok" };
    await run([...open, { c: "send" }, { c: "answer", how: "lostAnswer" }, ...replaced, { c: "refresh", back: 0 }, { c: "retry" }, ok, { c: "fieldUndo" }, { c: "saved" }]);
    // Where the box is only removed, too; and a text saved in it, and a fact added.
    const removed = (kari: number): Command[] => [{ c: "saved" }, { c: "box", value: "A" }, { c: "kari", what: 0, pick: kari, value: "K1", here: true }, { c: "saved" }, { c: "fieldUndo" }, { c: "saved" }];
    await run([...open, ...removed(0)]);
    await run([{ c: "fieldOpen", pick: 28, widen: false }, { c: "type", pick: 0, value: "B" }, ...removed(1)]);
    await run([{ c: "fieldOpen", pick: 28, widen: false }, { c: "insert", list: 0, anchor: 0, value: "B" }, ...removed(0)]);
    // Another box of Kari's in its place is theirs whole: the fact doesn't go into that one.
    const kari: Command = { c: "kari", what: 8, pick: 0, value: "K1", here: true };
    await run([...open, { c: "saved" }, kari, kari, { c: "box", value: "A" }, { c: "saved" }, { c: "fieldUndo" }, { c: "saved" }]);
    // A fact added in a box the person chose, which Kari wrote in since: theirs is that box, without the fact.
    const title = (value: string): Command => ({ c: "kari", what: 0, pick: 0, value, here: true });
    await run([open[0]!, kari, { c: "saved" }, { c: "box", value: "A" }, { c: "send" }, { c: "insert", list: 0, anchor: 0, value: "A" }, ok, title("K1"), { c: "saved" }, { c: "box", value: "A" }, title("K2"), { c: "refresh", back: 0 }, { c: "fieldUndo" }, { c: "saved" }]);
    // A fact both took out, put back by Undo and met again in the conflict: it stays out, as Kari has it.
    const out: Command = { c: "kari", what: 6, pick: 0, value: "K1", here: true };
    await run([open[0]!, out, open[1]!, { c: "refresh", back: 0 }, { c: "kari", what: 0, pick: 0, value: "K1", here: true }, { c: "fieldUndo" }, { c: "box", value: "A" }, { c: "saved" }, { c: "fieldUndo" }, { c: "saved" }]);
    // A fact added and undone, the box removed before that is saved: the fact is in theirs still, and goes again.
    await run([{ c: "fieldOpen", pick: 28, widen: false }, { c: "insert", list: 0, anchor: 0, value: "B" }, { c: "saved" }, { c: "fieldUndo" }, ...removed(0).slice(1)]);
  });

  it("keeps a list's order when a value in an item Undo moved back is refused", async () => {
    const ok: Command = { c: "answer", how: "ok" };
    await run([
      { c: "fieldOpen", pick: 16, widen: false },
      { c: "move", list: 0, pick: 2, to: 0 },
      { c: "send" },
      { c: "fieldUndo" },
      { c: "type", pick: 0, value: "BAD" },
      { c: "send" },
      { c: "saved" },
      { c: "refresh", back: 0 },
      { c: "fieldUndo" },
      ok,
      ok,
    ]);
  });

  it("keeps a text typed again after Undo in an item moved since, when the save Undo met is refused over someone else's change there", async () => {
    // Typed as the draft has it, so nothing differs from it, but Kari's is there by then: it shows as a conflict (#280).
    await run([
      { c: "fieldOpen", pick: 39, widen: false },
      { c: "type", pick: 0, value: "Kx" },
      { c: "send" },
      { c: "type", pick: 0, value: "A" },
      { c: "answer", how: "ok" },
      { c: "kari", what: 0, pick: 0, value: "K1", here: true },
      { c: "fieldUndo" },
      { c: "fieldOpen", pick: 0, widen: true },
      { c: "move", list: 0, pick: 0, to: 3 },
      { c: "type", pick: 1, value: "Kx" },
    ]);
  });

  it("takes back a write on its way when the person typed the colleague's value (#1120)", async () => {
    await run([
      { c: "fieldClose" },
      { c: "fieldOpen", pick: 0, widen: false },
      { c: "kari", what: 0, pick: 0, value: "A", here: true },
      { c: "saved" },
      { c: "type", pick: 0, value: "A" },
      { c: "send" },
      { c: "fieldUndo" },
      { c: "kari", what: 0, pick: 0, value: "K1", here: true },
      { c: "saved" },
    ]);
  });

  it("keeps a text typed after Undo when Undo is pressed again in a field with nothing of the person's to take back (#1089)", async () => {
    await run([
      { c: "fieldClose" },
      { c: "fieldOpen", pick: 3, widen: false },
      { c: "fieldOpen", pick: 0, widen: true },
      { c: "remove", list: 0, pick: 1 },
      { c: "send" },
      { c: "kari", what: 0, pick: 31, value: "K1", here: true },
      { c: "move", list: 0, pick: 0, to: 0 },
      { c: "fieldUndo" },
      { c: "type", pick: 3, value: "A" },
      { c: "fieldOpen", pick: 0, widen: true },
      { c: "fieldUndo" },
      { c: "fieldUndo" },
    ]);
  });

  it("keeps a text typed after Undo when another field's Undo is offered while the first is still on its way (#1089)", async () => {
    await run([
      { c: "fieldClose" },
      { c: "fieldOpen", pick: 3, widen: false },
      { c: "fieldOpen", pick: 0, widen: true },
      { c: "remove", list: 0, pick: 1 },
      { c: "send" },
      { c: "kari", what: 0, pick: 31, value: "K1", here: true },
      { c: "move", list: 0, pick: 0, to: 0 },
      { c: "fieldUndo" },
      { c: "type", pick: 3, value: "A" },
      { c: "fieldOpen", pick: 0, widen: true },
      { c: "type", pick: 0, value: "B" },
      { c: "fieldUndo" },
    ]);
  });

  it("keeps a list's order when an item is moved in a component Undo put back, and its removal meets someone else's change (#937)", async () => {
    const ok: Command = { c: "answer", how: "ok" };
    const move: Command = { c: "move", list: 0, pick: 3, to: 0 };
    const open: Command[] = [{ c: "fieldOpen", pick: 28, widen: false }, { c: "kari", what: 5, pick: 0, value: "K1", here: true }, { c: "saved" }];
    // The shrunk program from the issue.
    await run([{ c: "fieldClose" }, ...open, { c: "kari", what: 0, pick: 0, value: "K1", here: true }, { c: "type", pick: 0, value: "A" }, { c: "box", value: "A" }, { c: "send" }, { c: "fieldUndo" }, move]);
    // With the title typed and saved before Kari's write, ending in a save.
    await run([...open, { c: "type", pick: 0, value: "A" }, { c: "saved" }, { c: "kari", what: 0, pick: 0, value: "K1", here: true }, { c: "box", value: "A" }, { c: "send" }, { c: "fieldUndo" }, move, { c: "saved" }]);
    // A closed changeset instead of a conflict: the removal is refused.
    await run([...open, { c: "box", value: "A" }, { c: "close", closed: true }, { c: "send" }, { c: "fieldUndo" }, move, ok, ok, { c: "close", closed: false }, { c: "saved" }]);
  });

  it("doesn't write a refused text back when Undo leaves a component the person chose for someone else's change in it", async () => {
    const box: Command = { c: "box", value: "A" };
    const bad: Command = { c: "type", pick: 0, value: "BAD" };
    await run([{ c: "fieldOpen", pick: 28, widen: false }, box, box, { c: "saved" }, bad, { c: "saved" }, { c: "kari", what: 0, pick: 3, value: "K1", here: true }, { c: "saved" }, { c: "fieldUndo" }, { c: "saved" }]);
  });

  it("keeps a refused item where it is shown when the item it was placed beside is moved", async () => {
    // Undo puts the item back and moves the other one; a refused text in it holds it back while the move is saved.
    await run([
      { c: "fieldOpen", pick: 34, widen: false },
      { c: "remove", list: 0, pick: 0 },
      { c: "move", list: 0, pick: 0, to: 1 },
      { c: "send" },
      { c: "fieldUndo" },
      { c: "type", pick: 0, value: "BAD" },
      { c: "saved" },
      { c: "fieldUndo" },
      { c: "saved" },
    ]);
    // And without Undo: one put in before s3, which is moved to the front after.
    await run([{ c: "insert", list: 0, anchor: 2, value: "BAD" }, { c: "saved" }, { c: "move", list: 0, pick: 3, to: 0 }, { c: "saved" }]);
  });

  it("keeps a list's order when the save after a refused item is refused too, or meets a conflict (#297)", async () => {
    // One put in after s1 and refused, then s3 moved to right after s1.
    const ok: Command = { c: "answer", how: "ok" };
    const heading = (value: string): Command => ({ c: "type", pick: 0, value });
    const closed: Command[] = [{ c: "close", closed: true }, { c: "send" }, ok, ok];
    const moved: Command[] = [{ c: "insert", list: 0, anchor: 0, value: "BAD" }, { c: "saved" }, { c: "move", list: 0, pick: 3, to: 3 }];
    await run([...moved, heading("BAD"), { c: "saved" }]);
    await run([...moved, heading("A"), { c: "kari", what: 0, pick: 0, value: "K1" }, { c: "send" }, ok, ok, { c: "saved" }]);
    // The move refused too (the changeset was closed), and another item put in beside it.
    await run([...moved, ...closed, { c: "insert", list: 0, anchor: 1, value: "A" }, { c: "close", closed: false }, { c: "saved" }]);
  });

  it("keeps a list's order around a refused move, whatever is refused or moved after it (#297)", async () => {
    const ok: Command = { c: "answer", how: "ok" };
    // s1 moved last and refused; then an item put in beside s3 and s3 taken out, refused as well (seed 204).
    await run([{ c: "move", list: 0, pick: 0, to: 1 }, { c: "close", closed: true }, { c: "send" }, ok, ok, { c: "insert", list: 0, anchor: 1, value: "A" }, { c: "remove", list: 0, pick: 1 }, { c: "send" }, ok, ok]);
    // s1 moved beside an item put in, with a text typed in s1 while both were sent and refused.
    await run([
      { c: "insert", list: 0, anchor: 1, value: "A" },
      { c: "move", list: 0, pick: 0, to: 4 },
      { c: "close", closed: true },
      { c: "send" },
      { c: "type", pick: 4, value: "B" },
      ok,
      ok,
      { c: "close", closed: false },
      { c: "saved" },
    ]);
    // Undo's own moves refused, with one of the items moved again meanwhile (seed 207).
    await run([
      { c: "close", closed: true },
      { c: "fieldOpen", pick: 34, widen: false },
      { c: "type", pick: 0, value: "A" },
      { c: "send" },
      { c: "fieldUndo" },
      ok,
      { c: "move", list: 0, pick: 0, to: 1 },
      ok,
      ok,
      { c: "kari", what: 10, pick: 0, value: "K1", here: true },
      { c: "move", list: 0, pick: 0, to: 0 },
      { c: "keep", pick: 0 },
    ]);
  });

  it("asks nothing about a sent value typed over since with what someone else saved there", async () => {
    const heading = (value: string): Command => ({ c: "type", pick: 0, value });
    await run([heading("C"), { c: "send" }, { c: "kari", what: 0, pick: 0, value: "A" }, heading("A"), { c: "answer", how: "ok" }, { c: "answer", how: "ok" }]);
  });

  it("leaves a text that a restore wrote as well as the person", async () => {
    await run([
      { c: "type", pick: 0, value: "A" },
      { c: "own", pick: 13, value: "A" },
      { c: "fieldOpen", pick: 5, widen: false },
      { c: "answer", how: "ok" },
      { c: "answer", how: "lost" },
      { c: "type", pick: 0, value: "C" },
      { c: "send" },
      { c: "type", pick: 0, value: "A" },
      { c: "saved" },
      { c: "fieldUndo" },
    ]);
  });

  it("asks nothing about text edited on the page in an item its own batch put in", async () => {
    const page = (value: string): Command => ({ c: "pageType", value });
    await run([{ c: "insert", list: 0, anchor: 1, value: "A" }, { c: "pageStart", pick: 23, fresh: false }, page(""), { c: "send" }, { c: "answer", how: "ok" }, page("A"), { c: "send" }]);
  });
});

// ---- A formatted text two people write in at once.

type TextCommand =
  | { c: "write"; who: "ola" | "kari"; act: "append" | "replace" | "insert" | "remove"; at: number }
  | { c: "send" }
  | { c: "answer"; how: "ok" | "lost" | "lostAnswer" }
  | { c: "read" }
  | { c: "choose"; choice: Choice }
  | { c: "reload" };

const textCommand: fc.Arbitrary<TextCommand> = fc.oneof(
  { weight: 6, arbitrary: fc.record({ c: fc.constant("write" as const), who: fc.constantFrom("ola" as const, "kari" as const), act: fc.constantFrom("append" as const, "append" as const, "replace" as const, "insert" as const, "remove" as const), at: fc.nat(4) }) },
  { weight: 4, arbitrary: fc.constant({ c: "send" as const }) },
  { weight: 5, arbitrary: fc.record({ c: fc.constant("answer" as const), how: fc.constantFrom("ok" as const, "ok" as const, "lost" as const, "lostAnswer" as const) }) },
  { weight: 1, arbitrary: fc.constant({ c: "read" as const }) },
  { weight: 2, arbitrary: fc.record({ c: fc.constant("choose" as const), choice: fc.constantFrom<Choice>("mine", "theirs", "both", "typed") }) },
  { weight: 1, arbitrary: fc.constant({ c: "reload" as const }) },
);

const textOf = (blocks: readonly string[]): JsonObject => ({ type: "doc", content: blocks.map((text) => ({ type: "paragraph", content: [{ type: "text", text }] })) });
const blocksOf = (value: JsonValue | undefined): string[] => (JSON.stringify(value ?? null).match(/"text":"[^"]*"/g) ?? []).map((t) => t.slice(8, -1));
const wordsOf = (...values: (JsonValue | undefined)[]) => new Set(values.flatMap(blocksOf).flatMap((block) => block.split(" ")));

async function writeTogether(commands: readonly TextCommand[]): Promise<{ joined: number; asked: number }> {
  const start = ["a", "b", "c", "d"];
  const draft = { body: textOf(start) as JsonValue, revision: 1 };
  const answered = new Map<string, Entry>();
  const queue: Outstanding[] = [];
  const read = () => ({ id: "e1", type: "article", locale: "en", sys: { site: "main", revision: draft.revision, status: "changed", title: null, updatedAt: "2026-12-01T10:00:00Z", leases: [] }, fields: { body: clone(draft.body) } }) as unknown as Entry;
  const api = {
    call: (operation: string, input: { [key: string]: JsonValue }, options?: { idempotencyKey?: string }) => {
      if (operation === "entries.events") return Promise.resolve({ items: [], next: null });
      if (operation === "drafts.list") return Promise.resolve({ entry: "e1", items: [], changes: [] });
      if (operation === "drafts.checkpoint") return Promise.resolve({ versions: [], dryRun: false });
      return new Promise((resolve, reject) => queue.push({ operation, input, key: options?.idempotencyKey ?? null, batch: [], resolve, reject }));
    },
  } as unknown as AuthoringClient;
  const open = () => new EditorSession(api, { entry: "e1", locale: "en", changeset: null }, read(), { delay: 1e9, me: "ola" });
  let session = open();
  let count = 0;
  /** What each wrote and nobody took out or chose against: Ola's shows in the form or its conflict, Kari's is in the draft. */
  const alive = { ola: new Set<string>(), kari: new Set<string>() };
  const drop = (words: Iterable<string>) => {
    for (const word of words) for (const own of Object.values(alive)) own.delete(word);
  };
  const said = { joined: 0, asked: 0 };
  const written = (blocks: readonly string[], who: "ola" | "kari", { act, at }: { act: string; at: number }): string[] => {
    const out = [...blocks];
    const where = Math.min(at, act === "insert" ? out.length : out.length - 1);
    const word = `${who}${++count}`;
    if (act === "remove" && out.length < 2) return out;
    const before = out[where];
    if (act === "insert" || before === undefined) out.splice(where, 0, word);
    else out.splice(where, 1, ...(act === "remove" ? [] : [act === "append" ? `${before} ${word}` : word]));
    if (act !== "remove") alive[who].add(word);
    if ((act === "remove" || act === "replace") && before !== undefined) drop(before.split(" "));
    return out;
  };
  const answer = async (how: "ok" | "lost" | "lostAnswer") => {
    const next = queue.shift();
    if (!next) return;
    if (how === "lost") next.reject(new TypeError("offline"));
    else if (next.operation === "entries.get") how === "ok" ? next.resolve(read()) : next.reject(new TypeError("offline"));
    else {
      const replay = answered.get(next.key!);
      if (!replay && next.input["baseRevision"] !== draft.revision) next.reject(problem(409, "conflict", "fieldConflict"));
      else {
        if (!replay) {
          const before = draft.body;
          draft.body = clone((next.input["set"] as JsonObject)["body"]!);
          draft.revision++;
          answered.set(next.key!, read());
          if (wordsOf(before).size > 0 && [...wordsOf(before)].some((w) => w.startsWith("kari")) && [...wordsOf(draft.body)].some((w) => w.startsWith("ola"))) said.joined++;
        }
        how === "ok" ? next.resolve({ entry: answered.get(next.key!), warnings: [] }) : next.reject(new TypeError("offline"));
      }
    }
    await settle();
  };
  const check = (after: string) => {
    const shown = wordsOf(session.values["body"], ...session.conflictList().flatMap((c) => [c.mine, c.typed?.value]));
    for (const word of alive.ola) expect(shown.has(word), `${word} isn't in the form after ${after}`).toBe(true);
    const saved = wordsOf(draft.body);
    for (const word of alive.kari) expect(saved.has(word), `${word} isn't in the draft after ${after}`).toBe(true);
  };
  const run = async (cmd: TextCommand) => {
    if (cmd.c === "write" && cmd.who === "ola") session.set("body", textOf(written(blocksOf(session.values["body"]), "ola", cmd)));
    else if (cmd.c === "write") {
      draft.body = textOf(written(blocksOf(draft.body), "kari", cmd));
      draft.revision++;
    } else if (cmd.c === "send") session.state === "unsaved" ? void session.retry() : void session.flush();
    else if (cmd.c === "answer") await answer(cmd.how);
    else if (cmd.c === "read") session.refreshed(read());
    else if (cmd.c === "choose") {
      const [c] = session.conflictList();
      if (!c || (cmd.choice === "typed" && !c.typed)) return;
      said.asked++;
      const before = wordsOf(c.mine, c.theirs, c.typed?.value);
      expect(await session.choose("body", cmd.choice)).toBe(true);
      const left = wordsOf(session.values["body"]);
      // Nothing goes that wasn't asked about: both keeps both, and each side has all of its own.
      const chosen = cmd.choice === "both" ? wordsOf(c.mine, c.theirs) : cmd.choice === "mine" ? wordsOf(c.mine) : cmd.choice === "theirs" ? wordsOf(c.theirs) : wordsOf(c.typed!.value);
      for (const word of chosen) if (alive.ola.has(word) || alive.kari.has(word)) expect(left.has(word), `${word} went with ${cmd.choice}`).toBe(true);
      drop([...before].filter((word) => !left.has(word)));
    } else {
      const kept = JSON.parse(JSON.stringify(session.buffer.unsavedChanges())) as KeptChange[];
      session.dispose();
      queue.length = 0;
      session = open();
      session.takeUp(kept, read());
    }
    await settle();
  };
  for (const cmd of commands) {
    await run(cmd);
    check(JSON.stringify(cmd));
  }
  // All of it sent, with both kept where someone has to choose.
  for (let i = 0; i < 40 && (session.unsaved || queue.length > 0); i++) {
    for (const cmd of [{ c: "choose", choice: "typed" }, { c: "choose", choice: "both" }, { c: "send" }, { c: "answer", how: "ok" }] as const) {
      await run(cmd);
      check(`the end, ${JSON.stringify(cmd)}`);
    }
  }
  expect(session.unsaved).toBe(false);
  for (const word of [...alive.ola, ...alive.kari]) expect(wordsOf(draft.body).has(word), `${word} isn't saved`).toBe(true);
  session.dispose();
  return said;
}

describe("a matched list and Undo (#827)", () => {
  it("undoes a removed item in this language and brings its texts back in the other, without a refused write", async () => {
    const world = matchedWorld();
    const services = servicesFor(fakeHost(matchedHost(world)));
    const model = readForm(matchedManifest as Parameters<typeof readForm>[0], "en");
    const type = model.types.get("checklist")!;
    const entry = await services.api.call("entries.get", { entry: matchedIds.checklist, locale: "en" });
    const session = new EditorSession(services.api, { entry: matchedIds.checklist, locale: "en", changeset: null }, entry, { ...sessionOptions(model, type), delay: 1e9 });
    const keys = (locale: string) => ((world.fields[locale]!["items"] as JsonObject[]) ?? []).map((item) => item["key"]);
    session.trackUndo(["items"]);
    session.trackRemoval("items[k:a2]", (session.values["items"] as JsonValue[]).find((item) => isObject(item) && item["key"] === "a2")!, "items", "a2");
    session.op({ op: "remove", path: "items", key: "a2" });
    await session.flush();
    expect([session.unsaved, session.heldAt().length]).toEqual([false, 0]);
    expect([keys("en"), keys("nb")]).toEqual([["a1"], ["a1"]]);
    session.undo();
    await session.flush();
    expect([session.unsaved, session.heldAt().length]).toEqual([false, 0]);
    expect(session.undoLostIn).toEqual([]);
    expect([keys("en"), keys("nb")]).toEqual([["a1", "a2"], ["a1", "a2"]]);
    const nb = (world.fields["nb"]!["items"] as JsonObject[]).find((item) => item["key"] === "a2")!;
    expect((nb["fields"] as JsonObject)["text"]).toBe("Billetter");
    session.dispose();
  });

  it("undoes a moved item in both languages, keeping each language's texts", async () => {
    const world = matchedWorld();
    const services = servicesFor(fakeHost(matchedHost(world)));
    const model = readForm(matchedManifest as Parameters<typeof readForm>[0], "en");
    const type = model.types.get("checklist")!;
    const entry = await services.api.call("entries.get", { entry: matchedIds.checklist, locale: "en" });
    const session = new EditorSession(services.api, { entry: matchedIds.checklist, locale: "en", changeset: null }, entry, { ...sessionOptions(model, type), delay: 1e9 });
    const items = (locale: string) => world.fields[locale]!["items"] as JsonObject[];
    session.trackUndo(["items"]);
    session.op({ op: "move", path: "items", key: "a2", before: "a1" });
    await session.flush();
    expect([items("en").map((i) => i["key"]), items("nb").map((i) => i["key"])]).toEqual([["a2", "a1"], ["a2", "a1"]]);
    session.undo();
    await session.flush();
    expect([items("en").map((i) => i["key"]), items("nb").map((i) => i["key"])]).toEqual([["a1", "a2"], ["a1", "a2"]]);
    expect([(items("en")[1]!["fields"] as JsonObject)["text"], (items("nb")[1]!["fields"] as JsonObject)["text"]]).toEqual(["Tickets", "Billetter"]);
    session.dispose();
  });

  it("undoes a replaced item and brings back the other language's text, without a refused write", async () => {
    const world = matchedWorld();
    const services = servicesFor(fakeHost(matchedHost(world)));
    const model = readForm(matchedManifest as Parameters<typeof readForm>[0], "en");
    const type = model.types.get("checklist")!;
    const entry = await services.api.call("entries.get", { entry: matchedIds.checklist, locale: "en" });
    const session = new EditorSession(services.api, { entry: matchedIds.checklist, locale: "en", changeset: null }, entry, { ...sessionOptions(model, type), delay: 1e9 });
    session.trackUndo(["items"]);
    session.trackRemoval("items[k:a2]", (session.values["items"] as JsonValue[]).find((item) => isObject(item) && item["key"] === "a2")!, "items", "a2");
    session.set("items[k:a2]", { key: "a2", type: "checklistItem", sys: { ref: null }, fields: { text: "Replaced", shortName: "second" } });
    await session.flush();
    session.undo();
    await session.flush();
    expect([session.unsaved, session.heldAt().length]).toEqual([false, 0]);
    const nb = (world.fields["nb"]!["items"] as JsonObject[]).find((item) => item["key"] === "a2")!;
    expect((nb["fields"] as JsonObject)["text"]).toBe("Billetter");
    session.dispose();
  });
});

describe("a matched list and Undo after any write", () => {
  it("brings every language back as it was", async () => {
    const command = fc.record({ kind: fc.nat(5), locale: fc.nat(2), pick: fc.nat(2), value: fc.constantFrom("A", "B", "C") });
    await fc.assert(
      fc.asyncProperty(fc.array(command, { minLength: 1, maxLength: 4 }), async (commands) => {
        const world = matchedWorld({ locales: ["en", "nb", "sv"] });
        const services = servicesFor(fakeHost(matchedHost(world)));
        const model = readForm(matchedManifest as Parameters<typeof readForm>[0], "en");
        const type = model.types.get("checklist")!;
        const entry = await services.api.call("entries.get", { entry: matchedIds.checklist, locale: "en" });
        const session = new EditorSession(services.api, { entry: matchedIds.checklist, locale: "en", changeset: null }, entry, { ...sessionOptions(model, type), delay: 1e9 });
        const locales = ["en", "nb", "sv"];
        for (const cmd of commands) {
          const locale = "en";
          const snapshot = Object.fromEntries(locales.map((locale) => [locale, JSON.parse(JSON.stringify(identityOf(world.fields[locale]!)))]));
          const items = world.fields[locale]!["items"] as JsonObject[];
          const pick = items[cmd.pick % items.length]!;
          const key = String(pick["key"]);
          session.trackUndo(["items"]);
          if (cmd.kind === 0) {
            session.trackRemoval(`items[k:${key}]`, session.valueAt(`items[k:${key}]`)!, "items", key);
            session.op({ op: "remove", path: "items", key });
          } else if (cmd.kind === 1) {
            const other = items.find((i) => i["key"] !== key)!;
            session.op({ op: "move", path: "items", key, before: String(other["key"]) });
          } else if (cmd.kind === 2) {
            session.op({ op: "insert", path: "items", value: { key: `n${cmd.value}`, type: "checklistItem", sys: { ref: null }, fields: { text: `${cmd.value} ${locale}`, shortName: cmd.value } } });
          } else if (cmd.kind === 3) {
            session.set(`items[k:${key}].text`, `${cmd.value} ${locale}`);
          } else if (cmd.kind === 4) {
            session.set(`items[k:${key}].shortName`, cmd.value);
          } else {
            session.set(`items[k:${key}]`, { key, type: "checklistItem", sys: { ref: null }, fields: { text: `Replaced ${cmd.value} ${locale}`, shortName: (pick["fields"] as JsonObject)["shortName"] ?? null } });
          }
          await session.flush();
          session.undo();
          await session.flush();
          expect(Object.fromEntries(locales.map((locale) => [locale, identityOf(world.fields[locale]!)]))).toEqual(snapshot);
          session.trackUndo(null);
        }
        session.dispose();
      }),
      { numRuns: Math.min(300, Math.ceil(iterations / 20)) },
    );
  });
});

describe("a formatted text two people write in at once", () => {
  it("loses no word of either that nobody took out or chose against", async () => {
    const said = { joined: 0, asked: 0 };
    await fc.assert(
      fc.asyncProperty(fc.array(textCommand, { minLength: 4, maxLength: 30 }), async (commands) => {
        const { joined, asked } = await writeTogether(commands);
        said.joined += joined;
        said.asked += asked;
      }),
      { numRuns: Math.ceil(iterations / 10), ...(seed === undefined ? {} : { seed }) },
    );
    expect(said.joined).toBeGreaterThan(20);
    expect(said.asked).toBeGreaterThan(20);
  });
});

