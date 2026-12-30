// Two changes of the same rich text joined (docs/spec/13-admin.md#saving). Both started from one text (`base`); what each
// changed in blocks the other left alone goes together by itself. Where both changed the same block, or put something in at the
// same place, nobody can say which is right: that is contested, and the person chooses. Pure, as patch.ts.
import type { JsonValue } from "@aronia-cms/client";
import { canonical, isObject, type JsonObject } from "./diff.js";
import { identityOf } from "./patch.js";

type Value = JsonValue | undefined;
type Blocks = readonly JsonValue[];

/** Whose stands where both changed the same: yours, theirs, or theirs with yours after it. */
export type Side = "mine" | "theirs" | "both";

/** Two changes of a text put together. */
export interface JoinedText {
  /** Whether nothing is contested: every side is then the same text. */
  certain: boolean;
  /** The whole text with a side's blocks where both changed the same. */
  pick(side: Side): JsonValue;
  /** The contested blocks alone, as a text, to be shown beside each other. */
  contested: { mine: JsonValue; theirs: JsonValue };
}

/** Blocks whose own blocks are joined one by one. A table is one block: its rows and columns belong together. */
const HOLDERS: ReadonlySet<JsonValue | undefined> = new Set(["bulletList", "orderedList", "listItem", "blockquote"]);

/** Above this the texts aren't compared block by block: all that lies between the first and the last difference is one change. */
const MOST_COMPARED = 4_000_000;

const contentOf = (node: JsonObject): Blocks => (Array.isArray(node["content"]) ? node["content"] : []);
const isDoc = (value: Value): value is JsonObject => isObject(value) && value["type"] === "doc" && Array.isArray(value["content"]);
const print = (value: Value) => canonical(identityOf(value ?? null));
const printAll = (blocks: Blocks) => blocks.map(print);

/** A run of blocks replaced: `[from, to)` of the base by `[start, end)` of the side. */
export interface Hunk {
  from: number;
  to: number;
  start: number;
  end: number;
}

/** Blocks changed beside each other, as many as before, are each a change of their own. */
function paired(h: Hunk): Hunk[] {
  const count = h.to - h.from;
  if (count !== h.end - h.start) return [h];
  return Array.from({ length: count }, (_, i) => ({ from: h.from + i, to: h.from + i + 1, start: h.start + i, end: h.start + i + 1 }));
}

/** What a side changed, by the longest run of blocks it has in common with the base. */
export function hunksOf(base: readonly string[], side: readonly string[]): Hunk[] {
  let head = 0;
  while (head < base.length && head < side.length && base[head] === side[head]) head++;
  let tail = 0;
  while (tail < base.length - head && tail < side.length - head && base[base.length - 1 - tail] === side[side.length - 1 - tail]) tail++;
  const [n, m] = [base.length - head - tail, side.length - head - tail];
  if (n === 0 && m === 0) return [];
  if (n === 0 || m === 0 || n * m > MOST_COMPARED) return paired({ from: head, to: head + n, start: head, end: head + m });
  // `length[i][j]`: the most blocks the rest of both have in common.
  const length = Array.from({ length: n + 1 }, () => new Uint32Array(m + 1));
  for (let i = n - 1; i >= 0; i--)
    for (let j = m - 1; j >= 0; j--) length[i]![j] = base[head + i] === side[head + j] ? length[i + 1]![j + 1]! + 1 : Math.max(length[i + 1]![j]!, length[i]![j + 1]!);
  const hunks: Hunk[] = [];
  let [i, j] = [0, 0];
  while (i < n || j < m) {
    const [from, start] = [i, j];
    while ((i < n || j < m) && !(i < n && j < m && base[head + i] === side[head + j])) {
      if (j >= m || (i < n && length[i + 1]![j]! >= length[i]![j + 1]!)) i++;
      else j++;
    }
    if (i > from || j > start) hunks.push(...paired({ from: head + from, to: head + i, start: head + start, end: head + j }));
    while (i < n && j < m && base[head + i] === side[head + j]) [i, j] = [i + 1, j + 1];
  }
  return hunks;
}

const grew = (h: Hunk) => h.end - h.start > h.to - h.from;

/** Whether two sides' changes touch the same blocks, or put something in at the same place. */
function meet(a: Hunk, b: Hunk): boolean {
  if (a.from < b.to && b.from < a.to) return true;
  // One after the other: their order is certain, unless both have new blocks at the place where they meet.
  const [insert, other] = a.from === a.to ? [a, b] : [b, a];
  if (insert.from !== insert.to) return false;
  return insert.from >= other.from && insert.from <= other.to && (grew(other) || (insert.from > other.from && insert.from < other.to));
}

interface Joined {
  certain: boolean;
  pick: Record<Side, JsonValue[]>;
  mine: JsonValue[];
  theirs: JsonValue[];
}

function joinBlocks(base: Blocks, ours: Blocks, theirs: Blocks): Joined {
  const [b, o, t] = [printAll(base), printAll(ours), printAll(theirs)];
  const [mineHunks, theirHunks] = [hunksOf(b, o), hunksOf(b, t)];
  const out: Joined = { certain: true, pick: { mine: [], theirs: [], both: [] }, mine: [], theirs: [] };
  const push = (side: Side, blocks: Blocks) => void out.pick[side].push(...blocks);
  const all = (blocks: Blocks) => (["mine", "theirs", "both"] as const).forEach((side) => push(side, blocks));
  /** A stretch of the base as a side has it: its hunks in there replaced. */
  const stretch = (side: Blocks, hunks: readonly Hunk[], from: number, to: number): JsonValue[] => {
    const blocks: JsonValue[] = [];
    let at = from;
    for (const h of hunks) {
      blocks.push(...base.slice(at, h.from), ...side.slice(h.start, h.end));
      at = h.to;
    }
    return [...blocks, ...base.slice(at, to)];
  };
  let [i, j, at] = [0, 0, 0];
  while (i < mineHunks.length || j < theirHunks.length) {
    // The changes that meet, one after another, are one stretch.
    const mine: Hunk[] = [];
    const other: Hunk[] = [];
    const before = (x: Hunk | undefined, y: Hunk | undefined) => x !== undefined && (y === undefined || x.from < y.from || (x.from === y.from && x.to <= y.to));
    before(mineHunks[i], theirHunks[j]) ? mine.push(mineHunks[i++]!) : other.push(theirHunks[j++]!);
    for (let size = 0; size < mine.length + other.length; ) {
      size = mine.length + other.length;
      while (i < mineHunks.length && other.some((h) => meet(h, mineHunks[i]!))) mine.push(mineHunks[i++]!);
      while (j < theirHunks.length && mine.some((h) => meet(h, theirHunks[j]!))) other.push(theirHunks[j++]!);
    }
    const hunks = [...mine, ...other];
    const from = Math.min(...hunks.map((h) => h.from));
    const to = Math.max(...hunks.map((h) => h.to));
    all(base.slice(at, from));
    at = to;
    const [m, s] = [stretch(ours, mine, from, to), stretch(theirs, other, from, to)];
    if (mine.length === 0 || other.length === 0 || printAll(m).join() === printAll(s).join()) {
      all(mine.length === 0 ? s : other.length === 0 ? m : s);
      continue;
    }
    const inner = to - from === 1 && m.length === 1 && s.length === 1 ? joinHolder(base[from], m[0], s[0]) : null;
    if (inner === null) {
      out.certain = false;
      push("mine", m);
      push("theirs", s);
      push("both", [...s, ...m]);
      out.mine.push(...m);
      out.theirs.push(...s);
      continue;
    }
    const { joined, holder } = inner;
    for (const side of ["mine", "theirs", "both"] as const) push(side, joined.pick[side].length > 0 ? [holder(joined.pick[side])] : []);
    if (joined.certain) continue;
    out.certain = false;
    if (joined.mine.length > 0) out.mine.push(holder(joined.mine));
    if (joined.theirs.length > 0) out.theirs.push(holder(joined.theirs));
  }
  all(base.slice(at));
  return out;
}

/** The blocks inside a list, an item or a quote both changed. */
function joinHolder(base: Value, ours: Value, theirs: Value): { joined: Joined; holder: (content: JsonValue[]) => JsonValue } | null {
  if (!isObject(base) || !isObject(ours) || !isObject(theirs) || !HOLDERS.has(base["type"])) return null;
  const around = ({ content: _, ...rest }: JsonObject) => print(rest);
  if (around(base) !== around(ours) || around(base) !== around(theirs)) return null;
  return { joined: joinBlocks(contentOf(base), contentOf(ours), contentOf(theirs)), holder: (content) => ({ ...theirs, content }) };
}

/** The keys of the components in some blocks. */
function componentKeys(blocks: Blocks): string[] {
  return blocks.flatMap((node): string[] => {
    if (!isObject(node)) return [];
    const { attrs } = node;
    return [...(node["type"] === "component" && isObject(attrs) && typeof attrs["key"] === "string" ? [attrs["key"]] : []), ...componentKeys(contentOf(node))];
  });
}
const unique = (keys: readonly string[]) => new Set(keys).size === keys.length;

/** The blocks with a new key on each component that has one of `taken`: a component kept twice is two. */
function freshKeys(blocks: Blocks, taken: ReadonlySet<string>, newKey: () => string): JsonValue[] {
  return blocks.map((node) => {
    if (!isObject(node)) return node;
    const { attrs } = node;
    if (node["type"] === "component" && isObject(attrs) && typeof attrs["key"] === "string" && taken.has(attrs["key"])) return { ...node, attrs: { ...attrs, key: newKey() } };
    return Array.isArray(node["content"]) ? { ...node, content: freshKeys(node["content"], taken, newKey) } : node;
  });
}

/**
 * Two rich texts that both started from `base`, put together; null where these aren't rich texts (an empty field is an empty
 * one). `newKey` makes the keys of components that are kept twice.
 */
export function joinTexts(base: Value, ours: Value, theirs: Value, newKey: () => string = () => crypto.randomUUID()): JoinedText | null {
  if (![base, ours, theirs].some(isDoc) || ![base, ours, theirs].every((v) => isDoc(v) || v === null || v === undefined)) return null;
  const blocks = (v: Value): Blocks => (isDoc(v) ? contentOf(v) : []);
  const [b, o, t] = [blocks(base), blocks(ours), blocks(theirs)];
  const around = (theirs ?? ours ?? base) as JsonObject;
  const doc = (content: JsonValue[]): JsonValue => ({ ...around, content });
  let joined = joinBlocks(b, o, t);
  // A component moved on one side and changed on the other would be there twice, or not at all: the texts are whole then.
  if (![joined.pick.mine, joined.pick.theirs].every((side) => unique(componentKeys(side)))) {
    joined = { certain: false, pick: { mine: [...o], theirs: [...t], both: [...t, ...o] }, mine: [...o], theirs: [...t] };
  }
  const { certain, pick, mine, theirs: other } = joined;
  let both: JsonValue | null = null;
  return {
    certain,
    pick: (side) => {
      // Nothing left of it where the field is empty: empty as it is there, not a text without paragraphs.
      const empty = side === "mine" ? ours : theirs;
      if (pick[side].length === 0 && !isDoc(empty)) return empty ?? null;
      if (side !== "both") return doc(pick[side]);
      return (both ??= doc(unique(componentKeys(pick.both)) ? pick.both : keepBoth(pick.both, newKey)));
    },
    contested: { mine: doc(mine), theirs: doc(other) },
  };
}

/** Blocks where a component may stand twice: each after its first gets a key of its own. */
function keepBoth(blocks: Blocks, newKey: () => string): JsonValue[] {
  const taken = new Set<string>();
  return blocks.map((node) => {
    const [fresh] = freshKeys([node], taken, newKey);
    for (const key of componentKeys([node])) taken.add(key);
    return fresh!;
  });
}
