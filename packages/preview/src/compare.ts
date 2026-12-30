// Comparing two frames (M24, docs/spec/07-frontend.md#comparing-two-frames-m24): the `compare` feature's anchors. The
// admin outlines a changeset's changed regions (`aronia:outline`), the page says where it is when the person scrolls it
// (`aronia:scroll`), and the admin moves the other frame there (`aronia:scrollTo`). Anchors are regions' addresses, not
// pixels: the two sides' pages differ in length. The messages are in `protocol.ts`, the overlay's side in `bridge.ts`.

import { cleanSelectedText } from "./marks.js";
import { FINGERPRINT_LENGTH, MAX_ANCHORS, type ScrollAnchor } from "./protocol.js";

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
