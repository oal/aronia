// The overlay's index of stega marks (docs/spec/07-frontend.md#stega): which elements the page's marked text and
// attributes make regions of, kept beside the DOM in a WeakMap, so nothing the framework renders is written to (and
// hydration is untouched). A marked text node's region is its parent element (a formatting element that starts a block,
// as rich text's first text often sits in, gives way to the block: `regionElement`); an element with several marks has
// a region per mark, told apart by the marked text's own box. Marks in `alt`, `title` and `aria-label` make the element
// itself a region. A rich-text block's mark opens its first text (the engine writes it before the text), a plain value's
// follows it: only the first climbs from a formatting element to its block.

import { parseEditableRef } from "./editable.js";
import { hasStega, stegaClean, stegaSplit } from "./stega.js";

/** One region found from a mark: the element, the field's address, and the marked text (null for an attribute's mark). */
export interface MarkRegion {
  element: Element;
  ref: { entry: string; locale: string; path: string };
  /** The text node holding the mark, or null when the mark is in an attribute. */
  node: Text | null;
  /** The marked text's span in the node (UTF-16 offsets, the mark included). */
  start: number;
  end: number;
  /**
   * The mark opens its text (a rich-text block's, written before the text): its region is the block's text, not the
   * mark's own (zero-width) span (M17-C2).
   */
  opens?: boolean;
}

/** The attributes whose marks make their element a region. */
export const MARKED_ATTRIBUTES = ["alt", "title", "aria-label"] as const;

const SHOW_TEXT = 4;

/** Inline formatting elements rich text renders its marks as (bold, italic, a link, inline code, …). */
const FORMATTING = new Set(["A", "ABBR", "B", "CITE", "CODE", "DEL", "EM", "I", "INS", "KBD", "MARK", "S", "SMALL", "STRONG", "SUB", "SUP", "U"]);

/** The blocks rich text renders (a paragraph, a heading, a list item, a quote, a table cell, …). */
const BLOCKS = new Set(["BLOCKQUOTE", "DD", "DT", "FIGCAPTION", "H1", "H2", "H3", "H4", "H5", "H6", "LI", "P", "TD", "TH"]);

/** An element's first child that shows something (comments and whitespace-only text aside). */
function firstContent(element: Element): Node | null {
  for (let child = element.firstChild; child !== null; child = child.nextSibling) {
    if (child.nodeType === 1) return child;
    if (child.nodeType === 3 && (child as Text).data.trim().length > 0) return child;
  }
  return null;
}

/**
 * Whether a text node opens with a mark (whitespace aside): how the engine marks a rich-text block's first text
 * (`stegaEncodeBefore`), where a plain value's mark is appended.
 */
export function opensWithMark(data: string): boolean {
  const first = stegaSplit(data)[0];
  return first !== undefined && first.address !== null && first.text.trim().length === 0 && parseEditableRef(first.address) !== null;
}

/**
 * The element a marked text node makes a region of: its parent, or, for a rich-text block's mark (one that opens the
 * text, `opensWithMark`) whose parent is a formatting element that starts a block (`<p><strong>Bold</strong> and
 * more</p>`), that block, so the region is the paragraph rather than its first bold words. A plain value's mark (appended)
 * never climbs: in `<p><a>{author.name}</a> wrote this</p>` the author's name is the link, not the paragraph.
 */
export function regionElement(node: Text): Element | null {
  let element: Element | null = node.parentElement;
  if (element === null || !FORMATTING.has(element.tagName) || !opensWithMark(node.data)) return element;
  let child: Node = node;
  for (let depth = 0; depth < 8 && element !== null && FORMATTING.has(element.tagName) && firstContent(element) === child; depth++) {
    const block: Element | null = element.parentElement;
    if (block === null || firstContent(block) !== element) break;
    if (BLOCKS.has(block.tagName)) return block;
    if (!FORMATTING.has(block.tagName)) break;
    child = element;
    element = block;
  }
  return node.parentElement;
}

/** A mark's digit characters, a run of which opens a selection that starts inside a mark. */
const PARTIAL_MARK = /^[\u200b\u200c\u200d\u2060]+(?:\u2064|$)/;

/**
 * Text taken out of the page (a copy, a drag) without marks: every mark (`stegaClean`), and the tail of one the
 * selection starts inside (its digits up to the closing U+2064), which `stegaClean` can't tell from text.
 */
export function cleanSelectedText(text: string): string {
  return stegaClean(text.replace(PARTIAL_MARK, ""));
}

/** Whether taken-out text needs cleaning: a mark, or the tail of one at its start. */
export function needsCleaning(text: string): boolean {
  return hasStega(text) || PARTIAL_MARK.test(text);
}

/** Where a point is from a box: 0 inside it. */
function distance(rect: { left: number; right: number; top: number; bottom: number }, x: number, y: number): number {
  const dx = x < rect.left ? rect.left - x : x > rect.right ? x - rect.right : 0;
  const dy = y < rect.top ? rect.top - y : y > rect.bottom ? y - rect.bottom : 0;
  return Math.hypot(dx, dy);
}

export class MarkIndex {
  /** Each element's regions, by the text node (or `attr:name`) that holds their marks. */
  private readonly regions = new WeakMap<Element, Map<Node | string, MarkRegion[]>>();
  /** The elements that had regions, for highlighting (pruned of elements that left the page). */
  private readonly elements = new Set<Element>();

  constructor(
    private readonly doc: Document,
    /** Nodes the index never reads (the overlay's own). */
    private readonly ignored: (node: Node) => boolean,
  ) {}

  /** Reads every mark under `root` (the page at mount, or what a mutation added). */
  scan(root: Node): void {
    if (this.ignored(root)) return;
    if (root.nodeType === 3) {
      this.readText(root as Text);
      return;
    }
    if (root.nodeType !== 1 && root.nodeType !== 9 && root.nodeType !== 11) return;
    if (root.nodeType === 1) this.readAttributes(root as Element);
    const walker = this.doc.createTreeWalker(root, SHOW_TEXT);
    for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
      if (!this.ignored(node)) this.readText(node as Text);
    }
    if (root.nodeType === 1 || root.nodeType === 9 || root.nodeType === 11) {
      const selector = MARKED_ATTRIBUTES.map((name) => `[${name}]`).join(",");
      for (const element of (root as ParentNode).querySelectorAll(selector)) {
        if (!this.ignored(element)) this.readAttributes(element);
      }
    }
  }

  /** Whether any mark was found (the overlay watches the page for more only then, or in the admin's pane). */
  get found(): boolean {
    return this.elements.size > 0;
  }

  /** Reads what a batch of mutations changed; elements that left the page are let go. */
  update(records: readonly MutationRecord[]): void {
    let removed = false;
    for (const record of records) {
      if (record.type === "childList" && record.removedNodes.length > 0) removed = true;
      if (this.ignored(record.target)) continue;
      if (record.type === "characterData") this.readText(record.target as Text);
      else if (record.type === "attributes") this.readAttributes(record.target as Element);
      else for (const node of record.addedNodes) this.scan(node);
    }
    if (removed) this.prune();
  }

  /** Lets go of the elements that left the page. */
  private prune(): void {
    for (const element of this.elements) if (!element.isConnected) this.elements.delete(element);
  }

  private entries(element: Element): Map<Node | string, MarkRegion[]> {
    let map = this.regions.get(element);
    if (!map) {
      map = new Map();
      this.regions.set(element, map);
    }
    return map;
  }

  private readText(node: Text): void {
    const element = regionElement(node);
    if (!element) return;
    const data = node.data;
    if (!hasStega(data)) {
      this.regions.get(element)?.delete(node);
      return;
    }
    const found: MarkRegion[] = [];
    const opens = opensWithMark(data);
    for (const segment of stegaSplit(data)) {
      const ref = segment.address !== null ? parseEditableRef(segment.address) : null;
      if (ref) found.push({ element, ref, node, start: segment.start, end: segment.end, ...(opens && found.length === 0 ? { opens: true } : {}) });
    }
    this.store(element, node, found);
  }

  private readAttributes(element: Element): void {
    for (const name of MARKED_ATTRIBUTES) {
      const value = element.getAttribute(name);
      const found: MarkRegion[] = [];
      if (hasStega(value)) {
        for (const segment of stegaSplit(value!)) {
          const ref = segment.address !== null ? parseEditableRef(segment.address) : null;
          if (ref) found.push({ element, ref, node: null, start: 0, end: 0 });
        }
      }
      if (found.length > 0 || this.regions.get(element)?.has(`attr:${name}`)) this.store(element, `attr:${name}`, found);
    }
  }

  private store(element: Element, key: Node | string, found: MarkRegion[]): void {
    const map = this.entries(element);
    if (found.length === 0) map.delete(key);
    else {
      map.set(key, found);
      this.elements.add(element);
    }
  }

  /** An element's regions, as the page has them now (text nodes that moved away or changed left out). */
  regionsOf(element: Element): MarkRegion[] {
    const map = this.regions.get(element);
    if (!map) return [];
    const out: MarkRegion[] = [];
    for (const [key, list] of map) {
      if (typeof key !== "string" && (!key.isConnected || regionElement(key as Text) !== element)) {
        map.delete(key);
        continue;
      }
      out.push(...list);
    }
    return out;
  }

  /** Every region on the page, for highlighting. */
  all(): MarkRegion[] {
    const out: MarkRegion[] = [];
    for (const element of this.elements) {
      if (!element.isConnected) {
        this.elements.delete(element);
        continue;
      }
      out.push(...this.regionsOf(element));
    }
    return out;
  }

  /**
   * The boxes a region's marked text takes on screen: the element's own box for one mark, an attribute's, or a mark that
   * opens its text (a rich-text block's, whose text is the block).
   */
  boxes(region: MarkRegion): DOMRect[] {
    const own = region.node === null || region.opens === true || this.regionsOf(region.element).length <= 1;
    if (!own && region.node !== null) {
      const range = this.doc.createRange();
      range.setStart(region.node, region.start);
      range.setEnd(region.node, Math.min(region.end, region.node.data.length));
      const rects = [...range.getClientRects()].filter((r) => r.width > 0 || r.height > 0);
      if (rects.length > 0) return rects;
    }
    return [region.element.getBoundingClientRect()];
  }

  /**
   * The region under a point, from the element the pointer is on: the closest element with regions, and of an
   * element's several regions the one whose text's box holds the point (else the nearest); a block's region (a mark
   * that opens its text) gives way to a mark's own text inside it where both hold the point.
   */
  at(target: Element | null, x: number, y: number): MarkRegion | null {
    for (let element = target; element !== null; element = element.parentElement) {
      const regions = this.regionsOf(element);
      if (regions.length === 0) continue;
      if (regions.length === 1) return regions[0]!;
      let best: MarkRegion | null = null;
      let bestDistance = Infinity;
      for (const region of regions) {
        for (const rect of this.boxes(region)) {
          const d = distance(rect, x, y);
          if (d < bestDistance || (d === bestDistance && best?.opens === true && region.opens !== true)) {
            best = region;
            bestDistance = d;
          }
        }
      }
      return best ?? regions[0]!;
    }
    return null;
  }
}
