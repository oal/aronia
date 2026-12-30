// Where in a region's text a person clicked (docs/spec/07-frontend.md#fields-opened-over-the-page): the text block under the
// pointer, the place in it and the word there, so the admin puts the caret at the same place in the field it opens. A block
// is told by its text, since the page's markup is the template's own.

import { cleanSelectedText } from "./marks.js";

/** A place in a region's text. The numbers count characters of `text`. */
export interface CaretPlace {
  /** The text of the block that was clicked, as the page shows it. */
  text: string;
  /** How many blocks before it in the region have the same text. */
  nth: number;
  at: number;
  /** The word at the place (both are `at` where there is none). */
  from: number;
  to: number;
  /** A double-click: the word is selected. */
  select?: true;
}

const WORD = /[\p{L}\p{N}\p{M}_]/u;
const INSIDE = /['’]/;

/** The word around a place in a text; empty at the place where there is none. */
export function wordAt(text: string, at: number): { from: number; to: number } {
  const inWord = (i: number) => i >= 0 && i < text.length && (WORD.test(text[i]!) || isPair(text, i) || (INSIDE.test(text[i]!) && WORD.test(text[i - 1] ?? "") && WORD.test(text[i + 1] ?? "")));
  let from = at;
  let to = at;
  while (inWord(from - 1)) from--;
  while (inWord(to)) to++;
  return { from, to };
}

/** Half of a letter outside the basic plane. */
function isPair(text: string, i: number): boolean {
  const code = text.charCodeAt(i);
  if (code < 0xd800 || code > 0xdfff) return false;
  const start = code >= 0xdc00 ? i - 1 : i;
  return WORD.test(text.slice(start, start + 2));
}

/** The text node and offset under a point (the caret a click would place), where the browser can tell. */
export function caretAt(doc: Document, x: number, y: number): { node: Node; offset: number } | null {
  const d = doc as Document & {
    caretPositionFromPoint?: (x: number, y: number) => { offsetNode: Node; offset: number } | null;
    caretRangeFromPoint?: (x: number, y: number) => Range | null;
  };
  try {
    if (typeof d.caretPositionFromPoint === "function") {
      const position = d.caretPositionFromPoint(x, y);
      return position ? { node: position.offsetNode, offset: position.offset } : null;
    }
    if (typeof d.caretRangeFromPoint === "function") {
      const range = d.caretRangeFromPoint(x, y);
      return range ? { node: range.startContainer, offset: range.startOffset } : null;
    }
  } catch {
    // A browser that can't tell: the caret goes to the end.
  }
  return null;
}

/** The block a node's text belongs to: the nearest element around it that isn't drawn inline, within the region. */
function blockOf(node: Node, region: Element): Element {
  const view = region.ownerDocument.defaultView;
  for (let at = node.parentElement; at !== null && at !== region; at = at.parentElement) {
    const display = view?.getComputedStyle(at).display ?? "block";
    if (!display.startsWith("inline") && display !== "contents") return at;
  }
  return region;
}

/** The place in a region's text under a point, or null where there is no text. */
export function placeAt(region: Element, x: number, y: number, select: boolean): CaretPlace | null {
  const doc = region.ownerDocument;
  const caret = caretAt(doc, x, y);
  if (caret === null || caret.node.nodeType !== 3 || !region.contains(caret.node)) return null;
  const clicked = blockOf(caret.node, region);
  const blocks = new Map<Element, string>();
  let at = 0;
  const walk = doc.createTreeWalker(region, 1 | 4);
  for (let node = walk.nextNode(); node !== null; node = walk.nextNode()) {
    if (node.nodeType === 1 && (node as Element).tagName !== "BR") continue;
    const block = blockOf(node, region);
    const before = blocks.get(block) ?? "";
    if (node === caret.node) at = before.length + cleanSelectedText((node as Text).data.slice(0, caret.offset)).length;
    blocks.set(block, before + (node.nodeType === 1 ? "\n" : cleanSelectedText((node as Text).data)));
  }
  const text = blocks.get(clicked) ?? "";
  if (text.trim().length === 0) return null;
  const squeezed = (s: string) => s.replace(/\s+/g, "");
  let nth = 0;
  for (const [block, other] of blocks) {
    if (block === clicked) break;
    if (squeezed(other) === squeezed(text)) nth++;
  }
  return { text, nth, at, ...wordAt(text, at), ...(select ? { select: true as const } : {}) };
}
