// An entry's changes in reading order (docs/spec/13-admin.md#comparing-on-the-pages-m24): each changed field, and inside
// rich text each changed block or table row, with the text each changed block shows (the overlay finds it inside the
// field's region) and which of the pages the changeset compared it is on. Also whether an entry only changed text, which
// decides which compare view leads. Reads changesets.diff's values; holds no rule about what is allowed.
import type { JsonValue } from "@aronia-cms/client";
import { FINGERPRINT_LENGTH } from "@aronia-cms/preview/protocol";
import type { TableCellNode, TableHeaderNode, TableNode, TableRowNode } from "@aronia-cms/richtext";
import type { FormModel } from "./form.js";
import {
  diffRichText,
  groupChanges,
  isObject,
  isRichText,
  topField,
  type Change,
  type RichBlock,
  type RichTextRow,
  type TableCellDiff,
  type TableRowDiff,
} from "./diff.js";

/** The part fields a diff carries (structurally EntryDiff's parts). */
export interface PartLike {
  locale: string | null;
  changes: readonly Change[];
  conflicts?: readonly unknown[];
}

/** An entry as changesets.diff and changesets.compare give it, as far as its changes and view go. */
export interface EntryLike {
  type: string;
  created: boolean;
  parts: readonly PartLike[];
  changes: readonly { kind: string; locale?: string | null }[];
  visibility?: unknown;
  publishUntil?: unknown;
}

/** A changed block's place on a page: its field path, a fingerprint of its text, and which match of that text it is. */
export interface BlockRef {
  path: string;
  text: string;
  occurrence: number;
}

/**
 * One change in reading order: a structural, visibility or end-time change, a field change (text, reference, image, component, a
 * whole rich-text field), a block in rich text, a component node in it, or a table row in it. `before`/`after` are the
 * block's place on each side where it has a text fingerprint; a component's own address (`body[k:q]`) is in
 * `beforeComponent`/`afterComponent` instead (its rendered text isn't stored). `scrollBefore`/`scrollAfter` are where
 * the frames go on each side to show it (a block only one side has names the nearest kept block before it on the other
 * side).
 */
export interface EntryChange {
  key: string;
  /** The part it is in, or -1 for a structural, visibility or end-time change. */
  part: number;
  path: string;
  kind: "structure" | "visibility" | "publishUntil" | "field" | "block" | "tableRow";
  before?: BlockRef | undefined;
  after?: BlockRef | undefined;
  /** A rich-text component's own address on the side that has it (no block text to fingerprint). */
  beforeComponent?: string | undefined;
  afterComponent?: string | undefined;
  scrollBefore?: BlockRef | undefined;
  scrollAfter?: BlockRef | undefined;
}

/** A short fingerprint of a block's text, as the overlay's `fingerprint()` makes it: whitespace collapsed, at most {@link FINGERPRINT_LENGTH} characters. */
export function fingerprintText(text: string): string {
  return text.replace(/\s+/g, " ").trim().slice(0, FINGERPRINT_LENGTH);
}

/** The text nodes' text under a rich-text node, in document order (as the DOM's textContent), or null for a component whose rendered text isn't stored. */
function rawText(value: unknown): string | null {
  if (Array.isArray(value)) {
    let out = "";
    for (const item of value) {
      const part = rawText(item);
      if (part === null) return null;
      out += part;
    }
    return out;
  }
  if (!isObject(value as JsonValue)) return "";
  const obj = value as Record<string, unknown>;
  if (obj["type"] === "component") return null;
  if (obj["type"] === "text") return typeof obj["text"] === "string" ? obj["text"] : "";
  if (obj["type"] === "hardBreak") return "";
  return obj["content"] === undefined ? "" : rawText(obj["content"]);
}

/** A block's text (null for a component or when a component is inside it, whose rendered text the stored document doesn't know). */
function blockText(block: RichBlock): string | null {
  const text = rawText(block);
  return text === null ? null : fingerprintText(text);
}

function rowText(row: TableRowNode): string | null {
  const text = rawText(row.content);
  return text === null ? null : fingerprintText(text);
}

/** A rich-text component node's own address for the overlay: its field and key (`body[k:q]`), or null when it has none. */
function componentPath(block: RichBlock, path: string): string | null {
  if (block.type !== "component") return null;
  const attrs = (block as unknown as { attrs?: { key?: unknown } }).attrs;
  const key = attrs?.key;
  return typeof key === "string" && key.length > 0 ? `${path}[k:${key}]` : path;
}

function cellRaw(cell: TableHeaderNode | TableCellNode): string | null {
  return rawText(cell.content);
}

/** A table row's fingerprint on the side before a change (the edited cells' before content, a removed row itself). */
function lineTextBefore(row: TableRowDiff): string | null {
  if (row.kind === "edited") {
    const parts = row.cells.map((cell) => cellRaw(cell.kind === "edited" ? cell.before : cell.kind === "same" ? cell.before : cell.cell));
    return parts.every((p) => p !== null) ? fingerprintText(parts.join("")) : null;
  }
  if (row.kind === "added") return null;
  return rowText(row.kind === "same" ? row.before : row.row);
}

/** A table row's fingerprint on the side after a change (the edited cells' after content, an added row itself). */
function lineTextAfter(row: TableRowDiff): string | null {
  if (row.kind === "edited") {
    const parts = row.cells.map((cell) => cellRaw(cell.kind === "edited" ? cell.after : cell.kind === "same" ? cell.after : cell.cell));
    return parts.every((p) => p !== null) ? fingerprintText(parts.join("")) : null;
  }
  if (row.kind === "removed") return null;
  return rowText(row.kind === "same" ? row.after : row.row);
}

/** The field definition of a change's top-level field, when the model knows the entry type and field. */
function fieldKindOf(entry: EntryLike, model: FormModel | undefined, path: string): string | null {
  if (model === undefined) return null;
  const type = model.types.get(entry.type);
  if (type === undefined) return null;
  const field = type.fields.find((f) => f.key === topField(path));
  return field?.kind ?? null;
}

/** Whether a rich-text value (either side) holds an embedded component node anywhere. */
function hasComponent(value: JsonValue | undefined): boolean {
  if (Array.isArray(value)) return value.some(hasComponent);
  if (!isObject(value)) return false;
  if (value["type"] === "component") return true;
  return hasComponent(value["content"]);
}

function changesAreTextOnly(entry: EntryLike, model: FormModel | undefined): boolean {
  if (entry.created || entry.visibility || entry.publishUntil) return false;
  if (entry.changes.some((c) => !(entry.created && c.kind === "create"))) return false;
  let changed = 0;
  for (const part of entry.parts) {
    for (const change of part.changes) {
      changed++;
      const kind = fieldKindOf(entry, model, change.path);
      if (kind === null) {
        // Without the model, read the values' shape: strings or plain rich text.
        if (typeof change.before === "string" && typeof change.after === "string") continue;
        if ((isRichText(change.before) || isRichText(change.after)) && (change.before === null || isRichText(change.before)) && (change.after === null || isRichText(change.after))) {
          if (!hasComponent(change.before) && !hasComponent(change.after)) continue;
        }
        return false;
      }
      if (kind === "text") continue;
      if (kind === "richText") {
        if (hasComponent(change.before) || hasComponent(change.after)) return false;
        if (change.before !== null && !isRichText(change.before)) return false;
        if (change.after !== null && !isRichText(change.after)) return false;
        continue;
      }
      return false;
    }
  }
  return changed > 0;
}

/**
 * Which view leads an entry when the address names none: only text and rich-text (without component nodes) field changes
 * open on Text and page where there is room, else Text; anything else (images, assets, references, components,
 * structural changes, created or removed entries) on Pages.
 */
export function defaultCompareView(entry: EntryLike | null | undefined, model: FormModel | undefined, room: boolean, phone: boolean): "text" | "both" | "pages" {
  if (entry === null || entry === undefined || !changesAreTextOnly(entry, model)) return "pages";
  return room && !phone ? "both" : "text";
}

/** A block's text fingerprint from a value at a change path, for tests and callers that need the same rule. */
export function fingerprintBlock(block: JsonValue): string | null {
  return blockText(block as unknown as RichBlock);
}

interface RefCounts {
  count: (path: string, text: string | null) => BlockRef | undefined;
  last: BlockRef | undefined;
}

function countsFor(path: string): RefCounts {
  const seen = new Map<string, number>();
  return {
    count(p, text) {
      if (text === null || text.length === 0) return undefined;
      const occurrence = seen.get(text) ?? 0;
      seen.set(text, occurrence + 1);
      const ref = { path: p, text, occurrence };
      this.last = ref;
      return ref;
    },
    last: undefined,
  };
}

/** A changed table's rows in reading order, each row's change or an unchanged row's refs kept for fallbacks. */
function tableChanges(
  row: Extract<RichTextRow, { kind: "table" }>,
  path: string,
  base: string,
  part: number,
  beforeCounts: RefCounts,
  afterCounts: RefCounts,
  changes: EntryChange[],
  rowIndex: number,
): void {
  // The table element itself is a candidate too (its text is its rows' text concatenated); count it so row occurrences
  // line up with the elements the overlay finds inside the field.
  beforeCounts.count(path, blockText(row.before as unknown as RichBlock));
  afterCounts.count(path, blockText(row.after as unknown as RichBlock));
  row.rows.forEach((diff, i) => {
    const key = `${base}:b${rowIndex}:r${i}`;
    if (diff.kind === "same") {
      beforeCounts.count(path, lineTextBefore(diff));
      afterCounts.count(path, lineTextAfter(diff));
      return;
    }
    if (diff.kind === "edited") {
      const before = beforeCounts.count(path, lineTextBefore(diff));
      const after = afterCounts.count(path, lineTextAfter(diff));
      changes.push({ key, part, path, kind: "tableRow", before, after, scrollBefore: before, scrollAfter: after });
      return;
    }
    if (diff.kind === "removed") {
      const before = beforeCounts.count(path, lineTextBefore(diff));
      const scrollAfter = afterCounts.last;
      changes.push({ key, part, path, kind: "tableRow", before, scrollBefore: before, scrollAfter });
      return;
    }
    const after = afterCounts.count(path, lineTextAfter(diff));
    const scrollBefore = beforeCounts.last;
    changes.push({ key, part, path, kind: "tableRow", after, scrollBefore, scrollAfter: after });
  });
}

/** A rich-text change's rows: each changed block or table row in reading order, with the block refs the overlay finds. */
function richTextChanges(change: Change, part: number, base: string, changes: EntryChange[]): void {
  const path = change.path;
  const rows = diffRichText(change.before, change.after);
  const beforeCounts = countsFor(path);
  const afterCounts = countsFor(path);
  rows.forEach((row, i) => {
    if (row.kind === "same") {
      for (const block of row.blocks) {
        if (block.type === "table") {
          // A whole unchanged table: count its element and its rows so later occurrences line up.
          const table = block as unknown as TableNode;
          beforeCounts.count(path, blockText(block));
          afterCounts.count(path, blockText(block));
          for (const tableRow of table.content ?? []) {
            const text = rowText(tableRow);
            beforeCounts.count(path, text);
            afterCounts.count(path, text);
          }
        } else {
          const text = blockText(block);
          beforeCounts.count(path, text);
          afterCounts.count(path, text);
        }
      }
      return;
    }
    const key = `${base}:b${i}`;
    if (row.kind === "edited") {
      const before = beforeCounts.count(path, blockText(row.before));
      const after = afterCounts.count(path, blockText(row.after));
      changes.push({ key, part, path, kind: "block", before, after, scrollBefore: before, scrollAfter: after });
      return;
    }
    if (row.kind === "removed") {
      const before = beforeCounts.count(path, blockText(row.block));
      const beforeComponent = componentPath(row.block, path) ?? undefined;
      if (row.block.type === "table") {
        const table = row.block as unknown as TableNode;
        for (const tableRow of table.content ?? []) beforeCounts.count(path, rowText(tableRow));
      }
      const scrollAfter = afterCounts.last;
      changes.push({ key, part, path, kind: "block", before, ...(beforeComponent !== undefined ? { beforeComponent } : {}), scrollBefore: before, scrollAfter });
      return;
    }
    if (row.kind === "added") {
      const after = afterCounts.count(path, blockText(row.block));
      const afterComponent = componentPath(row.block, path) ?? undefined;
      if (row.block.type === "table") {
        const table = row.block as unknown as TableNode;
        for (const tableRow of table.content ?? []) afterCounts.count(path, rowText(tableRow));
      }
      const scrollBefore = beforeCounts.last;
      changes.push({ key, part, path, kind: "block", after, ...(afterComponent !== undefined ? { afterComponent } : {}), scrollBefore, scrollAfter: after });
      return;
    }
    if (row.kind === "list") {
      const before = beforeCounts.count(path, blockText(row.before as unknown as RichBlock));
      const after = afterCounts.count(path, blockText(row.after as unknown as RichBlock));
      changes.push({ key: `${base}:b${i}`, part, path, kind: "block", before, after, scrollBefore: before, scrollAfter: after });
      return;
    }
    tableChanges(row, path, base, part, beforeCounts, afterCounts, changes, i);
  });
}

/** Whether a ValueDiff's pair of values is rich text (the same test FieldDiff makes). */
function isRichTextChange(defKind: string | null, before: JsonValue, after: JsonValue): boolean {
  if (defKind === "richText") return true;
  return defKind === null && [before, after].every((v) => v === null || isRichText(v)) && [before, after].some(isRichText);
}

/** Emits the changes of one ValueDiff (a field or a field inside an item), recursing inside rich text to blocks and rows (not when `whole`: a new entry's). */
function valueChanges(
  path: string,
  before: JsonValue,
  after: JsonValue,
  defKind: string | null,
  part: number,
  changes: EntryChange[],
  whole: boolean,
): void {
  const base = `p${part}:${path}`;
  if (!whole && isRichTextChange(defKind, before, after)) {
    richTextChanges({ path, before, after }, part, base, changes);
  } else {
    changes.push({ key: base, part, path, kind: "field" });
  }
}

/** The structural changes EntryChanges shows (not the create a New entry badge already says, nor a visibility or end-time change shown separately). */
export function shownStructuralChanges(entry: Pick<EntryLike, "created" | "changes" | "visibility" | "publishUntil">): EntryLike["changes"] {
  return entry.changes.filter((c) => !(entry.created && c.kind === "create") && !(entry.visibility && c.kind === "visibility") && !(entry.publishUntil && c.kind === "publishUntil"));
}

/**
 * An entry's changes in reading order: structural changes, a visibility change, an end-time change, then each change per part as the entry's
 * changes render (grouped per top-level field and component item), with rich text split into its changed blocks and
 * table rows. A new entry's fields are each one change: none of its text is new beside other text.
 */
export function listEntryChanges(entry: EntryLike, model?: FormModel): EntryChange[] {
  const changes: EntryChange[] = [];
  shownStructuralChanges(entry).forEach((_, i) => changes.push({ key: `s${i}`, part: -1, path: "", kind: "structure" }));
  if (entry.visibility) changes.push({ key: "vis", part: -1, path: "", kind: "visibility" });
  if (entry.publishUntil) changes.push({ key: "until", part: -1, path: "", kind: "publishUntil" });
  entry.parts.forEach((part, partIndex) => {
    if (part.changes.length === 0 && (part.conflicts?.length ?? 0) === 0) return;
    for (const group of groupChanges(part.changes)) {
      const topDef = fieldKindOf(entry, model, group.field);
      if (group.whole !== null && group.rows.length === 0) {
        valueChanges(group.whole.path, group.whole.before, group.whole.after, topDef, partIndex, changes, entry.created);
        continue;
      }
      if (group.whole !== null) {
        valueChanges(group.whole.path, group.whole.before, group.whole.after, topDef, partIndex, changes, entry.created);
      }
      for (const row of group.rows) {
        if (row.kind === "order") {
          changes.push({ key: `p${partIndex}:${row.order.list}#order`, part: partIndex, path: row.order.list, kind: "field" });
          continue;
        }
        if (row.kind === "value") {
          const def = defKindIn(entry, model, row.change.path);
          valueChanges(row.change.path, row.change.before, row.change.after, def, partIndex, changes, entry.created);
          continue;
        }
        const item = row.item;
        if (item.status === "added" || item.status === "removed" || item.status === "replaced") {
          changes.push({ key: `p${partIndex}:${item.path}`, part: partIndex, path: item.path, kind: "field" });
        } else {
          for (const fieldChange of item.fields) {
            const path = `${item.path}.${fieldChange.path}`;
            valueChanges(path, fieldChange.before, fieldChange.after, defKindIn(entry, model, path), partIndex, changes, entry.created);
          }
        }
      }
    }
  });
  return changes;
}

/** The kind of a nested value's field: a component's field is not a top-level field, so read its shape. */
function defKindIn(entry: EntryLike, model: FormModel | undefined, path: string): string | null {
  const kind = fieldKindOf(entry, model, path);
  // Only a path whose top-level field is itself this field has its declared kind; a nested path reads by shape.
  return topField(path) === path ? kind : null;
}

/** The field change key for a value rendered by ValueDiff (`part` and full path). */
export function fieldChangeKey(part: number, path: string): string {
  return `p${part}:${path}`;
}

/** The change key of a rich-text row (and table row) as RichTextDiff renders it. */
export function richTextChangeKey(part: number, path: string, rowIndex: number, tableRow?: number): string {
  return `p${part}:${path}:b${rowIndex}${tableRow === undefined ? "" : `:r${tableRow}`}`;
}

/** The changed blocks, components and current change of one side, for the overlay's outline. */
export interface OutlineBlocks {
  before: BlockRef[];
  after: BlockRef[];
  /** Changed components' own addresses (`body[k:q]`) on each side. */
  beforeComponents: string[];
  afterComponents: string[];
  /** The current change's index in `before`/`after`, only on the side that has that block. */
  currentBefore?: number;
  currentAfter?: number;
  /** The current change's component address, only on the side that has it. */
  currentComponentBefore?: string;
  currentComponentAfter?: string;
}

/**
 * The changed blocks (and table rows) of an entry in reading order, per side for the overlay's outline: each side gets
 * only what it has (a one-sided block is not borrowed onto the other side, where it would outline an equal unchanged
 * block), and a changed component is named by its own address. The current change is indexed separately per side, when
 * that side has it.
 */
export function outlineBlocks(changes: readonly EntryChange[], currentKey: string | null): OutlineBlocks {
  const before: BlockRef[] = [];
  const after: BlockRef[] = [];
  const beforeComponents: string[] = [];
  const afterComponents: string[] = [];
  let currentBefore: number | undefined;
  let currentAfter: number | undefined;
  let currentComponentBefore: string | undefined;
  let currentComponentAfter: string | undefined;
  for (const change of changes) {
    if (change.kind !== "block" && change.kind !== "tableRow") continue;
    const current = change.key === currentKey;
    if (change.before !== undefined) {
      if (current) currentBefore = before.length;
      before.push(change.before);
    } else if (change.beforeComponent !== undefined) {
      if (current) currentComponentBefore = change.beforeComponent;
      if (!beforeComponents.includes(change.beforeComponent)) beforeComponents.push(change.beforeComponent);
    }
    if (change.after !== undefined) {
      if (current) currentAfter = after.length;
      after.push(change.after);
    } else if (change.afterComponent !== undefined) {
      if (current) currentComponentAfter = change.afterComponent;
      if (!afterComponents.includes(change.afterComponent)) afterComponents.push(change.afterComponent);
    }
  }
  return {
    before,
    after,
    beforeComponents,
    afterComponents,
    ...(currentBefore === undefined ? {} : { currentBefore }),
    ...(currentAfter === undefined ? {} : { currentAfter }),
    ...(currentComponentBefore === undefined ? {} : { currentComponentBefore }),
    ...(currentComponentAfter === undefined ? {} : { currentComponentAfter }),
  };
}

/** At most `max` items, as a window around `current` when it is past the first window (so the current one stays in it). */
export function outlineWindow<T>(items: readonly T[], current: number | undefined, max: number): { items: T[]; current?: number } {
  if (items.length <= max) return { items: [...items], ...(current !== undefined && current >= 0 && current < items.length ? { current } : {}) };
  if (current === undefined || current < 0 || current >= items.length) return { items: items.slice(0, max) };
  const half = Math.floor(max / 2);
  const start = Math.max(0, Math.min(current - half, items.length - max));
  return { items: items.slice(start, start + max), current: current - start };
}
