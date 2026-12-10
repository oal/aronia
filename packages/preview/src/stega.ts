// Stega marks (docs/spec/07-frontend.md#stega): a field's address (`entryId:locale:path`, what `editable()` emits)
// written in invisible characters at the end of a value, so text on the page maps back to its field without
// attributes. The engine marks preview reads for the admin's pane (`Aronia-Stega: 1`); the overlay reads the marks.
//
// A mark is U+2064, the address's UTF-8 bytes as four characters each (two bits per character, high bits first:
// U+200B 0, U+200C 1, U+200D 2, U+2060 3), then U+2064. Written twice, on purpose: this file and the engine's
// `Aronia.Content.Stega`; both run tests/fixtures/stega/cases.json.

import { parseEditableRef } from "./editable.js";

const DELIMITER = "⁤";
const DIGITS = ["​", "‌", "‍", "⁠"] as const;

function digit(char: string): number {
  switch (char) {
    case "​":
      return 0;
    case "‌":
      return 1;
    case "‍":
      return 2;
    case "⁠":
      return 3;
    default:
      return -1;
  }
}

const utf8 = new TextEncoder();
// `ignoreBOM`: a byte order mark at the address's start is part of it, as the engine's decoder keeps it.
const strict = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true });

/** A piece of a marked string: its text (marks removed) up to a mark, and that mark's address (null for text after the last). */
export interface StegaSegment {
  text: string;
  address: string | null;
  /** Where the piece starts in the marked string (UTF-16 offset). */
  start: number;
  /** Where it ends, after its mark (UTF-16 offset). */
  end: number;
}

/** The mark for an address. */
function markOf(address: string): string {
  let out = DELIMITER;
  for (const byte of utf8.encode(address)) {
    out += DIGITS[(byte >> 6) & 3]! + DIGITS[(byte >> 4) & 3]! + DIGITS[(byte >> 2) & 3]! + DIGITS[byte & 3]!;
  }
  return out + DELIMITER;
}

/** The address a mark's data characters hold, or null when they don't hold one (junk is ignored). */
function addressOf(data: string): string | null {
  if (data.length === 0 || data.length % 4 !== 0) return null;
  const bytes = new Uint8Array(data.length / 4);
  for (let i = 0; i < bytes.length; i++) {
    let byte = 0;
    for (let j = 0; j < 4; j++) byte = (byte << 2) | digit(data[i * 4 + j]!);
    bytes[i] = byte;
  }
  let address: string;
  try {
    address = strict.decode(bytes);
  } catch {
    return null;
  }
  return parseEditableRef(address) ? address : null;
}

/**
 * Appends the mark for `address` to `value`. An empty value, or one that already carries a mark (any U+2064), comes
 * back as it is.
 */
export function stegaEncode(value: string, address: string): string {
  if (value.length === 0 || value.includes(DELIMITER)) return value;
  return value + markOf(address);
}

/**
 * Puts the mark for `address` before `value`: how the engine marks a rich-text block's first text, so the overlay makes
 * the block the region of a mark that opens a text (a plain value's mark is appended, and its region is the element
 * holding it). An empty value, or one that already carries a mark, comes back as it is.
 */
export function stegaEncodeBefore(value: string, address: string): string {
  if (value.length === 0 || value.includes(DELIMITER)) return value;
  return markOf(address) + value;
}

/**
 * Splits a marked string into its pieces, each the text up to a mark and the mark's address; text after the last mark
 * is a piece with a null address. Marks that don't decode to an address are removed and don't end a piece.
 */
export function stegaSplit(value: string): StegaSegment[] {
  const segments: StegaSegment[] = [];
  let text = "";
  let start = 0;
  let i = 0;
  while (i < value.length) {
    const char = value[i]!;
    if (char !== DELIMITER) {
      text += char;
      i++;
      continue;
    }
    // A mark: U+2064, its data characters, then U+2064 (a mark without its closing delimiter is junk).
    let j = i + 1;
    while (j < value.length && digit(value[j]!) >= 0) j++;
    const closed = j < value.length && value[j] === DELIMITER;
    const address = closed ? addressOf(value.slice(i + 1, j)) : null;
    i = closed ? j + 1 : j;
    if (address !== null) {
      segments.push({ text, address, start, end: i });
      text = "";
      start = i;
    }
  }
  if (text.length > 0) segments.push({ text, address: null, start, end: value.length });
  return segments;
}

/** The address of the first mark in `value` that holds one, or null. */
export function stegaDecode(value: string): string | null {
  if (!value.includes(DELIMITER)) return null;
  for (const segment of stegaSplit(value)) if (segment.address !== null) return segment.address;
  return null;
}

function cleanString(value: string): string {
  if (!value.includes(DELIMITER)) return value;
  let out = "";
  let i = 0;
  while (i < value.length) {
    const char = value[i]!;
    if (char !== DELIMITER) {
      out += char;
      i++;
      continue;
    }
    i++;
    while (i < value.length && digit(value[i]!) >= 0) i++;
    if (i < value.length && value[i] === DELIMITER) i++;
  }
  return out;
}

/**
 * Removes every mark: from a string, or deeply from arrays and plain objects (a new value; anything else passes
 * through). Clean a value before comparing it, using it as a key, cutting it to a length or putting it in a URL.
 */
export function stegaClean<T>(value: T): T {
  if (typeof value === "string") return cleanString(value) as T;
  if (Array.isArray(value)) return value.map((item: unknown) => stegaClean(item)) as T;
  if (value !== null && typeof value === "object" && Object.getPrototypeOf(value) === Object.prototype) {
    const out: Record<string, unknown> = {};
    for (const [key, item] of Object.entries(value)) out[key] = stegaClean(item);
    return out as T;
  }
  return value;
}

/** Whether a string may hold a mark (a cheap test before splitting). */
export function hasStega(value: string | null | undefined): boolean {
  return typeof value === "string" && value.includes(DELIMITER);
}

/**
 * Whether a preview's reads ask for stega marks (docs/spec/07-frontend.md#stega): only inside the admin's pane, while
 * the session has a confirmed admin origin, and unless the front end turned it off (an adapter's `stega: false`).
 */
export function previewWantsStega(session: { adminOrigin?: string | null } | null | undefined, enabled: boolean | undefined = true): boolean {
  return enabled !== false && typeof session?.adminOrigin === "string" && session.adminOrigin.length > 0;
}
