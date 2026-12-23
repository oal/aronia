// HTML in to the rich-text AST (docs/spec/07-frontend.md#rich-text, ADR 0007): the same conversion as the domain core's
// Aronia.Content.Html, so `{ "$html": "…" }` on the server gives the same document `fromHtml` here does;
// tests/fixtures/richtext/html-input holds the cases both run. No dependencies, no DOM, no regexes over the input.

import type { RichText } from "./types.js";
import { RICH_TEXT_SCHEMA_VERSION } from "./types.js";
import { isSafeHref } from "./html.js";

/** A construct the HTML had that rich text can't express, and where in the source (1-based; a tab counts as four columns). */
export interface HtmlIssue {
  kind: string;
  /** The element, mark or attribute's name; empty for a comment. */
  name: string;
  line: number;
  column: number;
  /** The top-level block it ended up in (0-based). */
  block: number;
}

/** What `fromHtml` returns: the document, and what the HTML had that the schema can't express. */
export interface HtmlResult {
  doc: RichText;
  /** One entry per kind of construct kept as text or dropped, sorted. */
  unsupported: string[];
  /** Each of them with its place in the source (at most `HTML_MAX_ISSUES`). */
  issues: HtmlIssue[];
}

/** The rich-text nodes and marks a field allows: an omitted list allows every one. */
export interface HtmlAllow {
  nodes?: readonly string[];
  marks?: readonly string[];
}

/** Options for `fromHtml`. */
export interface FromHtmlOptions {
  /** The most nodes the document may have (`HTML_MAX_NODES` by default); more throws `HtmlTooLargeError`. */
  maxNodes?: number;
  /** What the field allows; what it doesn't is unwrapped or dropped and reported. */
  allow?: HtmlAllow;
}

/** HTML that would convert to a document with more nodes than its limit, or larger than `HTML_MAX_OUTPUT` allows. */
export class HtmlTooLargeError extends RangeError {
  /** Whether the node limit was passed (rather than the output budget). */
  readonly tooManyNodes: boolean;
  constructor(message: string, tooManyNodes = false) {
    super(message);
    this.name = "HtmlTooLargeError";
    this.tooManyNodes = tooManyNodes;
  }
}

/** The longest `$html` value the server takes, in UTF-16 code units (06). */
export const HTML_MAX_LENGTH = 200_000;
/** The most a document may cost (a node 16, a text node its text, a mark 16 plus a link's href and title). */
export const HTML_MAX_OUTPUT = 4_000_000;
/** The most nodes a converted document may have by default (`HTML_MAX_NODES`, 06). */
export const HTML_MAX_NODES = 50_000;
/** The most issues reported with a place. */
export const HTML_MAX_ISSUES = 100;

const MAX_DOM_DEPTH = 64;

function isSpace(ch: string): boolean {
  return ch === " " || ch === "\t" || ch === "\n" || ch === "\r" || ch === "\f";
}

type JObj = { [key: string]: unknown };

interface DomBase {
  line: number;
  column: number;
}
interface DomText extends DomBase {
  kind: "text";
  text: string;
}
interface DomElement extends DomBase {
  kind: "element";
  tag: string;
  attrs: [string, string][];
  children: DomNode[];
}
interface DomOpaque extends DomBase {
  kind: "opaque";
  opaqueKind: string;
  name: string;
}
type DomNode = DomText | DomElement | DomOpaque;

const VOID_TAGS = new Set([
  "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
]);

const RAW_SKIP_TAGS = new Set([
  "script", "style", "title", "textarea", "xmp", "iframe", "noembed", "noframes", "noscript", "template",
  "svg", "math", "canvas", "audio", "video", "object", "head", "select",
]);

const BLOCK_TAGS = new Set([
  "p", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li", "blockquote", "pre", "hr", "table", "thead", "tbody",
  "tfoot", "tr", "td", "th", "caption", "colgroup", "div", "section", "article", "main", "header", "footer", "nav",
  "aside", "figure", "figcaption", "address", "details", "summary", "dialog", "center", "dir", "menu", "dl", "dt",
  "dd", "form", "fieldset", "legend", "hgroup", "html", "body", "col",
]);

const CLOSES_PARAGRAPH = new Set([
  "address", "article", "aside", "blockquote", "details", "dialog", "dir", "div", "dl", "fieldset", "figcaption",
  "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "main", "menu", "nav",
  "ol", "p", "pre", "section", "table", "ul",
]);

const MARK_ORDER = ["link", "bold", "italic", "underline", "strike", "code", "subscript", "superscript"] as const;

function markIndex(type: string): number {
  const i = MARK_ORDER.indexOf(type as (typeof MARK_ORDER)[number]);
  return i < 0 ? MARK_ORDER.length : i;
}

interface Mark {
  type: string;
  href?: string;
  title?: string;
}

function sameMark(a: Mark, b: Mark): boolean {
  return a.type === b.type && a.href === b.href && a.title === b.title;
}

function sameMarks(a: readonly Mark[], b: readonly Mark[]): boolean {
  if (a.length !== b.length) return false;
  for (let i = 0; i < a.length; i++) if (!sameMark(a[i]!, b[i]!)) return false;
  return true;
}

function isTagNameStart(ch: string): boolean {
  return (ch >= "a" && ch <= "z") || (ch >= "A" && ch <= "Z");
}
function isTagNameChar(ch: string): boolean {
  return isTagNameStart(ch) || (ch >= "0" && ch <= "9") || ch === "-" || ch === ":" || ch === "_";
}

const NAMED_ENTITIES: Record<string, string> = {
  amp: "&", AMP: "&", lt: "<", LT: "<", gt: ">", GT: ">", quot: "\"", QUOT: "\"",
  apos: "'", nbsp: "\u00a0", ensp: "\u2002", emsp: "\u2003", thinsp: "\u2009",
  ndash: "\u2013", mdash: "\u2014", hellip: "\u2026", lsquo: "\u2018", rsquo: "\u2019",
  sbquo: "\u201a", ldquo: "\u201c", rdquo: "\u201d", bdquo: "\u201e", middot: "\u00b7",
  bull: "\u2022", copy: "\u00a9", reg: "\u00ae", trade: "\u2122", deg: "\u00b0",
  plusmn: "\u00b1", times: "\u00d7", divide: "\u00f7", frac12: "\u00bd", frac14: "\u00bc",
  frac34: "\u00be", sup1: "\u00b9", sup2: "\u00b2", sup3: "\u00b3", micro: "\u00b5",
  pound: "\u00a3", euro: "\u20ac", yen: "\u00a5", cent: "\u00a2", sect: "\u00a7",
  para: "\u00b6", laquo: "\u00ab", raquo: "\u00bb", lsaquo: "\u2039", rsaquo: "\u203a",
  iexcl: "\u00a1", iquest: "\u00bf", shy: "\u00ad", zwnj: "\u200c", zwj: "\u200d",
  lrm: "\u200e", rlm: "\u200f", larr: "\u2190", uarr: "\u2191", rarr: "\u2192", darr: "\u2193",
  harr: "\u2194", crarr: "\u21b5", le: "\u2264", ge: "\u2265", ne: "\u2260", asymp: "\u2248",
  equiv: "\u2261", infin: "\u221e", minus: "\u2212", lowast: "\u2217", radic: "\u221a",
  sum: "\u2211", prod: "\u220f", part: "\u2202", nabla: "\u2207", empty: "\u2205",
  isin: "\u2208", notin: "\u2209", cap: "\u2229", cup: "\u222a", int: "\u222b",
  there4: "\u2234", sim: "\u223c", cong: "\u2245", sub: "\u2282", sup: "\u2283",
  nsub: "\u2284", sube: "\u2286", supe: "\u2287", oplus: "\u2295", otimes: "\u2297",
  perp: "\u22a5", sdot: "\u22c5", alpha: "\u03b1", beta: "\u03b2", gamma: "\u03b3",
  delta: "\u03b4", epsilon: "\u03b5", zeta: "\u03b6", eta: "\u03b7", theta: "\u03b8",
  iota: "\u03b9", kappa: "\u03ba", lambda: "\u03bb", mu: "\u03bc", nu: "\u03bd",
  xi: "\u03be", omicron: "\u03bf", pi: "\u03c0", rho: "\u03c1", sigma: "\u03c3",
  sigmaf: "\u03c2", tau: "\u03c4", upsilon: "\u03c5", phi: "\u03c6", chi: "\u03c7",
  psi: "\u03c8", omega: "\u03c9", Alpha: "\u0391", Beta: "\u0392", Gamma: "\u0393",
  Delta: "\u0394", Epsilon: "\u0395", Zeta: "\u0396", Eta: "\u0397", Theta: "\u0398",
  Iota: "\u0399", Kappa: "\u039a", Lambda: "\u039b", Mu: "\u039c", Nu: "\u039d",
  Xi: "\u039e", Omicron: "\u039f", Pi: "\u03a0", Rho: "\u03a1", Sigma: "\u03a3",
  Tau: "\u03a4", Upsilon: "\u03a5", Phi: "\u03a6", Chi: "\u03a7", Psi: "\u03a8",
  Omega: "\u03a9", acirc: "\u00e2", aacute: "\u00e1", agrave: "\u00e0", auml: "\u00e4",
  aring: "\u00e5", atilde: "\u00e3", aelig: "\u00e6", ccedil: "\u00e7", eacute: "\u00e9",
  egrave: "\u00e8", ecirc: "\u00ea", euml: "\u00eb", iacute: "\u00ed", igrave: "\u00ec",
  icirc: "\u00ee", iuml: "\u00ef", ntilde: "\u00f1", oacute: "\u00f3", ograve: "\u00f2",
  ocirc: "\u00f4", ouml: "\u00f6", otilde: "\u00f5", oslash: "\u00f8", uacute: "\u00fa",
  ugrave: "\u00f9", ucirc: "\u00fb", uuml: "\u00fc", yacute: "\u00fd", yuml: "\u00ff",
  szlig: "\u00df", Acirc: "\u00c2", Aacute: "\u00c1", Agrave: "\u00c0", Auml: "\u00c4",
  Aring: "\u00c5", Atilde: "\u00c3", AElig: "\u00c6", Ccedil: "\u00c7", Eacute: "\u00c9",
  Egrave: "\u00c8", Ecirc: "\u00ca", Euml: "\u00cb", Iacute: "\u00cd", Igrave: "\u00cc",
  Icirc: "\u00ce", Iuml: "\u00cf", Ntilde: "\u00d1", Oacute: "\u00d3", Ograve: "\u00d2",
  Ocirc: "\u00d4", Ouml: "\u00d6", Otilde: "\u00d5", Oslash: "\u00d8", Uacute: "\u00da",
  Ugrave: "\u00d9", Ucirc: "\u00db", Uuml: "\u00dc", Yacute: "\u00dd",
};

function isAsciiLetterOrDigit(ch: string): boolean {
  return (ch >= "a" && ch <= "z") || (ch >= "A" && ch <= "Z") || (ch >= "0" && ch <= "9");
}

/** Decodes one entity starting at an `&`; null when unknown or incomplete. */
function decodeEntity(text: string, at: number): { text: string; consumed: number } | null {
  let i = at + 1;
  if (i >= text.length) return null;
  if (text[i] === "#") {
    i++;
    let hex = false;
    if (i < text.length && (text[i] === "x" || text[i] === "X")) {
      hex = true;
      i++;
    }
    let digits = 0;
    let value = 0;
    while (i < text.length && digits < 8) {
      const ch = text[i]!;
      let d = -1;
      if (hex) {
        if (ch >= "0" && ch <= "9") d = ch.charCodeAt(0) - 48;
        else if (ch >= "a" && ch <= "f") d = ch.charCodeAt(0) - 87;
        else if (ch >= "A" && ch <= "F") d = ch.charCodeAt(0) - 55;
      } else if (ch >= "0" && ch <= "9") {
        d = ch.charCodeAt(0) - 48;
      }
      if (d < 0) break;
      if (value <= 0x10ffff) value = value * (hex ? 16 : 10) + d;
      digits++;
      i++;
    }
    if (digits === 0 || i >= text.length || text[i] !== ";") return null;
    i++;
    let out: string;
    if (value === 0 || value > 0x10ffff || (value >= 0xd800 && value <= 0xdfff)) out = "\ufffd";
    else if (value === 13 || value === 10 || value === 12 || value === 9) out = "";
    else out = String.fromCodePoint(value);
    return { text: out, consumed: i - at };
  }
  const from = i;
  while (i < text.length && isAsciiLetterOrDigit(text[i]!) && i - from < 32) i++;
  if (i === from || i >= text.length || text[i] !== ";") return null;
  const name = text.slice(from, i);
  const named = Object.hasOwn(NAMED_ENTITIES, name) ? NAMED_ENTITIES[name] : undefined;
  if (named === undefined) return null;
  return { text: named, consumed: i + 1 - at };
}

function decodeEntities(raw: string): string {
  if (!raw.includes("&")) return raw.includes("\0") ? raw.split("\0").join("\ufffd") : raw;
  let out = "";
  for (let i = 0; i < raw.length;) {
    if (raw[i] === "&") {
      const decoded = decodeEntity(raw, i);
      if (decoded !== null) {
        out += decoded.text;
        i += decoded.consumed;
        continue;
      }
    }
    out += raw[i] === "\0" ? "\ufffd" : raw[i]!;
    i++;
  }
  return out;
}

function findRawClose(input: string, from: number, tag: string): number {
  let i = from;
  while (i < input.length) {
    const slash = input.indexOf("</", i);
    if (slash < 0) return -1;
    const nameStart = slash + 2;
    if (nameStart + tag.length <= input.length && input.slice(nameStart, nameStart + tag.length).toLowerCase() === tag) {
      const after = nameStart + tag.length;
      if (after >= input.length || input[after] === ">" || input[after] === "/" || isSpace(input[after]!)) return slash;
    }
    i = slash + 2;
  }
  return -1;
}

function wholeNumber(text: string, min: number, max: number): number | null {
  const trimmed = text.trim();
  if (trimmed.length === 0 || trimmed.length > 10) return null;
  for (let i = 0; i < trimmed.length; i++) {
    const ch = trimmed[i]!;
    if (ch < "0" || ch > "9") return null;
  }
  const value = Number.parseInt(trimmed, 10);
  return value >= min && value <= max ? value : null;
}

function allSpace(text: string): boolean {
  for (let i = 0; i < text.length; i++) if (!isSpace(text[i]!)) return false;
  return true;
}

class Flow {
  items: JObj[] = [];
  text: string[] | null = null;
  marks: Mark[] = [];
  hasText = false;
  pendingSpace = false;
  pendingMarks: Mark[] = [];
  hasContent = false;
}

class Parser {
  readonly unsupported = new Set<string>();
  readonly issues: HtmlIssue[] = [];
  private spent = 0;
  private nodes = 1;
  private topBlock = 0;

  constructor(
    private readonly maxNodes: number,
    private readonly allow?: HtmlAllow,
  ) {}

  private allowsNode(type: string): boolean {
    return this.allow === undefined || this.allow.nodes === undefined || this.allow.nodes.includes(type);
  }

  private allowsMark(type: string): boolean {
    return this.allow === undefined || this.allow.marks === undefined || this.allow.marks.includes(type);
  }

  report(kind: string, name: string, line: number, column: number): void {
    this.unsupported.add(kind);
    if (this.issues.length < HTML_MAX_ISSUES) this.issues.push({ kind, name, line, column, block: this.topBlock });
  }

  private spend(units: number): void {
    this.spent += units;
    if (this.spent > HTML_MAX_OUTPUT) {
      throw new HtmlTooLargeError(`The HTML converts to a document larger than rich text allows (${HTML_MAX_OUTPUT.toLocaleString("en-US")} units: 16 a node, a text node its text, 16 a mark plus a link's target).`);
    }
  }

  private count(nodes: number): void {
    this.nodes += nodes;
    if (this.nodes > this.maxNodes) {
      throw new HtmlTooLargeError(`The HTML converts to a document of more than ${this.maxNodes.toLocaleString("en-US")} nodes, the most it may have here.`, true);
    }
  }

  private newNode(type: string): JObj {
    this.count(1);
    this.spend(16);
    return { type };
  }

  parse(input: string): DomElement {
    let pos = 0;
    let line = 1;
    let column = 1;
    const length = input.length;
    const root: DomElement = { kind: "element", tag: "#root", attrs: [], children: [], line: 1, column: 1 };
    const stack: DomElement[] = [root];

    const advanceTo = (target: number): void => {
      const stop = Math.min(target, length);
      while (pos < stop) {
        const ch = input[pos++]!;
        if (ch === "\n") {
          line++;
          column = 1;
        } else if (ch === "\t") {
          column += 4;
        } else {
          column++;
        }
      }
    };
    const current = (): DomElement => stack[stack.length - 1]!;
    const addNode = (node: DomNode): void => {
      if (node.kind === "text" && node.text.length === 0) return;
      current().children.push(node);
    };

    const closeNearest = (targets: readonly string[], boundaries: readonly string[]): void => {
      for (let i = stack.length - 1; i >= 1; i--) {
        const open = stack[i]!.tag;
        if (boundaries.includes(open)) return;
        if (targets.includes(open)) {
          stack.length = i;
          return;
        }
      }
    };
    const closeForOpen = (tag: string): void => {
      if (CLOSES_PARAGRAPH.has(tag)) closeNearest(["p"], ["table", "td", "th", "blockquote", "li"]);
      if (tag === "li") closeNearest(["li"], ["ul", "ol", "table", "td", "th"]);
      if (tag === "dt" || tag === "dd") closeNearest(["dt", "dd"], ["dl", "table", "td", "th"]);
      if (tag === "tr") closeNearest(["tr"], ["table", "thead", "tbody", "tfoot"]);
      if (tag === "td" || tag === "th") closeNearest(["td", "th"], ["tr", "table"]);
      if (tag === "thead" || tag === "tbody" || tag === "tfoot") closeNearest(["thead", "tbody", "tfoot"], ["table"]);
      if (tag === "option" || tag === "optgroup") closeNearest(["option"], ["select", "datalist"]);
    };
    const closeTag = (tag: string): void => {
      for (let i = stack.length - 1; i >= 1; i--) {
        if (stack[i]!.tag === tag) {
          stack.length = i;
          return;
        }
      }
    };

    while (pos < length) {
      const lt = input.indexOf("<", pos);
      if (lt < 0) {
        addNode({ kind: "text", text: decodeEntities(input.slice(pos)), line, column });
        advanceTo(length);
        break;
      }
      if (lt > pos) {
        addNode({ kind: "text", text: decodeEntities(input.slice(pos, lt)), line, column });
        advanceTo(lt);
      }
      const startLine = line;
      const startColumn = column;
      const startPos = pos;
      if (pos + 1 >= length) {
        addNode({ kind: "text", text: "<", line: startLine, column: startColumn });
        advanceTo(pos + 1);
        break;
      }
      const next = input[pos + 1]!;
      if (next === "!") {
        if (input.startsWith("<!--", pos)) {
          const end = input.indexOf("-->", pos + 4);
          const stop = end < 0 ? length : end + 3;
          addNode({ kind: "opaque", opaqueKind: "comment", name: "", line: startLine, column: startColumn });
          advanceTo(stop);
          continue;
        }
        if (input.startsWith("<![CDATA[", pos)) {
          const end = input.indexOf("]]>", pos + 9);
          advanceTo(end < 0 ? length : end + 3);
          continue;
        }
        const close = input.indexOf(">", pos + 2);
        advanceTo(close < 0 ? length : close + 1);
        continue;
      }
      if (next === "?") {
        const close = input.indexOf(">", pos + 2);
        advanceTo(close < 0 ? length : close + 1);
        continue;
      }
      if (next === "/") {
        advanceTo(pos + 2);
        while (pos < length && isSpace(input[pos]!)) advanceTo(pos + 1);
        const from = pos;
        while (pos < length && isTagNameChar(input[pos]!)) advanceTo(pos + 1);
        const tag = input.slice(from, pos).toLowerCase();
        const close = input.indexOf(">", pos);
        advanceTo(close < 0 ? length : close + 1);
        if (tag.length > 0) closeTag(tag);
        continue;
      }
      if (!isTagNameStart(next)) {
        addNode({ kind: "text", text: "<", line: startLine, column: startColumn });
        advanceTo(pos + 1);
        continue;
      }

      // Open tag.
      advanceTo(pos + 1);
      const nameFrom = pos;
      while (pos < length && isTagNameChar(input[pos]!)) advanceTo(pos + 1);
      const tagName = input.slice(nameFrom, pos).toLowerCase();
      const attrs: [string, string][] = [];
      let selfClosing = false;
      let closed = false;
      while (pos < length) {
        while (pos < length && isSpace(input[pos]!)) advanceTo(pos + 1);
        if (pos >= length) break;
        const ch = input[pos]!;
        if (ch === ">") {
          advanceTo(pos + 1);
          closed = true;
          break;
        }
        if (ch === "/") {
          if (pos + 1 < length && input[pos + 1] === ">") {
            advanceTo(pos + 2);
            selfClosing = true;
            closed = true;
            break;
          }
          advanceTo(pos + 1);
          continue;
        }
        const attrFrom = pos;
        while (pos < length) {
          const c = input[pos]!;
          if (isSpace(c) || c === "=" || c === ">" || c === "/") break;
          advanceTo(pos + 1);
        }
        const attrName = input.slice(attrFrom, pos).toLowerCase();
        if (attrName.length === 0) {
          advanceTo(pos + 1);
          continue;
        }
        while (pos < length && isSpace(input[pos]!)) advanceTo(pos + 1);
        let attrValue = "";
        if (pos < length && input[pos] === "=") {
          advanceTo(pos + 1);
          while (pos < length && isSpace(input[pos]!)) advanceTo(pos + 1);
          if (pos < length && (input[pos] === "\"" || input[pos] === "'")) {
            const quote = input[pos]!;
            advanceTo(pos + 1);
            const valueFrom = pos;
            while (pos < length && input[pos] !== quote) advanceTo(pos + 1);
            attrValue = decodeEntities(input.slice(valueFrom, pos));
            if (pos < length) advanceTo(pos + 1);
          } else {
            const valueFrom = pos;
            while (pos < length) {
              const c = input[pos]!;
              if (isSpace(c) || c === ">") break;
              advanceTo(pos + 1);
            }
            attrValue = decodeEntities(input.slice(valueFrom, pos));
          }
        }
        if (!attrs.some((a) => a[0] === attrName)) attrs.push([attrName, attrValue]);
      }
      if (!closed) {
        addNode({ kind: "text", text: decodeEntities(input.slice(startPos)), line: startLine, column: startColumn });
        advanceTo(length);
        break;
      }
      if (tagName === "plaintext") {
        addNode({ kind: "opaque", opaqueKind: "element", name: tagName, line: startLine, column: startColumn });
        advanceTo(length);
        break;
      }
      if (RAW_SKIP_TAGS.has(tagName)) {
        const close = findRawClose(input, pos, tagName);
        if (close < 0) advanceTo(length);
        else {
          const gt = input.indexOf(">", close);
          advanceTo(gt < 0 ? length : gt + 1);
        }
        const kind = tagName === "script" || tagName === "style" ? tagName : "element";
        addNode({ kind: "opaque", opaqueKind: kind, name: tagName, line: startLine, column: startColumn });
        continue;
      }
      closeForOpen(tagName);
      if (!VOID_TAGS.has(tagName) && stack.length - 1 >= MAX_DOM_DEPTH) {
        addNode({ kind: "opaque", opaqueKind: "nesting", name: tagName, line: startLine, column: startColumn });
        continue;
      }
      const element: DomElement = { kind: "element", tag: tagName, attrs, children: [], line: startLine, column: startColumn };
      current().children.push(element);
      if (!VOID_TAGS.has(tagName) && !selfClosing) stack.push(element);
    }
    return root;
  }

  convert(root: DomElement): JObj {
    const blocks: JObj[] = [];
    const flow = new Flow();
    this.emitChildren(root.children, 2, [], blocks, true, flow);
    this.flushFlow(flow, blocks);
    return { type: "doc", attrs: { schemaVersion: RICH_TEXT_SCHEMA_VERSION }, content: blocks };
  }

  private markJson(mark: Mark): JObj {
    const node: JObj = { type: mark.type };
    if (mark.type === "link") {
      const attrs: JObj = { kind: "external", href: mark.href ?? "" };
      if (mark.title !== undefined && mark.title.length > 0) attrs["title"] = mark.title;
      node["attrs"] = attrs;
    }
    return node;
  }

  private emitFlow(children: DomNode[], depth: number, marks: Mark[], blocks: JObj[]): void {
    const flow = new Flow();
    this.emitChildren(children, depth, marks, blocks, false, flow);
    this.flushFlow(flow, blocks);
  }

  private emitChildren(nodes: DomNode[], depth: number, marks: Mark[], blocks: JObj[], top: boolean, flow: Flow): void {
    for (const node of nodes) {
      if (top) this.topBlock = blocks.length;
      if (node.kind === "text") {
        this.appendInlineText(flow, node.text, marks);
      } else if (node.kind === "opaque") {
        this.report(node.opaqueKind, node.name, node.line, node.column);
      } else if (BLOCK_TAGS.has(node.tag)) {
        this.flushFlow(flow, blocks);
        this.emitBlock(node, depth, marks, blocks);
      } else {
        this.processInlineElement(node, marks, flow);
      }
    }
  }

  private processInlineNodes(nodes: DomNode[], marks: Mark[], flow: Flow): void {
    for (const node of nodes) {
      if (node.kind === "text") {
        this.appendInlineText(flow, node.text, marks);
      } else if (node.kind === "opaque") {
        this.report(node.opaqueKind, node.name, node.line, node.column);
      } else if (BLOCK_TAGS.has(node.tag)) {
        this.processInlineNodes(node.children, marks, flow);
      } else {
        this.processInlineElement(node, marks, flow);
      }
    }
  }

  private attr(element: DomElement, name: string): string | null {
    for (const [key, value] of element.attrs) if (key === name) return value;
    return null;
  }

  private checkAttributes(element: DomElement): void {
    for (const [name] of element.attrs) {
      if (name.length > 2 && name.startsWith("on")) {
        this.report("attribute", name, element.line, element.column);
      } else if (name === "style") {
        this.report("attribute", name, element.line, element.column);
      } else if (name === "target" && element.tag === "a") {
        this.report("newTab", name, element.line, element.column);
      }
    }
  }

  private processInlineElement(element: DomElement, marks: Mark[], flow: Flow): void {
    this.checkAttributes(element);
    const tag = element.tag;
    if (tag === "br") {
      this.addBreak(flow, marks, element);
      return;
    }
    if (tag === "img") {
      this.report("image", "img", element.line, element.column);
      return;
    }
    const markType =
      tag === "b" || tag === "strong" ? "bold"
      : tag === "i" || tag === "em" ? "italic"
      : tag === "u" ? "underline"
      : tag === "s" || tag === "strike" || tag === "del" ? "strike"
      : tag === "sub" ? "subscript"
      : tag === "sup" ? "superscript"
      : tag === "code" || tag === "kbd" || tag === "samp" ? "code"
      : null;
    if (markType !== null) {
      this.enterMark(element, marks, markType, flow);
      return;
    }
    if (tag === "a") {
      this.enterLink(element, marks, flow);
      return;
    }
    this.report("element", tag, element.line, element.column);
    this.processInlineNodes(element.children, marks, flow);
  }

  private enterMark(element: DomElement, marks: Mark[], type: string, flow: Flow): void {
    if (!this.allowsMark(type)) {
      this.report("disallowed", type, element.line, element.column);
      this.processInlineNodes(element.children, marks, flow);
      return;
    }
    if (marks.some((m) => m.type === type)) {
      this.processInlineNodes(element.children, marks, flow);
      return;
    }
    const next = [...marks.map((m) => ({ ...m })), { type }];
    next.sort((a, b) => markIndex(a.type) - markIndex(b.type));
    this.processInlineNodes(element.children, next, flow);
  }

  private enterLink(element: DomElement, marks: Mark[], flow: Flow): void {
    if (!this.allowsMark("link")) {
      this.report("disallowed", "link", element.line, element.column);
      this.processInlineNodes(element.children, marks, flow);
      return;
    }
    if (marks.some((m) => m.type === "link")) {
      this.processInlineNodes(element.children, marks, flow);
      return;
    }
    const raw = this.attr(element, "href");
    const href = raw === null ? "" : raw.trim();
    if (href.length === 0 || !isSafeHref(href)) {
      this.report("unsafeLink", "a", element.line, element.column);
      this.processInlineNodes(element.children, marks, flow);
      return;
    }
    let title = this.attr(element, "title");
    if (title === "") title = null;
    const next = [...marks.map((m) => ({ ...m })), { type: "link", href, ...(title === null ? {} : { title }) }];
    next.sort((a, b) => markIndex(a.type) - markIndex(b.type));
    this.processInlineNodes(element.children, next, flow);
  }

  private addBreak(flow: Flow, marks: Mark[], element: DomElement): void {
    if (!this.allowsNode("hardBreak")) {
      this.report("disallowed", "hardBreak", element.line, element.column);
      if (flow.hasContent && !flow.pendingSpace) {
        flow.pendingSpace = true;
        flow.pendingMarks = marks;
      }
      return;
    }
    this.flushText(flow);
    flow.pendingSpace = false;
    flow.pendingMarks = [];
    this.count(1);
    this.spend(16);
    flow.items.push({ type: "hardBreak" });
    flow.hasContent = true;
  }

  private appendText(flow: Flow, value: string, marks: readonly Mark[]): void {
    if (value.length === 0) return;
    if (flow.hasText && sameMarks(flow.marks, marks)) {
      this.spend(value.length);
      flow.text!.push(value);
      flow.hasContent = true;
      return;
    }
    this.flushText(flow);
    this.count(1);
    let markCost = 0;
    for (const mark of marks) {
      markCost += 16;
      if (mark.type === "link") {
        markCost += mark.href?.length ?? 0;
        markCost += mark.title?.length ?? 0;
      }
    }
    this.spend(markCost + value.length);
    flow.marks = marks.map((m) => ({ ...m }));
    flow.text = [value];
    flow.hasText = true;
    flow.hasContent = true;
  }

  private appendInlineText(flow: Flow, text: string, marks: readonly Mark[]): void {
    if (text.length === 0) return;
    let chunk = "";
    const flushChunk = (): void => {
      if (chunk.length > 0) {
        this.appendText(flow, chunk, marks);
        chunk = "";
      }
    };
    for (let i = 0; i < text.length; i++) {
      const ch = text[i]!;
      if (isSpace(ch)) {
        flushChunk();
        if (flow.hasContent && !flow.pendingSpace) {
          flow.pendingSpace = true;
          flow.pendingMarks = marks.map((m) => ({ ...m }));
        }
      } else {
        if (flow.pendingSpace) {
          const marksOfSpace = flow.pendingMarks;
          flow.pendingSpace = false;
          flow.pendingMarks = [];
          this.appendText(flow, " ", marksOfSpace);
        }
        chunk += ch;
      }
    }
    flushChunk();
  }

  private flushText(flow: Flow): void {
    if (!flow.hasText) return;
    const node: JObj = { type: "text", text: flow.text!.join("") };
    if (flow.marks.length > 0) node["marks"] = flow.marks.map((m) => this.markJson(m));
    flow.items.push(node);
    flow.text = null;
    flow.marks = [];
    flow.hasText = false;
  }

  private flushFlow(flow: Flow, blocks: JObj[]): void {
    flow.pendingSpace = false;
    flow.pendingMarks = [];
    this.flushText(flow);
    if (flow.items.length === 0) return;
    const paragraph = this.newNode("paragraph");
    paragraph["content"] = flow.items;
    blocks.push(paragraph);
    flow.items = [];
    flow.hasContent = false;
  }

  private textNode(text: string, marks: readonly Mark[]): JObj {
    this.count(1);
    let cost = 16;
    for (const mark of marks) {
      cost += 16;
      if (mark.type === "link") {
        cost += mark.href?.length ?? 0;
        cost += mark.title?.length ?? 0;
      }
    }
    this.spend(cost + text.length);
    const node: JObj = { type: "text", text };
    if (marks.length > 0) node["marks"] = marks.map((m) => this.markJson(m));
    return node;
  }

  private emitBlock(element: DomElement, depth: number, marks: Mark[], blocks: JObj[]): void {
    this.checkAttributes(element);
    const tag = element.tag;
    if (tag === "p") {
      this.emitParagraph(element, marks, blocks);
      return;
    }
    if (tag.length === 2 && tag[0] === "h" && tag >= "h1" && tag <= "h6") {
      this.emitHeading(element, depth, marks, blocks, Number(tag[1]));
      return;
    }
    if (tag === "pre") {
      this.emitCodeBlock(element, depth, marks, blocks);
      return;
    }
    if (tag === "blockquote") {
      if (this.allowsNode("blockquote") && depth <= 19 - 1) {
        const node = this.newNode("blockquote");
        const content: JObj[] = [];
        if (!this.convertContainer(element.children, depth + 1, marks, content)) content.push(this.newNode("paragraph"));
        node["content"] = content;
        blocks.push(node);
      } else {
        if (!this.allowsNode("blockquote")) this.report("disallowed", "blockquote", element.line, element.column);
        else this.report("nesting", tag, element.line, element.column);
        this.emitFlow(element.children, depth, marks, blocks);
      }
      return;
    }
    if (tag === "ul") {
      this.emitList(element, depth, marks, blocks, true);
      return;
    }
    if (tag === "ol") {
      this.emitList(element, depth, marks, blocks, false);
      return;
    }
    if (tag === "table") {
      this.emitTable(element, depth, marks, blocks);
      return;
    }
    if (tag === "hr") {
      if (this.allowsNode("horizontalRule")) blocks.push(this.newNode("horizontalRule"));
      else this.report("disallowed", "horizontalRule", element.line, element.column);
      return;
    }
    if (tag === "html" || tag === "body") {
      this.emitFlow(element.children, depth, marks, blocks);
      return;
    }
    this.report("element", tag, element.line, element.column);
    this.emitFlow(element.children, depth, marks, blocks);
  }

  private convertContainer(children: DomNode[], depth: number, marks: Mark[], blocks: JObj[]): boolean {
    const flow = new Flow();
    this.emitChildren(children, depth, marks, blocks, false, flow);
    this.flushFlow(flow, blocks);
    return blocks.length > 0;
  }

  private emitParagraph(element: DomElement, marks: Mark[], blocks: JObj[]): void {
    const node = this.newNode("paragraph");
    const flow = new Flow();
    this.processInlineNodes(element.children, marks, flow);
    flow.pendingSpace = false;
    this.flushText(flow);
    if (flow.items.length > 0) node["content"] = flow.items;
    blocks.push(node);
  }

  private emitHeading(element: DomElement, depth: number, marks: Mark[], blocks: JObj[], level: number): void {
    if (this.allowsNode("heading") && depth <= 20 - 1) {
      const node = this.newNode("heading");
      const attrs: JObj = { level };
      const id = this.attr(element, "id");
      if (id !== null && id.length > 0) attrs["id"] = id;
      node["attrs"] = attrs;
      const flow = new Flow();
      this.processInlineNodes(element.children, marks, flow);
      flow.pendingSpace = false;
      this.flushText(flow);
      if (flow.items.length > 0) node["content"] = flow.items;
      blocks.push(node);
    } else {
      if (!this.allowsNode("heading")) this.report("disallowed", "heading", element.line, element.column);
      else this.report("nesting", element.tag, element.line, element.column);
      this.emitParagraph(element, marks, blocks);
    }
  }

  private languageOf(pre: DomElement): string | null {
    let candidate: DomElement | null = null;
    for (const child of pre.children) {
      if (child.kind === "element") {
        if (child.tag === "code") candidate = child;
        break;
      }
    }
    candidate ??= pre;
    const cls = this.attr(candidate, "class");
    if (cls === null || cls.length === 0) return null;
    let i = 0;
    while (i < cls.length) {
      while (i < cls.length && isSpace(cls[i]!)) i++;
      const from = i;
      while (i < cls.length && !isSpace(cls[i]!)) i++;
      const token = cls.slice(from, i);
      if (token.startsWith("language-") && token.length > "language-".length) return token.slice("language-".length);
    }
    return null;
  }

  private preText(element: DomElement): string {
    let out = "";
    const codeWrapper = element.children.find((c): c is DomElement => c.kind === "element" && c.tag === "code") ?? null;
    const collect = (node: DomNode, wrapper: boolean): void => {
      if (node.kind === "text") out += node.text;
      else if (node.kind === "opaque") this.report(node.opaqueKind, node.name, node.line, node.column);
      else if (node.tag === "br") out += "\n";
      else {
        if (!wrapper) this.report("element", node.tag, node.line, node.column);
        for (const child of node.children) collect(child, false);
      }
    };
    for (const child of element.children) collect(child, child === codeWrapper);
    return out;
  }

  private emitCodeBlock(element: DomElement, depth: number, marks: Mark[], blocks: JObj[]): void {
    const language = this.languageOf(element);
    let text = this.preText(element);
    if (text.startsWith("\n")) text = text.slice(1);
    if (this.allowsNode("codeBlock") && depth <= 20 - 1) {
      const node = this.newNode("codeBlock");
      if (language !== null && language.length > 0) node["attrs"] = { language };
      if (text.length > 0) node["content"] = [this.textNode(text, [])];
      blocks.push(node);
    } else {
      if (!this.allowsNode("codeBlock")) this.report("disallowed", "codeBlock", element.line, element.column);
      else this.report("nesting", element.tag, element.line, element.column);
      const flow = new Flow();
      const lines = text.split("\n");
      for (let i = 0; i < lines.length; i++) {
        if (i > 0) {
          if (this.allowsNode("hardBreak")) {
            this.count(1);
            this.spend(16);
            this.flushText(flow);
            flow.pendingSpace = false;
            flow.pendingMarks = [];
            flow.items.push({ type: "hardBreak" });
            flow.hasContent = true;
          } else if (flow.hasContent && !flow.pendingSpace) {
            flow.pendingSpace = true;
            flow.pendingMarks = marks.map((m) => ({ ...m }));
          }
        }
        this.appendInlineText(flow, lines[i]!, marks);
      }
      const paragraph = this.newNode("paragraph");
      flow.pendingSpace = false;
      this.flushText(flow);
      if (flow.items.length > 0) paragraph["content"] = flow.items;
      blocks.push(paragraph);
    }
  }

  private emitList(element: DomElement, depth: number, marks: Mark[], blocks: JObj[], bullet: boolean): void {
    const type = bullet ? "bulletList" : "orderedList";
    if (this.allowsNode(type) && depth <= 20 - 3) {
      const node = this.newNode(type);
      if (!bullet) {
        const startText = this.attr(element, "start");
        if (startText !== null) {
          const start = wholeNumber(startText, 0, 2147483647);
          if (start !== null && start !== 1) node["attrs"] = { start };
        }
      }
      const items: JObj[] = [];
      for (const child of element.children) {
        if (child.kind === "element" && child.tag === "li") {
          items.push(this.listItem(child, depth + 2, marks));
        } else if (child.kind === "text" && allSpace(child.text)) {
          // whitespace between items
        } else if (child.kind === "opaque") {
          this.report(child.opaqueKind, child.name, child.line, child.column);
        } else {
          const synthetic: JObj[] = [];
          const flow = new Flow();
          if (child.kind === "element") {
            if (BLOCK_TAGS.has(child.tag)) this.emitBlock(child, depth + 2, marks, synthetic);
            else this.processInlineElement(child, marks, flow);
          } else {
            this.appendInlineText(flow, child.text, marks);
          }
          this.flushFlow(flow, synthetic);
          for (const block of synthetic) {
            const item = this.newNode("listItem");
            item["content"] = [block];
            items.push(item);
          }
        }
      }
      if (items.length === 0) {
        this.report("element", element.tag, element.line, element.column);
        return;
      }
      node["content"] = items;
      blocks.push(node);
    } else {
      if (!this.allowsNode(type)) this.report("disallowed", type, element.line, element.column);
      else this.report("nesting", element.tag, element.line, element.column);
      for (const child of element.children) {
        if (child.kind === "element" && child.tag === "li") this.emitFlow(child.children, depth, marks, blocks);
        else this.emitFlow([child], depth, marks, blocks);
      }
    }
  }

  private listItem(li: DomElement, depth: number, marks: Mark[]): JObj {
    const item = this.newNode("listItem");
    const content: JObj[] = [];
    if (!this.convertContainer(li.children, depth, marks, content)) content.push(this.newNode("paragraph"));
    item["content"] = content;
    return item;
  }

  private tableRows(element: DomElement, report: boolean): DomElement[] {
    const rows: DomElement[] = [];
    for (const child of element.children) {
      if (child.kind !== "element") continue;
      if (child.tag === "tr") rows.push(child);
      else if (child.tag === "thead" || child.tag === "tbody" || child.tag === "tfoot") {
        for (const inner of child.children) {
          if (inner.kind === "element" && inner.tag === "tr") rows.push(inner);
          else if (report && inner.kind === "element") this.report("element", inner.tag, inner.line, inner.column);
        }
      } else if (report) {
        this.report("element", child.tag, child.line, child.column);
      }
    }
    return rows;
  }

  private emitTable(element: DomElement, depth: number, marks: Mark[], blocks: JObj[]): void {
    if (this.allowsNode("table") && depth <= 20 - 4) {
      const rows: JObj[] = [];
      for (const row of this.tableRows(element, true)) {
        const cells: JObj[] = [];
        for (const child of row.children) {
          if (child.kind === "element" && (child.tag === "th" || child.tag === "td")) {
            const node = this.newNode(child.tag === "th" ? "tableHeader" : "tableCell");
            const attrs: JObj = {};
            const colspanText = this.attr(child, "colspan");
            if (colspanText !== null) {
              const colspan = wholeNumber(colspanText, 1, 1000);
              if (colspan !== null && colspan !== 1) attrs["colspan"] = colspan;
            }
            const rowspanText = this.attr(child, "rowspan");
            if (rowspanText !== null) {
              const rowspan = wholeNumber(rowspanText, 1, 1000);
              if (rowspan !== null && rowspan !== 1) attrs["rowspan"] = rowspan;
            }
            if (Object.keys(attrs).length > 0) node["attrs"] = attrs;
            const content: JObj[] = [];
            if (!this.convertContainer(child.children, depth + 3, marks, content)) content.push(this.newNode("paragraph"));
            node["content"] = content;
            cells.push(node);
          } else if (child.kind === "text" && allSpace(child.text)) {
            // whitespace between cells
          } else if (child.kind === "element") {
            this.report("element", child.tag, child.line, child.column);
          }
        }
        if (cells.length > 0) {
          const tableRow = this.newNode("tableRow");
          tableRow["content"] = cells;
          rows.push(tableRow);
        }
      }
      if (rows.length === 0) {
        this.report("element", element.tag, element.line, element.column);
        return;
      }
      const table = this.newNode("table");
      table["content"] = rows;
      blocks.push(table);
    } else {
      if (!this.allowsNode("table")) this.report("disallowed", "table", element.line, element.column);
      else this.report("nesting", element.tag, element.line, element.column);
      for (const row of this.tableRows(element, false)) {
        for (const child of row.children) {
          if (child.kind === "element" && (child.tag === "th" || child.tag === "td")) {
            this.emitFlow(child.children, depth, marks, blocks);
          }
        }
      }
    }
  }
}

/**
 * Parses HTML into a rich-text document of at most `maxNodes` nodes (docs/spec/07-frontend.md#rich-text). A field's
 * `allow` unwraps or drops what it doesn't allow, like anything else rich text can't express, and reports it.
 *
 * Input can't drive the time or the size: the tokenizer reads its input once, the DOM is bounded in depth and in size by
 * the input, conversion stays within the validator's depth, and the document stops at its node limit or output budget.
 */
export function fromHtml(html: string, options: FromHtmlOptions = {}): HtmlResult {
  const parser = new Parser(options.maxNodes ?? HTML_MAX_NODES, options.allow);
  const input = html.replace(/\r\n?/g, "\n");
  const root = parser.parse(input);
  const doc = parser.convert(root);
  return {
    doc: doc as unknown as RichText,
    unsupported: [...parser.unsupported].sort(),
    issues: parser.issues,
  };
}
