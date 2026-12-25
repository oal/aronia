// Markdown in and out of the rich-text AST (docs/spec/07-frontend.md#rich-text, ADR 0007: "Markdown … supported as
// an input and output format only"). A GFM subset that maps onto the schema: ATX headings, paragraphs, hard breaks,
// bullet and ordered lists (nested), block quotes, fenced code with a language, thematic breaks, pipe tables, bold,
// italic, strike, inline code, links (with titles; `aronia:<id>` is an internal link), autolinks, and directives for
// components (`:::callout{#k1 tone=tip}` … `:::`). Raw HTML, images and the rest are kept as text and reported. The domain core has the same parser (Aronia.Content.Markdown),
// so `{ "$markdown": "…" }` input gives the same document on the server; tests/fixtures/richtext/markdown holds the
// cases both run. No dependencies.

import type {
  BlockNode,
  ComponentLike,
  ComponentNode,
  InlineNode,
  LinkMark,
  ListItemNode,
  Mark,
  RichText,
  TableCellNode,
  TableHeaderNode,
  TableRowNode,
  TextNode,
} from "./types.js";
import { RICH_TEXT_SCHEMA_VERSION } from "./types.js";
import { isSafeHref } from "./html.js";
import { isMarkdownSpace, SPACE_CLASS } from "./space.js";

export { isMarkdownSpace };

/** A construct the Markdown had that rich text can't express, and where (1-based; a tab counts as four columns), and the top-level block it ended up in. */
export interface MarkdownIssue {
  kind: string;
  line: number;
  column: number;
  block: number;
}

/**
 * A component from a Markdown directive (`:::callout{#tip1 tone=tip}` … `:::`): its key when the directive names one,
 * the fields its attributes set, and its body, a document a write puts into the component type's first rich-text field.
 */
export interface MarkdownComponentNode {
  type: "component";
  attrs: { key?: string; componentType: string; fields: Record<string, string | number | boolean>; body?: RichText };
}

/** A document `fromMarkdown` makes: rich text whose top level may hold components from directives. */
export interface MarkdownDocument {
  type: "doc";
  attrs: { schemaVersion: typeof RICH_TEXT_SCHEMA_VERSION };
  content: (BlockNode | MarkdownComponentNode)[];
}

/** What `fromMarkdown` returns: the document, and what the Markdown had that the schema can't express. */
export interface MarkdownResult {
  doc: MarkdownDocument;
  /** One entry per kind of construct that was kept as text or dropped: `directive`, `html`, `image`, `keyLink`, `nesting`, `tableAlignment`, `unsafeLink`. */
  unsupported: string[];
  /** Each of them with its place in the source (at most `MARKDOWN_MAX_ISSUES`). */
  issues: MarkdownIssue[];
}

/** Markdown that would convert to a document with more nodes than its limit, or larger than `MARKDOWN_MAX_OUTPUT` allows. */
export class MarkdownTooLargeError extends RangeError {
  constructor(message: string) {
    super(message);
    this.name = "MarkdownTooLargeError";
  }
}

/** The URL scheme of an internal link in Markdown: `[the guide](aronia:0195f3a2-…)`. */
export const INTERNAL_LINK_SCHEME = "aronia:";

/**
 * What starts an internal link that names its entry by a plan's key: `[routes](aronia:$routes)`. Only a conversion given
 * the keys (`fromMarkdown`'s `keys`, a plan's apply on the server) resolves one; anything else keeps its text and reports
 * `keyLink`. An anchor may follow the key (`aronia:$routes#intro`); a query belongs to the `aronia:<id>` form.
 */
export const KEY_LINK_PREFIX = "aronia:$";

/** The key of a key link (`aronia:$routes` or `aronia:$routes#intro` is `routes`; `aronia:$` is an empty key, which no key resolves), or null when `href` isn't one. */
export function keyOfLink(href: string): string | null {
  if (href.slice(0, KEY_LINK_PREFIX.length).toLowerCase() !== KEY_LINK_PREFIX) return null;
  const rest = href.slice(KEY_LINK_PREFIX.length);
  const hash = rest.indexOf("#");
  return hash < 0 ? rest : rest.slice(0, hash);
}

const INVALID_LINK_PART = Symbol("invalidLinkPart");

function isSafeLinkPart(text: string): boolean {
  if (text.includes("#")) return false;
  for (const ch of text) {
    const code = ch.codePointAt(0)!;
    if (/[()<>]/.test(ch) || /\s/u.test(ch) || code <= 0x1f || (code >= 0x7f && code <= 0x9f)) return false;
  }
  return true;
}

function normalizeLinkPart(raw: string | undefined, prefix: string): string | null | typeof INVALID_LINK_PART {
  if (raw === undefined) return null;
  let start = 0;
  while (start < raw.length && raw[start] === prefix) start++;
  const text = raw.slice(start);
  if (!isSafeLinkPart(text)) return INVALID_LINK_PART;
  return text.length === 0 ? null : text;
}

/** `aronia:<id>?<query>#<anchor>`: the id (lowercase), the query and the anchor, or null when it isn't one. */
function parseInternalId(href: string): { id: string; query: string | null; anchor: string | null } | null {
  if (href.slice(0, INTERNAL_LINK_SCHEME.length).toLowerCase() !== INTERNAL_LINK_SCHEME) return null;
  const rest = href.slice(INTERNAL_LINK_SCHEME.length);
  const hash = rest.indexOf("#");
  const beforeHash = hash < 0 ? rest : rest.slice(0, hash);
  const anchor = normalizeLinkPart(hash < 0 ? undefined : rest.slice(hash + 1), "#");
  if (anchor === INVALID_LINK_PART) return null;
  const question = beforeHash.indexOf("?");
  const base = question < 0 ? beforeHash : beforeHash.slice(0, question);
  const query = normalizeLinkPart(question < 0 ? undefined : beforeHash.slice(question + 1), "?");
  if (query === INVALID_LINK_PART || !UUID.test(base)) return null;
  return { id: base.toLowerCase(), query, anchor };
}

/** `aronia:$<key>#<anchor>`: the key and the anchor, or null when the href isn't a usable key link. */
function parseKeyLink(href: string): { key: string; anchor: string | null } | null {
  const key = keyOfLink(href);
  if (key === null) return null;
  const hash = href.indexOf("#", KEY_LINK_PREFIX.length);
  const anchor = normalizeLinkPart(hash < 0 ? undefined : href.slice(hash + 1), "#");
  if (anchor === INVALID_LINK_PART) return null;
  return { key, anchor };
}

/**
 * Whether a key can be a key link: no whitespace or control characters, and none of `#` (it starts an anchor), `<`, `>`,
 * `\`, brackets, parentheses, backticks or `|` (a table cell's end), so it is written bare and reads back as itself, in a table too.
 */
export function isLinkableKey(key: string): boolean {
  if (key.length === 0) return false;
  for (const ch of key) {
    if (isMarkdownSpace(ch) || ch < " " || (ch >= "\u007f" && ch <= "\u009f") || "#<>\\()[]`|".includes(ch)) return false;
  }
  return true;
}

/** The longest `$markdown` value the server takes, in UTF-16 code units (06). `fromMarkdown` itself doesn't limit it. */
export const MARKDOWN_MAX_LENGTH = 200_000;

/** How deep block quotes and list items nest; deeper markers stay text (`nesting`). */
export const MARKDOWN_MAX_NESTING = 6;

/** The most a document may cost (a node 16, a text node its text, a mark 16 plus a link's href and title). */
export const MARKDOWN_MAX_OUTPUT = 4_000_000;

/**
 * The most nodes a converted document may have, the document and a directive's body included: the server's rich-text
 * limit for a part (`Aronia:RichText:MaxNodes`, 06) unless the host sets another; a write converts against what is left
 * of its part's limit. `fromMarkdown`'s `maxNodes` option.
 */
export const MARKDOWN_MAX_NODES = 50_000;

/** Options for `fromMarkdown`. */
export interface FromMarkdownOptions {
  /** The most nodes the document may have (`MARKDOWN_MAX_NODES` by default); more throws `MarkdownTooLargeError`. */
  maxNodes?: number;
  /** Resolves a key link's key (`aronia:$routes`) to its entry's id; without it, or when it returns undefined, the link keeps its text (`keyLink`). */
  keys?: (key: string) => string | undefined;
}

/** The most issues reported with a place. */
export const MARKDOWN_MAX_ISSUES = 100;

const UUID = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const PUNCTUATION = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";

function trim(s: string): string {
  let start = 0;
  let end = s.length;
  while (start < end && isMarkdownSpace(s[start]!)) start++;
  while (end > start && isMarkdownSpace(s[end - 1]!)) end--;
  return s.slice(start, end);
}

function leadingSpace(s: string): number {
  let n = 0;
  while (n < s.length && isMarkdownSpace(s[n]!)) n++;
  return n;
}

/** A line of the source (after a container's markers were taken off): its text, line number, the column its first character had, and whether it was taken as a lazy continuation. */
interface Line {
  text: string;
  number: number;
  column: number;
  lazy?: boolean;
}

const lineFrom = (line: Line, offset: number): Line => ({ ...line, text: line.text.slice(offset), column: line.column + offset });

/**
 * Parses Markdown (the GFM subset above) into a rich-text document. Input can't drive the time or the size: nothing
 * recurses deeper than `MARKDOWN_MAX_NESTING`, inline constructs are matched in one pass, and a document with more
 * nodes than `maxNodes` (`MARKDOWN_MAX_NODES`) or larger than `MARKDOWN_MAX_OUTPUT` throws `MarkdownTooLargeError` as
 * soon as it would.
 */
export function fromMarkdown(markdown: string, options: FromMarkdownOptions = {}): MarkdownResult {
  const parser = new Parser(options.maxNodes ?? MARKDOWN_MAX_NODES, options.keys);
  const lines = markdown
    .replace(/\r\n?/g, "\n")
    .replace(/\t/g, "    ")
    .split("\n")
    .map((text, n): Line => ({ text, number: n + 1, column: 1 }));
  const content = parser.parseBlocks(lines, 0);
  return {
    doc: { type: "doc", attrs: { schemaVersion: RICH_TEXT_SCHEMA_VERSION }, content },
    unsupported: [...parser.unsupported].sort(),
    issues: parser.issues,
  };
}

// ---------------------------------------------------------------------------------------------------------------
// Line matchers, written out so they stay linear and read the same in both implementations
// ---------------------------------------------------------------------------------------------------------------

const AUTOLINK = new RegExp(`<([a-zA-Z][a-zA-Z0-9+.-]{1,31}:[^${SPACE_CLASS}<>]*)>`, "y");
const EMAIL = /<([a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*)>/y;
const HTML = new RegExp(`</?[A-Za-z][A-Za-z0-9-]*(?:[${SPACE_CLASS}][^<>]*)?/?>`, "y");

function stickyMatch(regex: RegExp, text: string, at: number): RegExpExecArray | null {
  regex.lastIndex = at;
  return regex.exec(text);
}

function isBlank(line: string): boolean {
  for (let i = 0; i < line.length; i++) if (line[i] !== " ") return false;
  return true;
}

function indentation(line: string): number {
  let n = 0;
  while (n < line.length && line[n] === " ") n++;
  return n;
}

/** Up to three spaces of indentation. */
function indent3(line: string): number {
  let p = 0;
  while (p < line.length && p < 3 && line[p] === " ") p++;
  return p;
}

interface FenceMarker {
  indent: number;
  marker: string;
  language: string;
}

/** ```` ```lang ```` or `~~~`: up to three spaces, three or more of one fence character, an info string without backticks. */
function fenceOf(line: string): FenceMarker | null {
  let p = indent3(line);
  if (p >= line.length || (line[p] !== "`" && line[p] !== "~")) return null;
  const start = p;
  const ch = line[p];
  while (p < line.length && line[p] === ch) p++;
  if (p - start < 3 || line.indexOf("`", p) >= 0) return null;
  let q = p;
  while (q < line.length && line[q] === " ") q++;
  let end = q;
  while (end < line.length && line[end] !== " ") end++;
  return { indent: start, marker: line.slice(start, p), language: line.slice(q, end) };
}

interface HeadingMarker {
  level: number;
  text: string;
  offset: number;
}

/** An ATX heading: up to three spaces, one to six `#`, then the end or a space; the text without its spaces around. */
function headingOf(line: string): HeadingMarker | null {
  let p = indent3(line);
  const start = p;
  while (p < line.length && line[p] === "#") p++;
  const level = p - start;
  if (level === 0 || level > 6 || (p < line.length && line[p] !== " ")) return null;
  while (p < line.length && line[p] === " ") p++;
  let end = line.length;
  while (end > p && line[end - 1] === " ") end--;
  return { level, text: line.slice(p, end), offset: p };
}

/** A heading's text without a closing sequence of `#` (one that follows a space). */
function withoutClosingHashes(text: string): string {
  let end = text.length;
  while (end > 0 && text[end - 1] === "#") end--;
  if (end === 0) return "";
  if (end === text.length || text[end - 1] !== " ") return text;
  while (end > 0 && text[end - 1] === " ") end--;
  return text.slice(0, end);
}

/** A thematic break: up to three spaces, then three or more of one of `- * _`, spaces between allowed. */
function isRule(line: string): boolean {
  let p = indent3(line);
  if (p >= line.length || (line[p] !== "-" && line[p] !== "*" && line[p] !== "_")) return false;
  const ch = line[p];
  let count = 0;
  for (; p < line.length; p++) {
    if (line[p] === ch) count++;
    else if (line[p] !== " ") return false;
  }
  return count >= 3;
}

/** The length of a block quote marker (up to three spaces, `>`, an optional space), or -1. */
function quoteMarker(line: string): number {
  let p = indent3(line);
  if (p >= line.length || line[p] !== ">") return -1;
  p++;
  return p < line.length && line[p] === " " ? p + 1 : p;
}

/** A table's delimiter row: `| --- | :-: |`, outer pipes optional. */
function isSeparator(line: string): boolean {
  let p = indent3(line);
  if (p < line.length && line[p] === "|") p++;
  for (;;) {
    while (p < line.length && line[p] === " ") p++;
    if (p < line.length && line[p] === ":") p++;
    const dashes = p;
    while (p < line.length && line[p] === "-") p++;
    if (p === dashes) return false;
    if (p < line.length && line[p] === ":") p++;
    while (p < line.length && line[p] === " ") p++;
    if (p === line.length) return true;
    if (line[p] !== "|") return false;
    p++;
    while (p < line.length && line[p] === " ") p++;
    if (p === line.length) return true;
  }
}

interface ListMarker {
  ordered: boolean;
  /** The bullet character, or the ordered delimiter. */
  marker: string;
  start: number;
  /** Where the item's content starts. */
  contentIndent: number;
  rest: string;
  restOffset: number;
}

function listMarker(line: string): ListMarker | null {
  let p = indent3(line);
  const indent = p;
  if (p < line.length && (line[p] === "-" || line[p] === "*" || line[p] === "+")) {
    const marker = line[p]!;
    p++;
    let q = p;
    while (q < line.length && line[q] === " ") q++;
    const spaces = q - p;
    if ((spaces > 0 || q === line.length) && !isRule(line)) {
      const width = spaces === 0 || spaces > 4 ? 1 : spaces;
      return spaces > 4
        ? { ordered: false, marker, start: 1, contentIndent: indent + 1 + width, rest: " ".repeat(spaces - 1) + line.slice(q), restOffset: q - (spaces - 1) }
        : { ordered: false, marker, start: 1, contentIndent: indent + 1 + width, rest: line.slice(q), restOffset: q };
    }
    return null;
  }
  const digits = p;
  while (p < line.length && p - digits < 10 && line[p]! >= "0" && line[p]! <= "9") p++;
  const count = p - digits;
  if (count === 0 || count > 9 || p >= line.length || (line[p] !== "." && line[p] !== ")")) return null;
  const delimiter = line[p]!;
  const number = Number(line.slice(digits, p));
  p++;
  let r = p;
  while (r < line.length && line[r] === " ") r++;
  const gap = r - p;
  if (gap === 0 && r < line.length) return null;
  const w = gap === 0 || gap > 4 ? 1 : gap;
  return gap > 4
    ? { ordered: true, marker: delimiter, start: number, contentIndent: indent + count + 1 + w, rest: " ".repeat(gap - 1) + line.slice(r), restOffset: r - (gap - 1) }
    : { ordered: true, marker: delimiter, start: number, contentIndent: indent + count + 1 + w, rest: line.slice(r), restOffset: r };
}

/** A table row's cells, with where each starts in the line: outer pipes dropped, `\|` kept as a pipe. */
function cells(line: string): { text: string; offset: number }[] {
  let start = leadingSpace(line);
  let end = line.length;
  while (end > start && isMarkdownSpace(line[end - 1]!)) end--;
  if (start < end && line[start] === "|") start++;
  if (end > start && line[end - 1] === "|" && !(end - 2 >= start && line[end - 2] === "\\")) end--;
  const out: { text: string; offset: number }[] = [];
  let current = "";
  let cellStart = start;
  const add = (): void => {
    out.push({ text: trim(current), offset: cellStart + leadingSpace(current) });
    current = "";
  };
  for (let i = start; i < end; i++) {
    const ch = line[i]!;
    if (ch === "\\" && i + 1 < end && line[i + 1] === "|") {
      current += "|";
      i++;
    } else if (ch === "|") {
      add();
      cellStart = i + 1;
    } else {
      current += ch;
    }
  }
  add();
  return out;
}

function isTableStartLines(first: Line, second: Line): boolean {
  return (
    !first.lazy &&
    !second.lazy &&
    first.text.includes("|") &&
    second.text.includes("-") &&
    isSeparator(second.text) &&
    cells(first.text).length === cells(second.text).length
  );
}

function isTableStart(lines: readonly Line[], i: number): boolean {
  return i + 1 < lines.length && isTableStartLines(lines[i]!, lines[i + 1]!);
}

interface DirectiveMarker {
  colons: number;
  name: string;
  key: string | null;
  fields: Record<string, string | number | boolean>;
}

const isNameChar = (ch: string): boolean => /^[A-Za-z0-9_-]$/.test(ch);
const isAsciiLetter = (ch: string | undefined): boolean => ch !== undefined && /^[A-Za-z]$/.test(ch);
const isAsciiDigit = (ch: string | undefined): boolean => ch !== undefined && ch >= "0" && ch <= "9";

/**
 * A directive's opening line, which starts a component: up to three spaces, three or more colons, the component type,
 * and optionally attributes in braces (`:::callout{#tip1 tone=tip title="Read this"}`): `#key` is the component's key,
 * `name=value` a field, its value quoted (`"…"` or `'…'`, with `\` before the quote or a backslash) or not; an unquoted
 * `true`, `false` or number is that value, anything else a string. `malformed` is when the line starts like one
 * (colons and a letter) but isn't.
 */
function directiveOf(line: string): { directive: DirectiveMarker | null; malformed: boolean } {
  const none = { directive: null, malformed: false };
  const bad = { directive: null, malformed: true };
  let p = indent3(line);
  const start = p;
  while (p < line.length && line[p] === ":") p++;
  const colons = p - start;
  if (colons < 3 || p >= line.length || !isAsciiLetter(line[p])) return none;
  const nameStart = p;
  while (p < line.length && isNameChar(line[p]!)) p++;
  const name = line.slice(nameStart, p);
  let key: string | null = null;
  const fields: Record<string, string | number | boolean> = {};
  if (p < line.length && line[p] === "{") {
    p++;
    for (;;) {
      while (p < line.length && line[p] === " ") p++;
      if (p >= line.length) return bad;
      if (line[p] === "}") {
        p++;
        break;
      }
      if (line[p] === "#") {
        const keyStart = ++p;
        while (p < line.length && isNameChar(line[p]!)) p++;
        if (p === keyStart || key !== null) return bad;
        key = line.slice(keyStart, p);
      } else {
        if (!isAsciiLetter(line[p])) return bad;
        const attrStart = p;
        while (p < line.length && isNameChar(line[p]!)) p++;
        const attr = line.slice(attrStart, p);
        if (p + 1 >= line.length || line[p] !== "=" || Object.hasOwn(fields, attr)) return bad;
        p++;
        if (line[p] === '"' || line[p] === "'") {
          const quote = line[p++]!;
          let value = "";
          let closed = false;
          while (p < line.length) {
            const ch = line[p]!;
            if (ch === "\\" && p + 1 < line.length && (line[p + 1] === quote || line[p + 1] === "\\")) {
              value += line[p + 1];
              p += 2;
              continue;
            }
            p++;
            if (ch === quote) {
              closed = true;
              break;
            }
            value += ch;
          }
          if (!closed) return bad;
          fields[attr] = value;
        } else {
          const valueStart = p;
          while (p < line.length && !" }\"'={".includes(line[p]!)) p++;
          if (p === valueStart) return bad;
          fields[attr] = scalar(line.slice(valueStart, p));
        }
      }
      if (p < line.length && line[p] !== " " && line[p] !== "}") return bad;
    }
  }
  while (p < line.length && line[p] === " ") p++;
  if (p < line.length) return bad;
  return { directive: { colons, name, key, fields }, malformed: false };
}

/** An unquoted attribute value: `true`, `false`, a number (up to 15 digits before and after the point), or a string. */
function scalar(text: string): string | number | boolean {
  if (text === "true" || text === "false") return text === "true";
  let p = text.startsWith("-") ? 1 : 0;
  const digits = p;
  while (p < text.length && isAsciiDigit(text[p])) p++;
  const whole = p - digits;
  if (whole === 0 || whole > 15 || (whole > 1 && text[digits] === "0")) return text;
  if (p === text.length) return Number(text);
  if (text[p] !== ".") return text;
  const fraction = ++p;
  while (p < text.length && isAsciiDigit(text[p])) p++;
  return p === text.length && p - fraction > 0 && p - fraction <= 15 ? Number(text) : text;
}

/** A directive's closing line: up to three spaces and at least as many colons as it opened with, nothing else. */
function closesDirective(line: string, colons: number): boolean {
  const closing = trim(line);
  return closing.length >= colons && indentation(line) <= 3 && closing.replaceAll(":", "").length === 0;
}

/** Whether a line closes a fenced code block opened by `fence`. */
function closesFence(line: string, fence: FenceMarker): boolean {
  const closing = trim(line);
  return closing.length >= fence.marker.length && closing === fence.marker[0]!.repeat(closing.length) && indentation(line) <= 3;
}

const startsBlock = (line: string): boolean => fenceOf(line) !== null || headingOf(line) !== null || isRule(line) || quoteMarker(line) >= 0;

/** Whether a line starts a block that ends a paragraph. A lazy line is paragraph text only, so it never does. */
function interruptsText(text: string): boolean {
  if (startsBlock(text)) return true;
  const list = listMarker(text);
  return list !== null && trim(list.rest).length > 0 && (!list.ordered || list.start === 1);
}

function interruptsLine(line: Line): boolean {
  return !line.lazy && interruptsText(line.text);
}

function interrupts(lines: readonly Line[], i: number): boolean {
  return interruptsLine(lines[i]!);
}

type FrameState = "none" | "paragraph" | "fence" | "table" | "quote" | "list";

interface ListFrame {
  first: ListMarker;
  indent: number;
  /** Whether this list directly follows the sequence's own content, not the start of a container. */
  direct: boolean;
  item: OpenParagraphTracker;
  afterBlank: boolean;
}

/**
 * One block sequence at a parse depth, tracking only whether the lines fed so far end in an open paragraph (the state
 * parseBlocks reaches): paragraphs, fences, tables and nested quotes and lists. A quote or list item asks it whether a
 * line without a marker may continue the paragraph, so each line is read once and containers never rescan lines.
 * A lazy line is paragraph text at every level below the container that took it, so its text never starts a block or
 * a table.
 */
class OpenParagraphTracker {
  private state: FrameState = "none";
  private paragraphFirst: Line | null = null;
  private paragraphCount = 0;
  private fence: FenceMarker | null = null;
  private quoteChild: OpenParagraphTracker | null = null;
  private list: ListFrame | null = null;
  private pending: Line | null = null;
  private began = false;
  private startsWithContainer = false;
  private ownContentSeen = false;

  constructor(private readonly depth: number) {}

  get open(): boolean {
    if (this.state === "paragraph") return true;
    if (this.state === "quote") return this.quoteChild!.open;
    if (this.state === "list") return this.list!.item.open;
    return false;
  }

  /** Whether the current block is this sequence's own: its paragraph, fence, table, or a list directly after its own content. */
  get ownLevel(): boolean {
    if (this.startsWithContainer) return false;
    if (this.state === "paragraph" || this.state === "fence" || this.state === "table") return true;
    if (this.state === "list") return this.list!.direct;
    return this.state === "none" && this.ownContentSeen;
  }

  /** Whether a line indented four or more spaces, but less than `indent`, is this sequence's own content rather than a lazy line. */
  takesOwnContent(line: Line, indent: number): boolean {
    if (line.lazy) return false;
    const spaces = indentation(line.text);
    return spaces >= 4 && spaces < indent && this.ownLevel;
  }

  private begin(container: boolean): void {
    if (!this.began) {
      this.began = true;
      this.startsWithContainer = container;
    }
    this.ownContentSeen = !container;
  }

  add(line: Line): void {
    if (this.pending !== null) {
      const pending = this.pending;
      this.pending = null;
      if (isTableStartLines(pending, line)) {
        this.state = "table";
        return;
      }
      const continuation = { ...pending, lazy: true };
      if (this.state === "quote") this.quoteChild!.add(continuation);
      else this.list!.item.add(lineFrom(continuation, leadingSpace(continuation.text)));
    }
    for (;;) {
      if (this.state === "fence") {
        if (closesFence(line.text, this.fence!)) this.state = "none";
        return;
      }
      if (this.state === "table") {
        if (!line.lazy && !isBlank(line.text) && line.text.includes("|")) return;
        this.state = "none";
      }
      if (this.state === "quote") {
        if (!line.lazy) {
          const marker = quoteMarker(line.text);
          if (marker >= 0) {
            this.quoteChild!.add(lineFrom(line, marker));
            return;
          }
        }
        if (this.quoteChild!.open && !isBlank(line.text) && (line.lazy || (!interruptsLine(line) && listMarker(line.text) === null))) {
          if (line.lazy) {
            this.quoteChild!.add(line);
            return;
          }
          this.pending = line;
          return;
        }
        this.state = "none";
      }
      if (this.state === "list") {
        const list = this.list!;
        if (isBlank(line.text)) {
          list.item.add({ text: "", number: line.number, column: 1 });
          list.afterBlank = true;
          return;
        }
        if (!line.lazy && indentation(line.text) >= list.indent) {
          list.afterBlank = false;
          list.item.add(lineFrom(line, list.indent));
          return;
        }
        if (list.afterBlank) {
          if (line.lazy) {
            this.state = "none";
          } else {
            const next = listMarker(line.text);
            if (next !== null && next.ordered === list.first.ordered && next.marker === list.first.marker) {
              list.item = new OpenParagraphTracker(this.depth + 1);
              list.indent = next.contentIndent;
              list.afterBlank = false;
              list.item.add({ text: next.rest, number: line.number, column: line.column + next.restOffset });
              return;
            }
            this.state = "none";
          }
        } else {
          if (list.item.takesOwnContent(line, list.indent)) {
            list.item.add(lineFrom(line, leadingSpace(line.text)));
            return;
          }
          if (list.item.open && (line.lazy || (listMarker(line.text) === null && !interruptsLine(line)))) {
            if (line.lazy) {
              list.item.add(lineFrom(line, leadingSpace(line.text)));
              return;
            }
            this.pending = line;
            return;
          }
          const next = listMarker(line.text);
          if (next !== null && next.ordered === list.first.ordered && next.marker === list.first.marker) {
            list.item = new OpenParagraphTracker(this.depth + 1);
            list.indent = next.contentIndent;
            list.item.add({ text: next.rest, number: line.number, column: line.column + next.restOffset });
            return;
          }
          this.state = "none";
        }
      }
      if (this.state === "paragraph") {
        if (isBlank(line.text)) {
          this.state = "none";
          return;
        }
        if (!line.lazy && this.paragraphCount === 1 && this.paragraphFirst !== null && isTableStartLines(this.paragraphFirst, line)) {
          this.state = "table";
          return;
        }
        if (line.lazy || !interruptsLine(line)) {
          this.paragraphCount++;
          return;
        }
        this.state = "none";
      }
      if (isBlank(line.text)) return;
      if (!line.lazy) {
        const fence = fenceOf(line.text);
        if (fence !== null) {
          this.begin(false);
          this.state = "fence";
          this.fence = fence;
          return;
        }
        if (headingOf(line.text) !== null || isRule(line.text)) {
          this.begin(false);
          this.state = "none";
          return;
        }
        if (this.depth < MARKDOWN_MAX_NESTING) {
          const marker = quoteMarker(line.text);
          if (marker >= 0) {
            this.begin(true);
            this.state = "quote";
            this.quoteChild = new OpenParagraphTracker(this.depth + 1);
            this.quoteChild.add(lineFrom(line, marker));
            return;
          }
          const list = listMarker(line.text);
          if (list !== null) {
            const direct = !this.startsWithContainer && this.ownContentSeen;
            this.begin(true);
            this.state = "list";
            this.list = { first: list, indent: list.contentIndent, direct, item: new OpenParagraphTracker(this.depth + 1), afterBlank: false };
            this.list.item.add({ text: list.rest, number: line.number, column: line.column + list.restOffset });
            return;
          }
        }
      }
      this.begin(false);
      this.state = "paragraph";
      this.paragraphFirst = line;
      this.paragraphCount = 1;
      return;
    }
  }
}

type Origin = { at: number; line: number; column: number }[];

/** One conversion: what it reported, how many nodes it made and how much of the output budget it used. */
class Parser {
  constructor(
    private readonly maxNodes: number,
    private readonly keys?: (key: string) => string | undefined,
  ) {}

  /** Resolves a key link's key to its entry's id (undefined: the conversion has no keys, or not this one). */
  resolve(key: string): string | undefined {
    return this.keys !== undefined && isLinkableKey(key) ? this.keys(key) : undefined;
  }

  readonly unsupported = new Set<string>();
  readonly issues: MarkdownIssue[] = [];
  /** The top-level block being parsed. */
  block = 0;
  private spent = 0;
  /** The document itself is the first node. */
  private nodes = 1;

  report(kind: string, line: number, column: number): void {
    this.unsupported.add(kind);
    if (this.issues.length < MARKDOWN_MAX_ISSUES) this.issues.push({ kind, line, column, block: this.block });
  }

  spend(units: number): void {
    this.spent += units;
    if (this.spent > MARKDOWN_MAX_OUTPUT) {
      throw new MarkdownTooLargeError(
        `The Markdown converts to a document larger than rich text allows (${MARKDOWN_MAX_OUTPUT} units: 16 a node, a text node its text, 16 a mark plus a link's target).`,
      );
    }
  }

  /** Counts nodes against the limit, before they are made. */
  count(nodes: number): void {
    this.nodes += nodes;
    if (this.nodes > this.maxNodes) {
      throw new MarkdownTooLargeError(`The Markdown converts to a document of more than ${this.maxNodes.toLocaleString("en-US")} nodes, the most it may have here.`);
    }
  }

  node<T extends { type: string }>(node: T): T {
    this.count(1);
    this.spend(16);
    return node;
  }

  parseBlocks(lines: readonly Line[], depth: number): (BlockNode | MarkdownComponentNode)[] {
    const blocks: (BlockNode | MarkdownComponentNode)[] = [];
    let i = 0;
    while (i < lines.length) {
      const line = lines[i]!;
      if (isBlank(line.text)) {
        i++;
        continue;
      }
      if (depth === 0) this.block = blocks.length;
      if (!line.lazy) {
        const directive = depth === 0 ? directiveOf(line.text).directive : null;
        if (directive) {
          i = this.parseDirective(lines, i, directive, blocks);
          continue;
        }
        const fence = fenceOf(line.text);
        if (fence) {
          const code: string[] = [];
          i++;
          while (i < lines.length) {
            const text = lines[i]!.text;
            if (closesFence(text, fence)) break;
            code.push(text.slice(Math.min(fence.indent, indentation(text))));
            i++;
          }
          i++;
          const body = code.join("\n");
          if (body.length > 0) {
            this.count(1);
            this.spend(16 + body.length);
          }
          blocks.push(
            this.node({
              type: "codeBlock",
              ...(fence.language.length > 0 ? { attrs: { language: fence.language } } : {}),
              ...(body.length > 0 ? { content: [{ type: "text", text: body }] } : {}),
            } as BlockNode),
          );
          continue;
        }
        const heading = headingOf(line.text);
        if (heading) {
          const text = withoutClosingHashes(heading.text);
          const node = this.node({ type: "heading", attrs: { level: heading.level as 1 | 2 | 3 | 4 | 5 | 6 } });
          const content = this.inline(trim(text), [{ at: 0, line: line.number, column: line.column + heading.offset + leadingSpace(text) }]);
          blocks.push((content.length > 0 ? { ...node, content } : node) as BlockNode);
          i++;
          continue;
        }
        if (isRule(line.text)) {
          blocks.push(this.node({ type: "horizontalRule" }));
          i++;
          continue;
        }
        if (depth < MARKDOWN_MAX_NESTING && quoteMarker(line.text) >= 0) {
          const quoted: Line[] = [];
          const open = new OpenParagraphTracker(depth + 1);
          while (i < lines.length) {
            const current = lines[i]!;
            const marker = quoteMarker(current.text);
            if (!current.lazy && marker >= 0) {
              const part = lineFrom(current, marker);
              quoted.push(part);
              open.add(part);
              i++;
              continue;
            }
            const opener = depth === 0 ? directiveOf(current.text) : null;
            if (
              open.open &&
              !isBlank(current.text) &&
              (current.lazy ||
                (!interrupts(lines, i) &&
                  !isTableStart(lines, i) &&
                  listMarker(current.text) === null &&
                  !(opener !== null && (opener.directive !== null || opener.malformed))))
            ) {
              const part = current.lazy ? current : { ...current, lazy: true };
              quoted.push(part);
              open.add(part);
              i++;
              continue;
            }
            break;
          }
          const node = this.node({ type: "blockquote" as const });
          const content = this.parseBlocks(quoted, depth + 1) as BlockNode[];
          blocks.push({ ...node, content: content.length > 0 ? content : [this.node({ type: "paragraph" })] });
          continue;
        }
        const list = listMarker(line.text);
        if (list !== null && depth < MARKDOWN_MAX_NESTING) {
          i = this.parseList(lines, i, list, blocks, depth);
          continue;
        }
        if (isTableStart(lines, i)) {
          i = this.parseTable(lines, i, blocks);
          continue;
        }
        // A container nested deeper than MARKDOWN_MAX_NESTING: its marker stays text.
        if (list !== null || quoteMarker(line.text) >= 0) this.report("nesting", line.number, line.column);
        // A directive inside another block (components go at the top level), or one that isn't well formed.
        const opener = directiveOf(line.text);
        if (opener.directive !== null || opener.malformed) this.report("directive", line.number, line.column);
      }
      // A paragraph: lines until a blank one or one that starts another block. A lazy line is always paragraph text.
      const paragraph: Line[] = [line];
      i++;
      while (
        i < lines.length &&
        !isBlank(lines[i]!.text) &&
        !interrupts(lines, i) &&
        (lines[i]!.lazy || !(depth === 0 && directiveOf(lines[i]!.text).directive !== null))
      ) {
        paragraph.push(lines[i]!);
        i++;
      }
      blocks.push(this.paragraphOf(paragraph));
    }
    return blocks;
  }

  /**
   * A directive: a component node (`attrs.key`, `componentType`, `fields`) whose body, the lines up to the closing
   * colons outside fenced code (or the end), is parsed as Markdown into `attrs.body`, which a write puts into the
   * component type's first rich-text field (06).
   */
  private parseDirective(lines: readonly Line[], start: number, directive: DirectiveMarker, blocks: (BlockNode | MarkdownComponentNode)[]): number {
    const body: Line[] = [];
    let i = start + 1;
    let fence: FenceMarker | null = null;
    while (i < lines.length) {
      const text = lines[i]!.text;
      if (fence === null) {
        if (closesDirective(text, directive.colons)) break;
        fence = fenceOf(text);
      } else if (closesFence(text, fence)) {
        fence = null;
      }
      body.push(lines[i]!);
      i++;
    }
    this.count(1);
    this.spend(16);
    const content = this.parseBlocks(body, 1) as BlockNode[];
    if (content.length > 0) {
      this.count(1);
      this.spend(16);
    }
    blocks.push({
      type: "component",
      attrs: {
        ...(directive.key !== null ? { key: directive.key } : {}),
        componentType: directive.name,
        fields: directive.fields,
        ...(content.length > 0 ? { body: { type: "doc", attrs: { schemaVersion: RICH_TEXT_SCHEMA_VERSION }, content } } : {}),
      },
    });
    return i + 1;
  }

  /** A paragraph from its lines: a line ending in two spaces or a backslash ends with a hard break, others with a space. */
  private paragraphOf(lines: readonly Line[]): BlockNode {
    let text = "";
    const origin: Origin = [];
    lines.forEach((raw, n) => {
      const lead = leadingSpace(raw.text);
      const line = raw.text.slice(lead);
      origin.push({ at: text.length, line: raw.number, column: raw.column + lead });
      if (n < lines.length - 1) {
        if (line.endsWith("  ")) text += trimEndSpaces(line) + "\n";
        else if (line.endsWith("\\") && !line.endsWith("\\\\")) text += line.slice(0, -1) + "\n";
        else text += trimEndSpaces(line) + " ";
      } else {
        text += trimEndSpaces(line);
      }
    });
    const node = this.node({ type: "paragraph" as const });
    const content = this.inline(text, origin);
    return content.length > 0 ? { ...node, content } : node;
  }

  private parseList(lines: readonly Line[], start: number, first: ListMarker, blocks: (BlockNode | MarkdownComponentNode)[], depth: number): number {
    const items: ListItemNode[] = [];
    let i = start;
    let marker: ListMarker | null = first;
    while (marker !== null) {
      const head = lines[i]!;
      const itemLines: Line[] = [{ ...head, text: marker.rest, column: head.column + marker.restOffset }];
      const open = new OpenParagraphTracker(depth + 1);
      open.add(itemLines[0]!);
      const indent: number = marker.contentIndent;
      i++;
      while (i < lines.length) {
        const line = lines[i]!;
        if (isBlank(line.text)) {
          let j = i + 1;
          while (j < lines.length && isBlank(lines[j]!.text)) j++;
          if (j < lines.length && !lines[j]!.lazy && indentation(lines[j]!.text) >= indent) {
            for (; i < j; i++) {
              const blank = { text: "", number: lines[i]!.number, column: 1 };
              itemLines.push(blank);
              open.add(blank);
            }
            continue;
          }
          break;
        }
        if (!line.lazy && indentation(line.text) >= indent) {
          const part = lineFrom(line, indent);
          itemLines.push(part);
          open.add(part);
          i++;
          continue;
        }
        // A line indented four or more spaces, but less than the item's content, is the item's own content when it is at its own level.
        if (open.takesOwnContent(line, indent)) {
          const part = lineFrom(line, leadingSpace(line.text));
          itemLines.push(part);
          open.add(part);
          i++;
          continue;
        }
        // A lazy continuation of the item's last paragraph.
        if (
          open.open &&
          !isBlank(itemLines[itemLines.length - 1]!.text) &&
          (line.lazy ||
            (!interrupts(lines, i) &&
              !isTableStart(lines, i) &&
              listMarker(line.text) === null &&
              !(depth === 0 && directiveOf(line.text).directive !== null)))
        ) {
          const part = lineFrom(line, leadingSpace(line.text));
          const lazyPart = part.lazy ? part : { ...part, lazy: true };
          itemLines.push(lazyPart);
          open.add(lazyPart);
          i++;
          continue;
        }
        break;
      }
      const item = this.node({ type: "listItem" as const });
      const content = this.parseBlocks(itemLines, depth + 1) as BlockNode[];
      items.push({ ...item, content: content.length > 0 ? content : [this.node({ type: "paragraph" })] });
      // The next item of the same list, possibly after blank lines.
      let k = i;
      while (k < lines.length && isBlank(lines[k]!.text)) k++;
      const next: ListMarker | null = k < lines.length && !lines[k]!.lazy && indentation(lines[k]!.text) < indent ? listMarker(lines[k]!.text) : null;
      if (next !== null && next.ordered === first.ordered && next.marker === first.marker) {
        i = k;
        marker = next;
      } else {
        marker = null;
      }
    }
    this.count(1);
    this.spend(16);
    blocks.push(
      first.ordered
        ? { type: "orderedList", ...(first.start !== 1 ? { attrs: { start: first.start } } : {}), content: items }
        : { type: "bulletList", content: items },
    );
    return i;
  }

  private parseTable(lines: readonly Line[], start: number, blocks: (BlockNode | MarkdownComponentNode)[]): number {
    const header = cells(lines[start]!.text);
    if (lines[start + 1]!.text.includes(":")) this.report("tableAlignment", lines[start + 1]!.number, lines[start + 1]!.column);
    this.count(1);
    this.spend(16);
    const rows: TableRowNode[] = [this.row(lines[start]!, header, header.length, "tableHeader")];
    let i = start + 2;
    while (i < lines.length && !lines[i]!.lazy && !isBlank(lines[i]!.text) && lines[i]!.text.includes("|")) {
      rows.push(this.row(lines[i]!, cells(lines[i]!.text), header.length, "tableCell"));
      i++;
    }
    blocks.push({ type: "table", content: rows });
    return i;
  }

  private row(line: Line, values: readonly { text: string; offset: number }[], width: number, kind: "tableHeader" | "tableCell"): TableRowNode {
    this.count(1);
    this.spend(16);
    const content: (TableHeaderNode | TableCellNode)[] = [];
    for (let c = 0; c < width; c++) {
      this.count(2);
      this.spend(32);
      const value = values[c];
      const inlines = value === undefined ? [] : this.inline(value.text, [{ at: 0, line: line.number, column: line.column + value.offset }]);
      content.push({ type: kind, content: [inlines.length > 0 ? { type: "paragraph", content: inlines } : { type: "paragraph" }] } as TableHeaderNode | TableCellNode);
    }
    return { type: "tableRow", content };
  }

  private inline(text: string, origin: Origin): InlineNode[] {
    return new InlineParser(this, text, origin).parse();
  }
}

function trimEndSpaces(s: string): string {
  let end = s.length;
  while (end > 0 && s[end - 1] === " ") end--;
  return s.slice(0, end);
}

// ---------------------------------------------------------------------------------------------------------------
// Inlines
// ---------------------------------------------------------------------------------------------------------------

const isPunctuation = (ch: string): boolean => PUNCTUATION.includes(ch) || /\p{P}|\p{S}/u.test(ch);
const isWhitespace = (ch: string): boolean => ch === "" || isMarkdownSpace(ch);

type Piece =
  | { kind: "text"; text: string; marks: Mark[] }
  | { kind: "break"; marks: Mark[] }
  | { kind: "delim"; char: string; count: number; original: number; canOpen: boolean; canClose: boolean; marks: Mark[] }
  /** A `[` or `![`: text unless a link or image closes it (then nothing). */
  | { kind: "bracket"; image: boolean; at: number; matched: boolean; marks: Mark[] };

/** A mark over the pieces strictly between `open` and `close`; `order` is when it matched (inner first). */
interface Span {
  open: number;
  close: number;
  type: string;
  mark: Mark;
  order: number;
}

class InlineParser {
  private readonly pieces: Piece[] = [];
  private spans: Span[] = [];
  /** Open brackets (piece indexes), innermost last. */
  private readonly brackets: number[] = [];
  /** Openers below these stack heights are inactive: links can't contain links, images can't contain images. */
  private linkFloor = 0;
  private imageFloor = 0;
  private order = 0;
  /** Text never merges into pieces below this (a closed link's text gets its mark later). */
  private textFloor = 0;
  private indexCache: TextIndex | null = null;

  constructor(
    private readonly parser: Parser,
    private readonly text: string,
    private readonly origin: Origin,
  ) {}

  private get index(): TextIndex {
    return (this.indexCache ??= new TextIndex(this.text));
  }

  private where(at: number): { line: number; column: number } {
    let lo = 0;
    let hi = this.origin.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (this.origin[mid]!.at <= at) lo = mid;
      else hi = mid - 1;
    }
    const o = this.origin[lo]!;
    return { line: o.line, column: o.column + at - o.at };
  }

  private report(kind: string, at: number): void {
    const { line, column } = this.where(at);
    this.parser.report(kind, line, column);
  }

  parse(): InlineNode[] {
    this.scan();
    this.emphasis(0, this.pieces.length);
    this.applySpans();
    return this.finish();
  }

  private pushText(value: string): void {
    const last = this.pieces[this.pieces.length - 1];
    if (last?.kind === "text" && last.marks.length === 0 && this.pieces.length - 1 >= this.textFloor) last.text += value;
    else this.pieces.push({ kind: "text", text: value, marks: [] });
  }

  private scan(): void {
    const text = this.text;
    let i = 0;
    while (i < text.length) {
      const ch = text[i]!;
      if (ch === "\\" && i + 1 < text.length && PUNCTUATION.includes(text[i + 1]!)) {
        this.pushText(text[i + 1]!);
        i += 2;
        continue;
      }
      if (ch === "\n") {
        this.pieces.push({ kind: "break", marks: [] });
        i++;
        continue;
      }
      if (ch === "`") {
        const run = this.run(i, "`");
        const close = this.index.backticks(i + run, run);
        if (close >= 0) {
          let code = text.slice(i + run, close).replace(/\n/g, " ");
          if (code.length > 2 && code.startsWith(" ") && code.endsWith(" ") && trim(code).length > 0) code = code.slice(1, -1);
          this.pieces.push({ kind: "text", text: code, marks: [{ type: "code" }] });
          i = close + run;
        } else {
          this.pushText("`".repeat(run));
          i += run;
        }
        continue;
      }
      if (ch === "!" && text[i + 1] === "[") {
        this.brackets.push(this.pieces.length);
        this.pieces.push({ kind: "bracket", image: true, at: i, matched: false, marks: [] });
        i += 2;
        continue;
      }
      if (ch === "[") {
        this.brackets.push(this.pieces.length);
        this.pieces.push({ kind: "bracket", image: false, at: i, matched: false, marks: [] });
        i++;
        continue;
      }
      if (ch === "]") {
        i = this.closeBracket(i);
        continue;
      }
      if (ch === "<") {
        const auto = stickyMatch(AUTOLINK, text, i);
        const email = auto ? null : stickyMatch(EMAIL, text, i);
        if (auto || email) {
          const target = auto ? auto[1]! : `mailto:${email![1]!}`;
          const mark = this.linkMark(target, "");
          if (mark === null) this.report(keyOfLink(target) === null ? "unsafeLink" : "keyLink", i);
          this.pieces.push({ kind: "text", text: auto ? auto[1]! : email![1]!, marks: mark === null ? [] : [mark] });
          i += (auto ?? email)![0].length;
          continue;
        }
        const html = stickyMatch(HTML, text, i);
        if (html) {
          this.report("html", i);
          this.pushText(html[0]);
          i += html[0].length;
          continue;
        }
      }
      if (ch === "*" || ch === "_" || ch === "~") {
        const run = this.run(i, ch);
        const before = i === 0 ? "" : text[i - 1]!;
        const after = i + run >= text.length ? "" : text[i + run]!;
        const left = !isWhitespace(after) && (!isPunctuation(after) || isWhitespace(before) || isPunctuation(before));
        const right = !isWhitespace(before) && (!isPunctuation(before) || isWhitespace(after) || isPunctuation(after));
        const canOpen = ch === "_" ? left && (!right || isPunctuation(before)) : left;
        const canClose = ch === "_" ? right && (!left || isPunctuation(after)) : right;
        if (ch === "~" && run !== 2) this.pushText("~".repeat(run));
        else this.pieces.push({ kind: "delim", char: ch, count: run, original: run, canOpen, canClose, marks: [] });
        i += run;
        continue;
      }
      let end = i + 1;
      while (end < text.length && !"\\\n`![]<*_~".includes(text[end]!)) end++;
      this.pushText(text.slice(i, end));
      i = end;
    }
  }

  private run(at: number, ch: string): number {
    let run = 1;
    while (at + run < this.text.length && this.text[at + run] === ch) run++;
    return run;
  }

  /** A `]` at `at`: closes the innermost open bracket as a link or image when `(destination "title")` follows. Returns where scanning goes on. */
  private closeBracket(at: number): number {
    if (this.brackets.length === 0) {
      this.pushText("]");
      return at + 1;
    }
    const height = this.brackets.length - 1;
    const openIndex = this.brackets[height]!;
    const opener = this.pieces[openIndex] as Extract<Piece, { kind: "bracket" }>;
    const inactive = opener.image ? height < this.imageFloor : height < this.linkFloor;
    const destination = inactive ? null : this.destination(at + 1);
    this.brackets.pop();
    this.linkFloor = Math.min(this.linkFloor, this.brackets.length);
    this.imageFloor = Math.min(this.imageFloor, this.brackets.length);
    if (destination === null) {
      this.pushText("]");
      return at + 1;
    }
    if (opener.image) {
      // An image is kept as its alt text: the plain text of what it encloses.
      let alt = "";
      for (let k = openIndex + 1; k < this.pieces.length; k++) {
        const piece = this.pieces[k]!;
        if (piece.kind === "text") alt += piece.text.replace(/[*_~`]/g, "");
        else if (piece.kind === "break") alt += "\n";
        else if (piece.kind === "bracket" && !piece.matched) alt += piece.image ? "![" : "[";
      }
      this.pieces.length = openIndex;
      while (this.spans.length > 0 && this.spans[this.spans.length - 1]!.open > openIndex) this.spans.pop();
      this.report("image", opener.at);
      this.pushText(alt);
      this.imageFloor = this.brackets.length;
      return destination.end;
    }
    const mark = this.linkMark(destination.href, destination.title);
    opener.matched = true;
    this.emphasis(openIndex + 1, this.pieces.length);
    if (mark === null) {
      this.report(keyOfLink(destination.href) === null ? "unsafeLink" : "keyLink", opener.at);
    } else {
      for (let k = openIndex + 1; k < this.pieces.length; k++) {
        const piece = this.pieces[k]!;
        if (piece.kind === "delim") this.pieces[k] = { kind: "text", text: piece.char.repeat(piece.count), marks: piece.marks };
      }
      this.spans.push({ open: openIndex, close: this.pieces.length, type: "link", mark, order: this.order++ });
    }
    this.linkFloor = this.brackets.length;
    this.textFloor = this.pieces.length;
    return destination.end;
  }

  /** `(href "title")` at `at`: the destination, the title and where it ends; null if there isn't one. */
  private destination(at: number): { href: string; title: string; end: number } | null {
    const text = this.text;
    if (at >= text.length || text[at] !== "(") return null;
    let j = at + 1;
    while (j < text.length && text[j] === " ") j++;
    if (j >= text.length) return null;
    let href: string;
    if (text[j] === "<") {
      const close = next(this.index.greater, j);
      const newline = close < 0 ? -1 : next(this.index.newlines, j + 1);
      if (close < 0 || (newline >= 0 && newline < close)) return null;
      href = text.slice(j + 1, close);
      j = close + 1;
    } else {
      // Up to unescaped whitespace, or the first unescaped ')' that balances the parentheses since j.
      const space = next(this.index.spaces, j);
      const paren = this.index.balancedClose(j);
      const stop = Math.min(space < 0 ? text.length : space, paren < 0 ? text.length : paren);
      if (stop >= text.length) return null;
      href = unescape(text.slice(j, stop));
      j = stop;
    }
    while (j < text.length && text[j] === " ") j++;
    let title = "";
    const quote = text[j];
    if (quote === '"' || quote === "'" || quote === "(") {
      const close = next(quote === '"' ? this.index.doubleQuotes : quote === "'" ? this.index.singleQuotes : this.index.closeParens, j + 1);
      if (close < 0) return null;
      title = unescape(text.slice(j + 1, close));
      j = close + 1;
      while (j < text.length && text[j] === " ") j++;
    }
    if (j >= text.length || text[j] !== ")") return null;
    return { href, title, end: j + 1 };
  }

  private linkMark(href: string, title: string): LinkMark | null {
    const internal = parseInternalId(href);
    if (internal !== null) {
      const attrs = {
        kind: "internal",
        ref: { id: internal.id },
        ...(internal.query !== null ? { query: internal.query } : {}),
        ...(internal.anchor !== null ? { anchor: internal.anchor } : {}),
        ...(title.length > 0 ? { title } : {}),
      };
      return { type: "link", attrs } as unknown as LinkMark;
    }
    if (keyOfLink(href) !== null) {
      // A key link: the entry the plan's key names, or kept as text (keyLink) where nothing resolves it.
      const link = parseKeyLink(href);
      const id = link === null ? undefined : this.parser.resolve(link.key);
      if (link === null || id === undefined) return null;
      const attrs = {
        kind: "internal",
        ref: { id: id.toLowerCase() },
        ...(link.anchor !== null ? { anchor: link.anchor } : {}),
        ...(title.length > 0 ? { title } : {}),
      };
      return { type: "link", attrs } as unknown as LinkMark;
    }
    if (!isSafeHref(href)) return null;
    return { type: "link", attrs: { kind: "external", href, ...(title.length > 0 ? { title } : {}) } };
  }

  /**
   * Matches emphasis delimiters among the pieces in [from, to) (CommonMark's algorithm, simplified): `**` bold, `*`/`_`
   * italic, `~~` strike. Openers wait on a stack; a closer searches it down to the bottom for its kind (below which
   * nothing can match it), and a match deactivates every delimiter between, so each delimiter is looked at a bounded
   * number of times.
   */
  private emphasis(from: number, to: number): void {
    const pieces = this.pieces;
    const openers: number[] = [];
    const failed: number[] = [];
    const bottoms = new Array<number>(18).fill(0);
    for (let c = from; c < to; c++) {
      const closer = pieces[c]!;
      if (closer.kind !== "delim") continue;
      if (closer.canClose) {
        const key = "*_~".indexOf(closer.char) * 6 + (closer.canOpen ? 3 : 0) + (closer.original % 3);
        while (closer.count > 0) {
          let found = -1;
          for (let s = openers.length - 1; s >= bottoms[key]!; s--) {
            const opener = pieces[openers[s]!] as Extract<Piece, { kind: "delim" }>;
            if (opener.char !== closer.char) continue;
            if ((opener.canClose || closer.canOpen) && (opener.original + closer.original) % 3 === 0 && !(opener.original % 3 === 0 && closer.original % 3 === 0)) continue;
            if (closer.char === "~" && (opener.count < 2 || closer.count < 2)) continue;
            found = s;
            break;
          }
          if (found < 0) {
            bottoms[key] = openers.length;
            failed.push(c);
            break;
          }
          const open = pieces[openers[found]!] as Extract<Piece, { kind: "delim" }>;
          const use = closer.char === "~" ? 2 : open.count >= 2 && closer.count >= 2 ? 2 : 1;
          const type = closer.char === "~" ? "strike" : use === 2 ? "bold" : "italic";
          this.spans.push({ open: openers[found]!, close: c, type, mark: { type } as Mark, order: this.order++ });
          // Delimiters inside the span can't match across it any more: they stay as text.
          for (let s = openers.length - 1; s > found; s--) {
            const inside = pieces[openers[s]!] as Extract<Piece, { kind: "delim" }>;
            inside.canOpen = false;
            inside.canClose = false;
          }
          openers.length = found + 1;
          while (failed.length > 0 && failed[failed.length - 1]! > openers[found]!) {
            const inside = pieces[failed.pop()!] as Extract<Piece, { kind: "delim" }>;
            inside.canOpen = false;
            inside.canClose = false;
          }
          open.count -= use;
          closer.count -= use;
          if (open.count === 0) openers.pop();
          for (let b = 0; b < bottoms.length; b++) bottoms[b] = Math.min(bottoms[b]!, openers.length);
        }
      }
      if (closer.canOpen && closer.count > 0) openers.push(c);
    }
  }

  /**
   * Puts the matched marks on the pieces: for each mark type the innermost span covering a piece (found by one sweep,
   * spans being nested or apart), outermost first, before the piece's own marks (code).
   */
  private applySpans(): void {
    if (this.spans.length === 0) return;
    const pieces = this.pieces;
    const covering: (Span[] | undefined)[] = new Array(pieces.length);
    const groups = new Map<string, Span[]>();
    for (const span of this.spans) {
      const group = groups.get(span.type);
      if (group) group.push(span);
      else groups.set(span.type, [span]);
    }
    for (const group of groups.values()) {
      const sorted = [...group].sort((a, b) => a.open - b.open || b.close - a.close || b.order - a.order);
      const stack: Span[] = [];
      let next = 0;
      for (let k = 0; k < pieces.length; k++) {
        while (stack.length > 0 && stack[stack.length - 1]!.close <= k) stack.pop();
        if (stack.length > 0) (covering[k] ??= []).push(stack[stack.length - 1]!);
        while (next < sorted.length && sorted[next]!.open === k) stack.push(sorted[next++]!);
      }
    }
    for (let k = 0; k < pieces.length; k++) {
      const spans = covering[k];
      const piece = pieces[k]!;
      if (spans === undefined || piece.kind === "break") continue;
      const own = piece.marks;
      const marks = spans
        .filter((s) => !own.some((m) => m.type === s.type))
        .sort((a, b) => b.order - a.order)
        .map((s) => s.mark);
      own.unshift(...marks);
    }
  }

  private finish(): InlineNode[] {
    const out: InlineNode[] = [];
    let last: TextNode | null = null;
    for (const piece of this.pieces) {
      if (piece.kind === "break") {
        last = null;
        out.push(this.parser.node({ type: "hardBreak" }));
        continue;
      }
      const text = piece.kind === "delim" ? piece.char.repeat(piece.count) : piece.kind === "bracket" ? (piece.matched ? "" : piece.image ? "![" : "[") : piece.text;
      if (text.length === 0) continue;
      this.parser.spend(text.length);
      if (last !== null && sameMarks(last.marks ?? [], piece.marks)) {
        last.text += text;
        continue;
      }
      this.parser.count(1);
      this.parser.spend(16 + cost(piece.marks));
      const node: TextNode = piece.marks.length > 0 ? { type: "text", text, marks: piece.marks.map((m) => JSON.parse(JSON.stringify(m)) as Mark) } : { type: "text", text };
      out.push(node);
      last = node;
    }
    return out;
  }
}

function sameMarks(a: readonly Mark[], b: readonly Mark[]): boolean {
  return a.length === b.length && a.every((m, i) => JSON.stringify(m) === JSON.stringify(b[i]));
}

function cost(marks: readonly Mark[]): number {
  let total = 0;
  for (const mark of marks) {
    total += 16;
    if (mark.type === "link") {
      const attrs = mark.attrs as { href?: string; title?: string };
      total += attrs.href?.length ?? 36;
      total += attrs.title?.length ?? 0;
    }
  }
  return total;
}

/** The first position in `positions` (sorted) at or after `from`, or -1. */
function next(positions: readonly number[], from: number): number {
  let lo = 0;
  let hi = positions.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (positions[mid]! < from) lo = mid + 1;
    else hi = mid;
  }
  return lo < positions.length ? positions[lo]! : -1;
}

/**
 * Lookups over an inline text, built once when a link destination or code span needs them: unescaped positions of the
 * characters a destination or title ends at, the parenthesis balance before each position, and backtick runs by
 * length. A backslash escapes the next character here (as the destination and title rules read it).
 */
class TextIndex {
  readonly spaces: number[] = [];
  readonly greater: number[] = [];
  readonly newlines: number[] = [];
  readonly doubleQuotes: number[] = [];
  readonly singleQuotes: number[] = [];
  readonly closeParens: number[] = [];
  private readonly balance: Int32Array;
  private readonly closeByBalance = new Map<number, number[]>();
  private readonly runs = new Map<number, number[]>();

  constructor(text: string) {
    this.balance = new Int32Array(text.length + 1);
    let escaped = false;
    let balance = 0;
    for (let k = 0; k < text.length; k++) {
      this.balance[k] = balance;
      const ch = text[k]!;
      if (ch === ">") this.greater.push(k);
      if (ch === "\n") this.newlines.push(k);
      if (ch === "`" && (k === 0 || text[k - 1] !== "`")) {
        let run = 1;
        while (k + run < text.length && text[k + run] === "`") run++;
        const list = this.runs.get(run);
        if (list) list.push(k);
        else this.runs.set(run, [k]);
      }
      if (escaped) {
        escaped = false;
        continue;
      }
      if (ch === "\\") {
        escaped = true;
        continue;
      }
      if (isMarkdownSpace(ch)) this.spaces.push(k);
      if (ch === '"') this.doubleQuotes.push(k);
      else if (ch === "'") this.singleQuotes.push(k);
      else if (ch === "(") balance++;
      else if (ch === ")") {
        this.closeParens.push(k);
        const closes = this.closeByBalance.get(balance);
        if (closes) closes.push(k);
        else this.closeByBalance.set(balance, [k]);
        balance--;
      }
    }
    this.balance[text.length] = balance;
  }

  /** The first unescaped `)` at or after `from` with as many `(` as `)` between. */
  balancedClose(from: number): number {
    const closes = this.closeByBalance.get(this.balance[from]!);
    return closes ? next(closes, from) : -1;
  }

  /** The next run of exactly `run` backticks at or after `from`, or -1. */
  backticks(from: number, run: number): number {
    const runs = this.runs.get(run);
    return runs ? next(runs, from) : -1;
  }
}

/** Removes backslash escapes of ASCII punctuation. */
function unescape(text: string): string {
  return text.includes("\\") ? text.replace(/\\([!-/:-@[-`{-~])/g, "$1") : text;
}

// ---------------------------------------------------------------------------------------------------------------
// toMarkdown
// ---------------------------------------------------------------------------------------------------------------

export interface ToMarkdownOptions<C extends ComponentLike = never> {
  /**
   * Markdown for an embedded component. By default a component is a directive (`:::callout{#k1 tone=tip}` … `:::`)
   * when Markdown can say it: its key, fields that are strings on one line, numbers or booleans as attributes, and a
   * body (`attrs.body`, or its one field holding a document); otherwise (a shared one, lists, objects) it is left out.
   */
  component?: (node: ComponentNode<C>) => string;
  /**
   * How internal links are written: their resolved URL (`url`, the default, for display), or `aronia:<id>` (`ref`), which
   * `fromMarkdown` reads back as the same internal link (for agents editing content).
   */
  internalLinks?: "url" | "ref";
  /** With `internalLinks: "ref"`: the key an entry's id has in a plan, so its links are written `aronia:$key` (undefined: `aronia:<id>`). */
  keyOf?: (id: string) => string | undefined;
  /** Receives each kind of thing Markdown couldn't write and dropped (`newTab`). */
  warnings?: string[];
}

/**
 * Writes a document as Markdown (the subset `fromMarkdown` reads, so its output reads back as the same document).
 * What Markdown can't express is left out: underline, subscript and superscript marks (their text stays), a link's
 * `newTab`, heading ids, table cell spans and alignment, a header row that isn't one, components a directive can't
 * express (without a `component` renderer), and links without a URL or with an unsafe one (their text stays). With
 * `warnings`, each dropped `newTab` is named there.
 */
export function toMarkdown<C extends ComponentLike = never>(doc: RichText<C> | MarkdownDocument, options: ToMarkdownOptions<C> = {}): string {
  const parts: string[] = [];
  let previous: string | null = null;
  for (const node of doc.content) {
    const text =
      node.type === "component"
        ? (options.component?.(node as ComponentNode<C>) ?? directiveMd(node as DirectiveLike, options as ToMarkdownOptions<ComponentLike>) ?? "")
        : blockMd(node as BlockNode, options as ToMarkdownOptions<ComponentLike>, previous === node.type);
    if (text.length > 0) parts.push(text);
    previous = node.type;
  }
  return parts.join("\n\n");
}

type DirectiveLike = { attrs: { key?: string; componentType: string; fields?: Record<string, unknown> | null; body?: RichText; ref?: string } };

const DIRECTIVE_NAME = /^[A-Za-z][A-Za-z0-9_-]*$/;
const UNQUOTED = /^[A-Za-z0-9_.:/+@-]+$/;

/** A component as a directive, or null when Markdown can't say it. */
function directiveMd(node: DirectiveLike, options: ToMarkdownOptions<ComponentLike>): string | null {
  const { key, componentType, fields, ref } = node.attrs;
  if (ref !== undefined || !DIRECTIVE_NAME.test(componentType)) return null;
  const attrs: string[] = [];
  if (key !== undefined) {
    if (!/^[A-Za-z0-9_-]+$/.test(key)) return null;
    attrs.push(`#${key}`);
  }
  let body = node.attrs.body ?? null;
  const fromField = body === null;
  for (const [name, value] of Object.entries(fields ?? {})) {
    if (value === null || value === undefined) continue;
    if (!DIRECTIVE_NAME.test(name)) return null;
    if (typeof value === "boolean") {
      attrs.push(`${name}=${value}`);
    } else if (typeof value === "number") {
      if (scalar(String(value)) !== value) return null;
      attrs.push(`${name}=${value}`);
    } else if (typeof value === "string") {
      if (value.includes("\n") || value.includes("\r")) return null;
      attrs.push(UNQUOTED.test(value) && scalar(value) === value ? `${name}=${value}` : `${name}="${value.replace(/["\\]/g, "\\$&")}"`);
    } else if (fromField && body === null && typeof value === "object" && (value as { type?: unknown }).type === "doc") {
      body = value as RichText;
    } else {
      return null;
    }
  }
  const inner = body !== null ? toMarkdown(body, options) : "";
  let colons = 3;
  for (const line of inner.split("\n")) {
    const closing = trim(line);
    if (closing.length >= colons && closing.replaceAll(":", "").length === 0) colons = closing.length + 1;
  }
  const fence = ":".repeat(colons);
  return `${fence}${componentType}${attrs.length > 0 ? `{${attrs.join(" ")}}` : ""}\n${inner.length > 0 ? `${inner}\n` : ""}${fence}`;
}

function prefixed(text: string, first: string, rest: string): string {
  return text
    .split("\n")
    .map((line, i) => (i === 0 ? first + line : line.length === 0 ? "" : rest + line))
    .join("\n");
}

function blocksMd(nodes: readonly BlockNode[], options: ToMarkdownOptions<ComponentLike>): string {
  let out = "";
  nodes.forEach((node, i) => {
    const text = blockMd(node, options, i > 0 && nodes[i - 1]!.type === node.type);
    if (i > 0) {
      // A list right after a paragraph stays tight; everything else is separated by a blank line.
      const tight = (node.type === "bulletList" || node.type === "orderedList") && nodes[i - 1]!.type === "paragraph";
      out += tight ? "\n" : "\n\n";
    }
    out += text;
  });
  return out;
}

/** A block as Markdown; `alternate` marks a list right after another of its kind (it takes the other marker, or the two would read as one). */
function blockMd(node: BlockNode, options: ToMarkdownOptions<ComponentLike>, alternate = false): string {
  switch (node.type) {
    case "paragraph":
      return inlineMd(node.content ?? [], options, false);
    case "heading": {
      const text = inlineMd(node.content ?? [], options, false);
      return "#".repeat(node.attrs.level) + (text.length > 0 ? ` ${text}` : "");
    }
    case "bulletList":
      return node.content.map((item) => prefixed(blocksMd(item.content, options), alternate ? "* " : "- ", "  ")).join("\n");
    case "orderedList": {
      const start = node.attrs?.start ?? 1;
      return node.content
        .map((item, i) => {
          const marker = `${start + i}${alternate ? ")" : "."} `;
          return prefixed(blocksMd(item.content, options), marker, " ".repeat(marker.length));
        })
        .join("\n");
    }
    case "blockquote":
      return blocksMd(node.content, options)
        .split("\n")
        .map((line) => (line.length === 0 ? ">" : `> ${line}`))
        .join("\n");
    case "codeBlock": {
      const code = (node.content ?? []).map((t) => t.text).join("");
      let fence = "```";
      while (code.includes(fence)) fence += "`";
      return `${fence}${node.attrs?.language ?? ""}\n${code.length > 0 ? `${code}\n` : ""}${fence}`;
    }
    case "horizontalRule":
      return "---";
    case "table": {
      const rows = node.content.map((r) => r.content.map((cell) => cellMd(cell, options)));
      const width = Math.max(...rows.map((r) => r.length));
      const line = (cellsOf: readonly string[]) =>
        `| ${Array.from({ length: width }, (_, c) => cellsOf[c] ?? "").join(" | ")} |`;
      return [line(rows[0] ?? []), line(Array.from({ length: width }, () => "---")), ...rows.slice(1).map(line)].join("\n");
    }
  }
}

function cellMd(cell: TableHeaderNode | TableCellNode, options: ToMarkdownOptions<ComponentLike>): string {
  return cell.content
    .map((block) => (block.type === "paragraph" || block.type === "heading" ? inlineMd(block.content ?? [], options, true) : ""))
    .filter((t) => t.length > 0)
    .join(" ");
}

type Token = { kind: "open"; mark: Mark; text: string } | { kind: "close"; mark: Mark; text: string } | { kind: "text"; text: string };

const MARKDOWN_MARKS = new Set(["bold", "italic", "strike", "code", "link"]);

/** The marks of a text node that Markdown expresses, outermost first, with `code` innermost (code spans hold no markup). */
function expressible(node: TextNode, options: ToMarkdownOptions<ComponentLike>): Mark[] {
  const marks = (node.marks ?? []).filter((m) => MARKDOWN_MARKS.has(m.type) && (m.type !== "link" || linkTarget(m, options) !== null));
  return [...marks.filter((m) => m.type !== "code"), ...marks.filter((m) => m.type === "code")];
}

function linkTarget(mark: LinkMark, options: ToMarkdownOptions<ComponentLike>): string | null {
  if (mark.attrs.kind === "internal") {
    const query = typeof mark.attrs.query === "string" && mark.attrs.query.length > 0 ? mark.attrs.query : null;
    const anchor = typeof mark.attrs.anchor === "string" && mark.attrs.anchor.length > 0 ? mark.attrs.anchor : null;
    if (options.internalLinks === "ref") {
      // A query has no key-link form (a plan key may hold '?'), so it stays an id link.
      if (query === null) {
        const key = options.keyOf?.(mark.attrs.ref.id);
        if (key !== undefined && isLinkableKey(key)) return KEY_LINK_PREFIX + key + (anchor !== null ? `#${anchor}` : "");
      }
      return INTERNAL_LINK_SCHEME + mark.attrs.ref.id + (query !== null ? `?${query}` : "") + (anchor !== null ? `#${anchor}` : "");
    }
    const url = mark.attrs.url !== undefined ? mark.attrs.url : (mark.attrs.ref.sys?.url ?? null);
    return url !== null && isSafeHref(url) ? url : null;
  }
  return isSafeHref(mark.attrs.href) ? mark.attrs.href : null;
}

function inlineMd(nodes: readonly InlineNode[], options: ToMarkdownOptions<ComponentLike>, inTable: boolean): string {
  const tokens: Token[] = [];
  const open: Mark[] = [];
  const closeTo = (keep: number) => {
    while (open.length > keep) {
      const mark = open.pop()!;
      tokens.push({ kind: "close", mark, text: "" });
    }
  };
  // Whitespace at the end of a text node waits: it goes outside the marks that close after it, so "**bold **" never
  // happens (a closing delimiter can't follow whitespace).
  let pending = "";
  const flush = () => {
    if (pending.length > 0) tokens.push({ kind: "text", text: pending });
    pending = "";
  };
  for (const node of nodes) {
    if (node.type === "hardBreak") {
      closeTo(0);
      flush();
      tokens.push({ kind: "text", text: "\\\n" });
      continue;
    }
    if (options.warnings !== undefined && !options.warnings.includes("newTab") && (node.marks ?? []).some((m) => m.type === "link" && m.attrs.newTab === true)) {
      options.warnings.push("newTab");
    }
    const marks = expressible(node, options);
    const only = marks.length === 1 && marks[0]!.type === "link" ? linkTarget(marks[0] as LinkMark, options) : null;
    if (only !== null && node.text === only && !(marks[0] as LinkMark).attrs.title && new RegExp(`^[a-zA-Z][a-zA-Z0-9+.-]{1,31}:[^${SPACE_CLASS}<>]*$`).test(only)) {
      // A link whose text is its URL is an autolink.
      closeTo(0);
      flush();
      tokens.push({ kind: "text", text: `<${only}>` });
      continue;
    }
    let keep = 0;
    while (keep < open.length && keep < marks.length && JSON.stringify(open[keep]) === JSON.stringify(marks[keep])) keep++;
    const isCode = marks.some((m) => m.type === "code");
    const lead = isCode ? "" : node.text.slice(0, leadingSpace(node.text));
    const trail = isCode || lead.length === node.text.length ? "" : node.text.slice(lead.length + trim(node.text.slice(lead.length)).length);
    const core = node.text.slice(lead.length, node.text.length - trail.length);
    closeTo(keep);
    flush();
    if (lead.length > 0) tokens.push({ kind: "text", text: lead });
    if (core.length === 0) continue;
    for (const mark of marks.slice(keep)) {
      tokens.push({ kind: "open", mark, text: "" });
      open.push(mark);
    }
    tokens.push({ kind: "text", text: isCode ? codeSpan(core) : escapeMd(core, inTable) });
    pending = trail;
  }
  closeTo(0);
  flush();
  // Delimiters: `**` bold, `~~` strike, `*` italic (or `_` beside another `*`), links as [text](href "title").
  tokens.forEach((token, i) => {
    if (token.kind === "text") return;
    switch (token.mark.type) {
      case "bold":
        token.text = "**";
        break;
      case "strike":
        token.text = "~~";
        break;
      case "code":
        token.text = "";
        break;
      case "link": {
        if (token.kind === "open") {
          token.text = "[";
        } else {
          const href = linkTarget(token.mark, options)!;
          const destination = /[()<>]/.test(href) || [...href].some(isMarkdownSpace) ? `<${href}>` : href;
          const title = token.mark.attrs.title ? ` "${token.mark.attrs.title.replace(/["\\]/g, "\\$&")}"` : "";
          token.text = `](${destination}${title})`;
        }
        break;
      }
      case "italic": {
        if (token.kind === "open") {
          const before = i > 0 ? tokens[i - 1]!.text : "";
          const close = tokens.findIndex((t, k) => k > i && t.kind === "close" && t.mark === token.mark);
          const after = close >= 0 && close + 1 < tokens.length ? tokens[close + 1]! : null;
          const star = before.endsWith("*") || (after !== null && after.kind !== "text" && after.mark.type === "bold") || (after?.text.startsWith("*") ?? false);
          token.text = star ? "_" : "*";
          if (close >= 0) tokens[close]!.text = token.text;
        }
        break;
      }
      default:
        token.text = "";
    }
  });
  return tokens.map((t) => t.text).join("");
}

function codeSpan(code: string): string {
  let fence = "`";
  while (code.includes(fence)) fence += "`";
  const pad = code.startsWith("`") || code.endsWith("`") || (code.startsWith(" ") && code.endsWith(" ") && trim(code).length > 0) ? " " : "";
  return `${fence}${pad}${code}${pad}${fence}`;
}

/** Escapes text so it reads back as itself: markup characters, and what would start a block at the start of a line. */
const LINE_START_MARKER = new RegExp(`^([${SPACE_CLASS}]*)([#>+=-])`);
const LINE_START_NUMBER = new RegExp(`^([${SPACE_CLASS}]*\\d+)([.)])`);
const LINE_START_DIRECTIVE = new RegExp(`^([${SPACE_CLASS}]*)(:::)`);

function escapeMd(text: string, inTable: boolean): string {
  let out = "";
  for (let i = 0; i < text.length; i++) {
    const ch = text[i]!;
    const before = i > 0 ? text[i - 1]! : "";
    const after = i + 1 < text.length ? text[i + 1]! : "";
    if ("\\`*[]<~".includes(ch) || (ch === "|" && inTable) || (ch === "!" && after === "[")) {
      out += `\\${ch}`;
    } else if (ch === "_" && !(/[\p{L}\p{N}]/u.test(before) && /[\p{L}\p{N}]/u.test(after))) {
      out += "\\_";
    } else {
      out += ch;
    }
  }
  // At the start of a line: what would start a heading, quote, list or rule.
  return out.replace(LINE_START_MARKER, "$1\\$2").replace(LINE_START_NUMBER, "$1\\$2").replace(LINE_START_DIRECTIVE, "$1\\$2");
}
