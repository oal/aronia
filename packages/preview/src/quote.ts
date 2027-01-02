// The words a comment quotes (docs/spec/15-comments.md): which field each text on the page is of, read once over the page
// without writing to it, a selection as a quote of one field with a little text on each side, and a quote found again in
// the field it is of. Text is compared as a person reads it: without stega marks, and with every run of whitespace, line
// break or step between blocks as one space.

import { parseEditableRef } from "./editable.js";
import { opensWithMark } from "./marks.js";
import { characterAt, cutText, QUOTE_CONTEXT, QUOTE_LENGTH } from "./protocol.js";
import { stegaSplit } from "./stega.js";

/** A field's address, as `data-aronia` and the marks have it. */
export interface FieldRef {
  entry: string;
  locale: string;
  path: string;
}

/** A stretch of a text node, in its own offsets (marks included). */
export interface Piece {
  node: Text;
  start: number;
  end: number;
}

/** One field's text where the page shows it: a field shown twice has two. */
export interface FieldText {
  ref: FieldRef;
  /** The page's text of it, and where each character is. */
  text: string;
  nodes: Text[];
  /** For each character: which of `nodes`, and its offset there. */
  at: { node: Uint32Array; offset: Uint32Array };
}

/** Elements a rich-text block can begin with: a mark that opens its first text is the address of all of it. */
const RICH = new Set(
  "P,H1,H2,H3,H4,H5,H6,PRE,BLOCKQUOTE,UL,OL,LI,DL,DT,DD,TABLE,THEAD,TBODY,TFOOT,TR,TD,TH,A,ABBR,B,CITE,CODE,DEL,EM,I,INS,KBD,MARK,S,SMALL,STRONG,SUB,SUP,U,SPAN".split(","),
);
/** Elements that are drawn inside a line: a step into or out of any other is a space. */
const INLINE = new Set("A,ABBR,B,BDI,BDO,CITE,CODE,DEL,DFN,EM,FONT,I,INS,KBD,LABEL,MARK,Q,S,SAMP,SMALL,SPAN,STRONG,SUB,SUP,TIME,U,VAR,WBR".split(","));

/** A mark, or what is left of a broken one: what `stegaClean` takes away. */
const MARKS = /\u2064[\u200b\u200c\u200d\u2060]*\u2064?/g;
const SPACE = /\s/;

const keyOf = (ref: FieldRef) => `${ref.entry}\u0000${ref.locale}\u0000${ref.path}`;

/** The element around a node that isn't drawn inside a line. */
export function blockAround(node: Node): Element | null {
  let element = node.nodeType === 1 ? (node as Element) : node.parentElement;
  while (element !== null && INLINE.has(element.tagName)) element = element.parentElement;
  return element;
}

/** Whether the person sees an element's text: laid out, visible, and not kept for a screen reader alone. */
function shows(element: HTMLElement): boolean {
  const view = element.ownerDocument.defaultView;
  if (view === null) return true;
  if (typeof element.checkVisibility === "function") {
    if (!element.checkVisibility({ visibilityProperty: true, checkVisibilityCSS: true })) return false;
  } else {
    if (view.getComputedStyle(element).visibility !== "visible") return false;
    for (let up: Element | null = element; up !== null; up = up.parentElement) if (view.getComputedStyle(up).display === "none") return false;
  }
  for (let up: HTMLElement | null = element; up !== null && up.offsetWidth <= 1 && up.offsetHeight <= 1; up = up.parentElement) {
    const { position, overflow } = view.getComputedStyle(up);
    if ((position === "absolute" || position === "fixed") && overflow === "hidden") return false;
  }
  return true;
}

/** Every field's text on the page as the person sees it, in its order, by address. */
export function fieldTexts(root: Element, ignored: (node: Node) => boolean): FieldText[] {
  const doc = root.ownerDocument;
  interface Draft {
    ref: FieldRef;
    pieces: (Piece & { gap: boolean })[];
  }
  const fields: Draft[] = [];
  const attributed = new Map<Element, Draft>();
  const rich = new Map<string, Draft>();
  /** The address a mark gives a whole block, by the block. */
  const opened = new Map<Element, FieldRef>();
  const add = (draft: Draft): Draft => {
    fields.push(draft);
    return draft;
  };
  /** The address of a text with no mark of its own: its block's, or the nearest attribute's, whichever is closer. */
  const around = (node: Text): Draft | null => {
    for (let element = node.parentElement; element !== null; element = element.parentElement) {
      const block = opened.get(element);
      if (block !== undefined) return rich.get(keyOf(block)) ?? null;
      const ref = parseEditableRef(element.getAttribute("data-aronia"));
      if (ref !== null) {
        const known = attributed.get(element);
        if (known !== undefined) return known;
        const draft = add({ ref, pieces: [] });
        attributed.set(element, draft);
        return draft;
      }
      if (element === root) break;
    }
    return null;
  };
  const walker = doc.createTreeWalker(root, 1 | 4, { acceptNode: (node) => (node.nodeType === 1 && (ignored(node) || (node as Element).classList.contains("aronia-hint")) ? 2 : 1) });
  const shown = new Map<Element, boolean>();
  const seen = (element: HTMLElement): boolean => {
    let known = shown.get(element);
    if (known === undefined) shown.set(element, (known = shows(element)));
    return known;
  };
  let last: Element | null = null;
  let broken = false;
  for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
    if (node.nodeType === 1) {
      if ((node as Element).tagName === "BR") broken = true;
      continue;
    }
    const text = node as Text;
    if (text.data.length === 0 || (text.parentElement !== null && !seen(text.parentElement))) continue;
    const block = blockAround(text);
    const gap = broken || block !== last;
    broken = false;
    last = block;
    if (opensWithMark(text.data)) {
      const ref = parseEditableRef(stegaSplit(text.data)[0]!.address)!;
      const key = keyOf(ref);
      const draft = rich.get(key) ?? add({ ref, pieces: [] });
      rich.set(key, draft);
      draft.pieces.push({ node: text, start: 0, end: text.data.length, gap });
      // All of the block: up while this is its first text.
      for (let element = text.parentElement; element !== null && element !== root && RICH.has(element.tagName) && firstText(element) === text; element = element.parentElement) opened.set(element, ref);
      continue;
    }
    const own = stegaSplit(text.data).filter((segment) => segment.address !== null);
    for (const segment of own) add({ ref: parseEditableRef(segment.address)!, pieces: [{ node: text, start: segment.start, end: segment.end, gap: true }] });
    if (own.length === 0) around(text)?.pieces.push({ node: text, start: 0, end: text.data.length, gap });
  }
  return fields.map(({ ref, pieces }) => read(ref, pieces)).filter((field) => field.text.length > 0);
}

/** The first text in an element that isn't only whitespace. */
function firstText(element: Element): Text | null {
  const walker = element.ownerDocument.createTreeWalker(element, 4);
  for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) if ((node as Text).data.trim().length > 0) return node as Text;
  return null;
}

function read(ref: FieldRef, pieces: readonly (Piece & { gap: boolean })[]): FieldText {
  const nodes: Text[] = [];
  const places: number[] = [];
  const offsets: number[] = [];
  let text = "";
  const put = (char: string, offset: number) => {
    if (char === " " && (text.length === 0 || text.endsWith(" "))) return;
    text += char;
    places.push(nodes.length - 1);
    offsets.push(offset);
  };
  for (const { node, start, end, gap } of pieces) {
    nodes.push(node);
    if (gap) put(" ", start);
    MARKS.lastIndex = 0;
    const data = node.data;
    let mark = MARKS.exec(data);
    for (let i = start; i < end; i++) {
      while (mark !== null && i >= mark.index + mark[0].length) mark = MARKS.exec(data);
      if (mark !== null && i >= mark.index) continue;
      put(SPACE.test(data[i]!) ? " " : data[i]!, i);
    }
  }
  return { ref, text, nodes, at: { node: Uint32Array.from(places), offset: Uint32Array.from(offsets) } };
}

/** The pieces of the page a stretch of a field's text is. */
export function piecesOf(field: FieldText, from: number, to: number): Piece[] {
  const out: Piece[] = [];
  for (let i = from; i < to; i++) {
    const node = field.nodes[field.at.node[i]!]!;
    const offset = field.at.offset[i]!;
    const open = out[out.length - 1];
    if (open !== undefined && open.node === node) open.end = offset + 1;
    else out.push({ node, start: offset, end: offset + 1 });
  }
  return out;
}

/** What is selected, as words of the field the selection begins in (the first it reaches): the field, and where in its text. */
export function selectedIn(fields: readonly FieldText[], range: Range): { field: FieldText; from: number; to: number } | null {
  for (const field of fields) {
    let from = -1;
    let to = -1;
    const inside = field.nodes.map((node) =>
      range.intersectsNode(node) ? { from: node === range.startContainer ? range.startOffset : 0, to: node === range.endContainer ? range.endOffset : node.data.length } : null,
    );
    if (inside.every((part) => part === null)) continue;
    for (let i = 0; i < field.text.length; i++) {
      const part = inside[field.at.node[i]!]!;
      const offset = field.at.offset[i]!;
      if (part === null || offset < part.from || offset >= part.to || field.text[i] === " ") continue;
      if (from < 0) from = i;
      to = i + 1;
    }
    if (from >= 0) return { field, from, to };
  }
  return null;
}

/** The words, cut at a word where there are too many, with what stands on each side of them: never half a character. */
export function quoteOf(field: FieldText, from: number, to: number): { quote: string; before: string; after: string; to: number } {
  const { text } = field;
  const start = characterAt(text, from);
  let end = characterAt(text, to, true);
  if (end - start > QUOTE_LENGTH) {
    const space = text.lastIndexOf(" ", start + QUOTE_LENGTH);
    end = space > start ? space : start + cutText(text.slice(start, end), QUOTE_LENGTH).length;
  }
  return { quote: text.slice(start, end), before: cutText(text.slice(0, start), QUOTE_CONTEXT, true), after: cutText(text.slice(end), QUOTE_CONTEXT), to: end };
}

const plain = (text: string) => text.replace(MARKS, "").replace(/\s+/g, " ");

/** How many characters two texts end, or begin, alike. */
function alike(a: string, b: string, fromEnd: boolean): number {
  const most = Math.min(a.length, b.length);
  let n = 0;
  while (n < most && (fromEnd ? a[a.length - 1 - n] === b[b.length - 1 - n] : a[n] === b[n])) n++;
  return n;
}

/** Where a quote is in a field's text: of several alike, the one with the text beside it that was there. Null where it isn't any more. */
export function findQuote(text: string, words: { quote: string; before?: string | undefined; after?: string | undefined }): { from: number; to: number; score: number } | null {
  const quote = plain(words.quote).trim();
  if (quote.length === 0) return null;
  const before = plain(words.before ?? "");
  const after = plain(words.after ?? "");
  let best: { from: number; to: number; score: number } | null = null;
  for (let from = text.indexOf(quote); from >= 0; from = text.indexOf(quote, from + 1)) {
    const to = from + quote.length;
    const score = alike(text.slice(0, from).trimEnd(), before.trimEnd(), true) + alike(text.slice(to).trimStart(), after.trimStart(), false);
    if (best === null || score > best.score) best = { from, to, score };
  }
  return best;
}
