// Comparing two frames (M24, docs/spec/07-frontend.md#comparing-two-frames-m24): the `compare` feature's messages. The
// admin outlines a changeset's changed regions (`aronia:outline`), the page says where it is when the person scrolls it
// (`aronia:scroll`), and the admin moves the other frame there (`aronia:scrollTo`). Anchors are regions' addresses, not
// pixels: the two sides' pages differ in length. The overlay's side is in `bridge.ts`; the admin's in its
// `editor/preview/link.ts`.

import { cleanSelectedText } from "./marks.js";

/** How an outline is drawn: the after side's solid, the before side's dashed. */
export type OutlineStyle = "solid" | "dashed";

/** A changed block (or table row) inside a field's region: the field's path, a fingerprint of its text, and which match of that text it is (M24). */
export interface OutlineBlock {
  path: string;
  text: string;
  occurrence: number;
}

/**
 * An entry to outline: its regions at those paths (the changed ones), or all of its regions without `paths`; where it
 * has changed blocks, those inside the field's region (with `current` the index of the one being reviewed); and a
 * changed field or component (`currentPath`, e.g. `body[k:q]`) whose own regions are the current one when it has no
 * block fingerprint.
 */
export interface OutlineEntry {
  entry: string;
  paths?: string[];
  blocks?: OutlineBlock[];
  current?: number;
  currentPath?: string;
}

/**
 * Admin to preview (M24): outline these entries' regions, in this style, with one label per entry (`labels`, by entry id;
 * an entry without one gets none). The set replaces the last; an empty `entries` clears it. It is the admin's opt-in too:
 * the page says where it is (`aronia:scroll`) only once one came.
 */
export interface OutlineMessage {
  type: "aronia:outline";
  version: number;
  entries: OutlineEntry[];
  style: OutlineStyle;
  labels: Record<string, string>;
}

/**
 * A place on the page, by a region: its address, which of the regions with that address it is in document order
 * (`occurrence`, from 0), a short fingerprint of its text (`text`; null for a region holding others, as a rich-text field's
 * whole region does), where the reference line is from its top (`offset`, signed CSS pixels: negative while the region is
 * below the line, more than its height once it is above), and its height (`height`, CSS pixels).
 */
export interface ScrollAnchor {
  entry: string;
  path: string;
  occurrence: number;
  text: string | null;
  offset: number;
  height: number;
}

/** Preview to admin (M24): where the page is after the person scrolled it: anchors, nearest first, and how far down it is (0 to 1). */
export interface ScrollMessage {
  type: "aronia:scroll";
  version: number;
  anchors: ScrollAnchor[];
  ratio: number;
}

/**
 * Admin to preview (M24): put the reference line where the other frame's is, by the anchors this page shares with it
 * (`lineTarget`), else at the ratio, at once. With `entry`, bring that entry's first outlined region (else its first region)
 * into view instead, and stay put when the page has none.
 */
export interface ScrollToMessage {
  type: "aronia:scrollTo";
  version: number;
  anchors: ScrollAnchor[];
  ratio: number;
  entry?: string;
  /** A field of `entry` to bring into view (else its first outlined region), M24. */
  path?: string;
  /** A changed block (or table row) to bring into view, by its text inside the field's region; falls back to the field's region. */
  block?: OutlineBlock;
}

/** How many anchors a message carries at most (more are ignored). */
export const MAX_ANCHORS = 24;

/** How many changed blocks one outline entry (or a scroll-to) may name (more are ignored). */
export const MAX_BLOCKS = 64;

/** How long a fingerprint of a region's text is, at most. */
export const FINGERPRINT_LENGTH = 64;

/** How far down the viewport the reference line is (clear of sticky headers). */
export const REFERENCE_LINE = 0.3;

/** How long after the person's own gesture in a frame its scrolling is theirs (and is said to the admin). */
export const GESTURE_MS = 600;

/** Where a region brought into view (`entry` in `aronia:scrollTo`) has its top: this far down the viewport. */
export const REVEAL_LINE = 0.15;

/** How long after a `aronia:scrollTo` the overlay applies it again while the page resizes (images that load late). */
export const SETTLE_MS = 1000;

/** A short fingerprint of a region's text: without stega marks, whitespace collapsed, at most {@link FINGERPRINT_LENGTH} characters. */
export function fingerprint(text: string): string {
  return cleanSelectedText(text).replace(/\s+/g, " ").trim().slice(0, FINGERPRINT_LENGTH);
}

const clamp = (n: number) => Math.min(1, Math.max(0, n));

/** A region of the page as the overlay measures it: its anchor's address and text, its top (from the viewport's top) and height, in CSS pixels. */
export interface PlacedRegion {
  entry: string;
  path: string;
  occurrence: number;
  text: string | null;
  top: number;
  height: number;
}

/** How many anchors crossing the reference line, and on either side of it, a position carries. */
const CROSSING = 8;
const BESIDE = 8;
/** Of the regions on one side, the nearest this many; then ones at doubling distances, so a shared one is found past a long stretch only one page has. */
const NEAREST = 4;

/**
 * Where the page is, by its regions (every region with an address, changed or not): those crossing the reference line
 * (smallest first), then the nearest above and below it, then a few further away at doubling distances. Each with where
 * the line is from its top in pixels, so the other frame can keep the content both pages share aligned.
 */
export function anchorsAt(regions: readonly PlacedRegion[], line: number): ScrollAnchor[] {
  const shown = regions.filter((r) => r.height > 0 && Number.isFinite(r.top));
  const crossing = shown.filter((r) => r.top <= line && r.top + r.height > line).sort((a, b) => a.height - b.height);
  const spread = (list: { r: PlacedRegion; d: number }[]): PlacedRegion[] => {
    list.sort((a, b) => a.d - b.d);
    const out = list.slice(0, NEAREST);
    let next = Math.max(100, (out.at(-1)?.d ?? 0) * 2);
    for (const item of list.slice(NEAREST)) {
      if (out.length >= BESIDE) break;
      if (item.d < next) continue;
      out.push(item);
      next = item.d * 2;
    }
    return out.map((x) => x.r);
  };
  const above = spread(shown.filter((r) => r.top + r.height <= line).map((r) => ({ r, d: line - (r.top + r.height) })));
  const below = spread(shown.filter((r) => r.top > line).map((r) => ({ r, d: r.top - line })));
  return [...crossing.slice(0, CROSSING), ...above, ...below].slice(0, MAX_ANCHORS).map((r) => ({
    entry: r.entry,
    path: r.path,
    occurrence: r.occurrence,
    text: r.text,
    offset: line - r.top,
    height: r.height,
  }));
}

/**
 * Where the other frame's reference line falls on this page, as pixels from this page's own line (how far to scroll), or
 * null when the pages share no anchor. Each anchor is found here by its address and text (the nearest occurrence), else by
 * its address and occurrence; a find is sure when the text matched, or the address is the only one of its kind on both
 * sides as far as this page knows. The tops and bottoms found make a mapping from the other page to this one; the line
 * falls between the nearest sure point at or above it and the nearest below it, in proportion (so inside a region both
 * pages have, the same content is at the line; while the other page is in a stretch only it has, this one holds), or as
 * far past the one point found. Unsure finds count only when no sure one is on that side.
 */
export function lineTarget(anchors: readonly ScrollAnchor[], regions: readonly PlacedRegion[], line: number): number | null {
  const byAddress = new Map<string, PlacedRegion[]>();
  for (const r of regions) {
    if (!(r.height > 0)) continue;
    const key = `${r.entry}\u0000${r.path}`;
    const list = byAddress.get(key);
    if (list) list.push(r);
    else byAddress.set(key, [r]);
  }
  const points: { lead: number; at: number; sure: boolean }[] = [];
  for (const a of anchors) {
    const same = byAddress.get(`${a.entry}\u0000${a.path}`) ?? [];
    let hit: PlacedRegion | undefined;
    let sure = false;
    if (a.text !== null) {
      hit = same.filter((r) => r.text === a.text).sort((x, y) => Math.abs(x.occurrence - a.occurrence) - Math.abs(y.occurrence - a.occurrence))[0];
      sure = hit !== undefined;
    }
    if (hit === undefined) {
      hit = same.find((r) => r.occurrence === a.occurrence && (r.text === null) === (a.text === null));
      sure = hit !== undefined && (a.text === null || (same.length === 1 && a.occurrence === 0));
    }
    if (hit === undefined) continue;
    points.push({ lead: -a.offset, at: hit.top - line, sure });
    if (a.height > 0) points.push({ lead: -a.offset + a.height, at: hit.top + hit.height - line, sure });
  }
  const pick = <T extends { sure: boolean }>(list: T[]): T | undefined => list.find((p) => p.sure) ?? list[0];
  const p = pick(points.filter((x) => x.lead <= 0).sort((x, y) => y.lead - x.lead));
  const q = pick(points.filter((x) => x.lead >= 0 && (p === undefined || x.at >= p.at)).sort((x, y) => x.lead - y.lead));
  if (p !== undefined && q !== undefined) return q.lead === p.lead ? p.at : p.at + ((0 - p.lead) * (q.at - p.at)) / (q.lead - p.lead);
  if (p !== undefined) return p.at - p.lead;
  if (q !== undefined) return q.at - q.lead;
  return null;
}

function readAnchor(value: unknown): ScrollAnchor | null {
  if (typeof value !== "object" || value === null) return null;
  const { entry, path, occurrence, text, offset, height } = value as Partial<Record<keyof ScrollAnchor, unknown>>;
  if (typeof entry !== "string" || typeof path !== "string" || entry.length === 0 || path.length === 0) return null;
  if (typeof occurrence !== "number" || !Number.isInteger(occurrence) || occurrence < 0) return null;
  if (typeof offset !== "number" || !Number.isFinite(offset)) return null;
  if (height !== undefined && (typeof height !== "number" || !Number.isFinite(height) || height < 0)) return null;
  if (text !== null && text !== undefined && typeof text !== "string") return null;
  return { entry, path, occurrence, text: typeof text === "string" && text.length > 0 ? text.slice(0, FINGERPRINT_LENGTH) : null, offset, height: typeof height === "number" ? height : 0 };
}

function readPosition(m: { anchors?: unknown; ratio?: unknown }): { anchors: ScrollAnchor[]; ratio: number } | null {
  if (!Array.isArray(m.anchors) || typeof m.ratio !== "number" || !Number.isFinite(m.ratio)) return null;
  const anchors = m.anchors.slice(0, MAX_ANCHORS).map(readAnchor);
  if (anchors.some((a) => a === null)) return null;
  return { anchors: anchors as ScrollAnchor[], ratio: clamp(m.ratio) };
}

function readBlock(value: unknown): OutlineBlock | null {
  if (typeof value !== "object" || value === null) return null;
  const { path, text, occurrence } = value as Partial<Record<keyof OutlineBlock, unknown>>;
  if (typeof path !== "string" || path.length === 0) return null;
  if (typeof text !== "string" || text.length === 0 || text.length > FINGERPRINT_LENGTH) return null;
  if (typeof occurrence !== "number" || !Number.isInteger(occurrence) || occurrence < 0) return null;
  return { path, text, occurrence };
}

/** Reads an outline message: null for anything else, or another version of the protocol. */
export function readOutline(data: unknown, version: number): OutlineMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; entries?: unknown; style?: unknown; labels?: unknown };
  if (m.type !== "aronia:outline" || m.version !== version || !Array.isArray(m.entries)) return null;
  const entries: OutlineEntry[] = [];
  for (const item of m.entries) {
    if (typeof item !== "object" || item === null) return null;
    const { entry, paths, blocks: rawBlocks, current, currentPath } = item as { entry?: unknown; paths?: unknown; blocks?: unknown; current?: unknown; currentPath?: unknown };
    if (typeof entry !== "string" || entry.length === 0) return null;
    const entryOut: OutlineEntry = { entry };
    if (paths !== undefined) {
      if (!Array.isArray(paths) || !paths.every((p): p is string => typeof p === "string" && p.length > 0)) return null;
      entryOut.paths = paths;
    }
    if (rawBlocks !== undefined) {
      if (!Array.isArray(rawBlocks)) return null;
      const read = rawBlocks.slice(0, MAX_BLOCKS).map(readBlock);
      if (read.some((b) => b === null)) return null;
      entryOut.blocks = read as OutlineBlock[];
      if (current !== undefined) {
        if (typeof current !== "number" || !Number.isInteger(current) || current < 0) return null;
        if (current < entryOut.blocks.length) entryOut.current = current;
      }
    } else if (current !== undefined) return null;
    if (currentPath !== undefined) {
      if (typeof currentPath !== "string" || currentPath.length === 0) return null;
      entryOut.currentPath = currentPath;
    }
    entries.push(entryOut);
  }
  const labels: Record<string, string> = {};
  if (typeof m.labels === "object" && m.labels !== null) {
    for (const [entry, label] of Object.entries(m.labels)) if (typeof label === "string") labels[entry] = label;
  }
  return { type: "aronia:outline", version, entries, style: m.style === "dashed" ? "dashed" : "solid", labels };
}

/** Reads a scroll-to message (admin to preview): null for anything else, or another version of the protocol. */
export function readScrollTo(data: unknown, version: number): ScrollToMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; anchors?: unknown; ratio?: unknown; entry?: unknown; path?: unknown; block?: unknown };
  if (m.type !== "aronia:scrollTo" || m.version !== version) return null;
  const position = readPosition(m);
  if (position === null) return null;
  const out: ScrollToMessage = { type: "aronia:scrollTo", version, ...position };
  if (typeof m.entry === "string" && m.entry.length > 0) out.entry = m.entry;
  if (m.path !== undefined) {
    if (typeof m.path !== "string" || m.path.length === 0) return null;
    out.path = m.path;
  }
  if (m.block !== undefined) {
    const block = readBlock(m.block);
    if (block === null) return null;
    out.block = block;
  }
  return out;
}
