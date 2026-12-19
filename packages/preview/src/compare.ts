// Comparing two frames (M24, docs/spec/07-frontend.md#comparing-two-frames-m24): the `compare` feature's messages. The
// admin outlines a changeset's changed regions (`aronia:outline`), the page says where it is when the person scrolls it
// (`aronia:scroll`), and the admin moves the other frame there (`aronia:scrollTo`). Anchors are regions' addresses, not
// pixels: the two sides' pages differ in length. The overlay's side is in `bridge.ts`; the admin's in its
// `editor/preview/link.ts`.

import { cleanSelectedText } from "./marks.js";

/** How an outline is drawn: the after side's solid, the before side's dashed. */
export type OutlineStyle = "solid" | "dashed";

/** An entry to outline: its regions at those paths (the changed ones), or all of its regions without `paths`. */
export interface OutlineEntry {
  entry: string;
  paths?: string[];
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
 * whole region does), and how far into its height the reference line is (`offset`, 0 to 1).
 */
export interface ScrollAnchor {
  entry: string;
  path: string;
  occurrence: number;
  text: string | null;
  offset: number;
}

/** Preview to admin (M24): where the page is after the person scrolled it: anchors, nearest first, and how far down it is (0 to 1). */
export interface ScrollMessage {
  type: "aronia:scroll";
  version: number;
  anchors: ScrollAnchor[];
  ratio: number;
}

/** Admin to preview (M24): scroll to the first anchor found, else to the ratio, at once. */
export interface ScrollToMessage {
  type: "aronia:scrollTo";
  version: number;
  anchors: ScrollAnchor[];
  ratio: number;
}

/** How many anchors a message carries at most (more are ignored). */
export const MAX_ANCHORS = 16;

/** How long a fingerprint of a region's text is, at most. */
export const FINGERPRINT_LENGTH = 64;

/** How far down the viewport the reference line is (clear of sticky headers). */
export const REFERENCE_LINE = 0.3;

/** How long after the person's own gesture in a frame its scrolling is theirs (and is said to the admin). */
export const GESTURE_MS = 600;

/** How long after a `aronia:scrollTo` the overlay applies it again while the page resizes (images that load late). */
export const SETTLE_MS = 1000;

/** A short fingerprint of a region's text: without stega marks, whitespace collapsed, at most {@link FINGERPRINT_LENGTH} characters. */
export function fingerprint(text: string): string {
  return cleanSelectedText(text).replace(/\s+/g, " ").trim().slice(0, FINGERPRINT_LENGTH);
}

const clamp = (n: number) => Math.min(1, Math.max(0, n));

function readAnchor(value: unknown): ScrollAnchor | null {
  if (typeof value !== "object" || value === null) return null;
  const { entry, path, occurrence, text, offset } = value as Partial<Record<keyof ScrollAnchor, unknown>>;
  if (typeof entry !== "string" || typeof path !== "string" || entry.length === 0 || path.length === 0) return null;
  if (typeof occurrence !== "number" || !Number.isInteger(occurrence) || occurrence < 0) return null;
  if (typeof offset !== "number" || !Number.isFinite(offset)) return null;
  if (text !== null && text !== undefined && typeof text !== "string") return null;
  return { entry, path, occurrence, text: typeof text === "string" && text.length > 0 ? text.slice(0, FINGERPRINT_LENGTH) : null, offset: clamp(offset) };
}

function readPosition(m: { anchors?: unknown; ratio?: unknown }): { anchors: ScrollAnchor[]; ratio: number } | null {
  if (!Array.isArray(m.anchors) || typeof m.ratio !== "number" || !Number.isFinite(m.ratio)) return null;
  const anchors = m.anchors.slice(0, MAX_ANCHORS).map(readAnchor);
  if (anchors.some((a) => a === null)) return null;
  return { anchors: anchors as ScrollAnchor[], ratio: clamp(m.ratio) };
}

/** Reads an outline message: null for anything else, or another version of the protocol. */
export function readOutline(data: unknown, version: number): OutlineMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; entries?: unknown; style?: unknown; labels?: unknown };
  if (m.type !== "aronia:outline" || m.version !== version || !Array.isArray(m.entries)) return null;
  const entries: OutlineEntry[] = [];
  for (const item of m.entries) {
    if (typeof item !== "object" || item === null) return null;
    const { entry, paths } = item as { entry?: unknown; paths?: unknown };
    if (typeof entry !== "string" || entry.length === 0) return null;
    if (paths === undefined) entries.push({ entry });
    else if (Array.isArray(paths) && paths.every((p): p is string => typeof p === "string" && p.length > 0)) entries.push({ entry, paths });
    else return null;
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
  const m = data as { type?: unknown; version?: unknown; anchors?: unknown; ratio?: unknown };
  if (m.type !== "aronia:scrollTo" || m.version !== version) return null;
  const position = readPosition(m);
  return position === null ? null : { type: "aronia:scrollTo", version, ...position };
}
