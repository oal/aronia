// The stored document in and out of the editor (docs/spec/13-admin.md#rich-text). The editor's schema is the format
// (schema.ts), so this is no converter: on the way in, a node with attributes remembers which ones it had
// (`storedAttrs`), the empty document becomes one empty paragraph (an editor needs a text block), and a heading without
// a paragraph after it gets an empty paragraph to write in; on the way out, an attribute the stored node didn't have is
// left out while it holds its default, and empty paragraphs (the editor's writing space) are never stored: a document
// with no other content is the empty document. ProseMirror itself puts a text node's marks in the schema's order and
// joins neighbouring text nodes with the same marks; the round-trip test over tests/fixtures/richtext names both.
//
// `reduce` keeps what a field allows (a stored document older than the field's restriction, pasted Markdown); pasted
// HTML is reduced by the schema itself. Nothing here decides a rule: the core checks every write.
import type { Node as PMNode, Schema } from "@tiptap/pm/model";
import type { JsonValue } from "@aronia-cms/client";
import { fromMarkdown, MarkdownTooLargeError, type MarkdownDocument } from "@aronia-cms/richtext";
import { canonical, isObject, type JsonObject } from "../../model/diff.js";
import { identityOf } from "../../model/patch.js";
import { REQUIRED_ATTRS, TRACKED_NODES, type Allowed } from "./schema.js";

const TRACKED = new Set<string>(TRACKED_NODES);

/** The empty document (a field's default). */
export function emptyDoc(): JsonObject {
  return { type: "doc", attrs: { schemaVersion: 1 }, content: [] };
}

function nodesOf(value: JsonValue | undefined): JsonValue[] {
  return Array.isArray(value) ? value : [];
}

/** A stored node as the editor loads it: attributes it has remembered by name. */
function intoEditor(node: JsonValue): JsonValue {
  if (!isObject(node)) return node;
  const out: JsonObject = { ...node };
  const type = typeof node["type"] === "string" ? node["type"] : "";
  if (TRACKED.has(type) && isObject(node["attrs"])) out["attrs"] = { ...node["attrs"], storedAttrs: Object.keys(node["attrs"]) };
  else if (TRACKED.has(type) && node["attrs"] === undefined) out["attrs"] = { storedAttrs: null };
  if (Array.isArray(node["content"])) out["content"] = node["content"].map(intoEditor);
  return out;
}

/**
 * Empty paragraphs after a heading when what follows isn't a paragraph (another heading, a list, a quote, a code block,
 * a rule, a table, a component, or the end), so a heading always has a paragraph to type under it; never stored.
 */
function withWritingSlots(content: JsonValue[]): JsonValue[] {
  const out: JsonValue[] = [];
  for (let index = 0; index < content.length; index++) {
    const node = content[index];
    if (node === undefined) continue;
    out.push(node);
    if (!isObject(node) || node["type"] !== "heading") continue;
    const next = content[index + 1];
    if (!isObject(next) || next["type"] !== "paragraph") out.push({ type: "paragraph" });
  }
  return out;
}

/** The stored document as the editor's content (JSON the schema reads). */
export function toEditorJson(doc: JsonValue | undefined): JsonObject {
  const content = isObject(doc) ? nodesOf(doc["content"]) : [];
  return { type: "doc", content: content.length > 0 ? withWritingSlots(content.map(intoEditor)) : [{ type: "paragraph" }] };
}

/** The stored document, loaded into the schema (throws when it holds a node the schema doesn't have: reduce first). */
export function toEditorNode(schema: Schema, doc: JsonValue | undefined): PMNode {
  return schema.nodeFromJSON(toEditorJson(doc));
}

function sameValue(a: unknown, b: unknown): boolean {
  if (a === b) return true;
  if (Array.isArray(a) && Array.isArray(b)) return a.length === b.length && a.every((x, i) => sameValue(x, b[i]));
  return false;
}

/** Attributes as stored: undefined ones left out; a tracked node's defaults left out unless the stored node had them. */
function attrsOut(node: PMNode): JsonObject | undefined {
  const type = node.type;
  const attrs = node.attrs as { [key: string]: unknown };
  const names = Object.keys(type.spec.attrs ?? {}).filter((k) => k !== "storedAttrs");
  if (names.length === 0) return undefined;
  const tracked = TRACKED.has(type.name);
  const stored = tracked && Array.isArray(attrs["storedAttrs"]) ? (attrs["storedAttrs"] as string[]) : null;
  const required = REQUIRED_ATTRS[type.name] ?? [];
  const out: JsonObject = {};
  for (const name of names) {
    const value = attrs[name];
    if (value === undefined) continue;
    if (tracked) {
      const fallback = (type.spec.attrs?.[name] as { default?: unknown } | undefined)?.default;
      if (!required.includes(name) && !stored?.includes(name) && sameValue(value, fallback)) continue;
    }
    out[name] = value as JsonValue;
  }
  if (Object.keys(out).length > 0) return out;
  return stored !== null ? {} : undefined;
}

/** Serialized nodes kept by ProseMirror node identity: a node is immutable, and an edit replaces only the nodes it touched. */
const serializedNodes = new WeakMap<PMNode, JsonObject>();

function nodeOut(node: PMNode): JsonObject {
  const cached = serializedNodes.get(node);
  if (cached !== undefined) return cached;
  const out = nodeJson(node);
  serializedNodes.set(node, out);
  return out;
}

function nodeJson(node: PMNode): JsonObject {
  if (node.isText) {
    const out: JsonObject = { type: "text", text: node.text ?? "" };
    if (node.marks.length > 0) {
      out["marks"] = node.marks.map((mark) => {
        const m: JsonObject = { type: mark.type.name };
        const attrs: JsonObject = {};
        for (const [k, v] of Object.entries(mark.attrs as { [key: string]: unknown })) if (v !== undefined && !(k === "newTab" && v === false)) attrs[k] = v as JsonValue;
        if (Object.keys(attrs).length > 0) m["attrs"] = attrs;
        return m;
      });
    }
    return out;
  }
  const out: JsonObject = { type: node.type.name };
  const attrs = attrsOut(node);
  if (attrs !== undefined) out["attrs"] = attrs;
  if (node.childCount > 0) {
    const content: JsonValue[] = [];
    node.forEach((child) => content.push(nodeOut(child)));
    out["content"] = content;
  }
  return out;
}

/** The editor's document as the stored format (`{ type: "doc", attrs: { schemaVersion: 1 }, content }`). */
export function fromEditorNode(doc: PMNode): JsonObject {
  const content: JsonValue[] = [];
  doc.forEach((child) => {
    // Empty paragraphs are the editor's writing space (under headings), not the stored document's.
    if (child.type.name !== "paragraph" || child.childCount > 0) content.push(nodeOut(child));
  });
  if (content.length === 0) return emptyDoc();
  return { type: "doc", attrs: { schemaVersion: 1 }, content };
}

/**
 * A document as what it is, for telling whether a value from outside is the one the editor holds: loaded into the
 * schema and back (so mark order and attributes are the editor's), then by identity (`identityOf`: a link's target by
 * its id, not the title a read expands).
 */
export function identityKey(schema: Schema, doc: JsonValue | undefined, allowed: Allowed): string {
  try {
    return canonical(identityOf(fromEditorNode(toEditorNode(schema, reduce(doc, allowed)))));
  } catch {
    return canonical(identityOf(doc ?? null));
  }
}

const textOf = (text: string): JsonObject => ({ type: "text", text });

/** A node's blocks when its own type isn't allowed: a heading or code block as a paragraph, a list or a quote unwrapped. */
function reduceBlock(node: JsonObject, allowed: Allowed, out: JsonValue[]): void {
  const type = typeof node["type"] === "string" ? node["type"] : "";
  const children = nodesOf(node["content"]);
  switch (type) {
    case "paragraph":
      out.push(reduceInline(node, allowed));
      return;
    case "heading":
    case "codeBlock":
      out.push(allowed.nodes.has(type) ? reduceInline(node, allowed) : reduceInline({ type: "paragraph", content: children }, allowed));
      return;
    case "horizontalRule":
      if (allowed.nodes.has(type)) out.push(node);
      return;
    case "bulletList":
    case "orderedList":
      if (allowed.nodes.has(type)) {
        out.push({ ...node, content: children.map((item) => (isObject(item) ? { ...item, content: reduceBlocks(nodesOf(item["content"]), allowed) } : item)) });
      } else {
        for (const item of children) if (isObject(item)) out.push(...reduceBlocks(nodesOf(item["content"]), allowed));
      }
      return;
    case "blockquote":
      if (allowed.nodes.has(type)) out.push({ ...node, content: reduceBlocks(children, allowed) });
      else out.push(...reduceBlocks(children, allowed));
      return;
    case "table":
      if (allowed.nodes.has(type)) {
        out.push({
          ...node,
          content: children.map((row) =>
            isObject(row) ? { ...row, content: nodesOf(row["content"]).map((cell) => (isObject(cell) ? { ...cell, content: reduceBlocks(nodesOf(cell["content"]), allowed) } : cell)) } : row,
          ),
        });
      } else {
        for (const row of children) for (const cell of isObject(row) ? nodesOf(row["content"]) : []) if (isObject(cell)) out.push(...reduceBlocks(nodesOf(cell["content"]), allowed));
      }
      return;
    default:
      // A node the format doesn't have: its text, if any, as a paragraph.
      if (children.length > 0) out.push(reduceInline({ type: "paragraph", content: children }, allowed));
  }
}

function reduceBlocks(nodes: readonly JsonValue[], allowed: Allowed): JsonValue[] {
  const out: JsonValue[] = [];
  for (const node of nodes) if (isObject(node)) reduceBlock(node, allowed, out);
  // A list item or a cell needs a block: an empty paragraph where everything went.
  return out.length > 0 ? out : [{ type: "paragraph" }];
}

/** A text block's inline content with the marks and hard breaks the field allows (a hard break otherwise a space). */
function reduceInline(node: JsonObject, allowed: Allowed): JsonObject {
  const content: JsonValue[] = [];
  for (const child of nodesOf(node["content"])) {
    if (!isObject(child)) continue;
    if (child["type"] === "hardBreak") {
      content.push(allowed.nodes.has("hardBreak") ? child : textOf(" "));
    } else if (child["type"] === "text" && typeof child["text"] === "string" && child["text"].length > 0) {
      const marks = nodesOf(child["marks"]).filter((m) => isObject(m) && typeof m["type"] === "string" && allowed.marks.has(m["type"]));
      const { marks: _dropped, ...rest } = child;
      content.push(marks.length > 0 ? { ...rest, marks } : rest);
    }
  }
  const { content: _old, ...rest } = node;
  return content.length > 0 ? { ...rest, content } : rest;
}

/**
 * The document with only what the field allows: disallowed blocks become paragraphs or are unwrapped, disallowed marks
 * go, components of types the field doesn't allow go. Allowed content comes back as it was.
 */
export function reduce(doc: JsonValue | undefined, allowed: Allowed): JsonObject {
  if (!isObject(doc)) return emptyDoc();
  const out: JsonValue[] = [];
  for (const node of nodesOf(doc["content"])) {
    if (!isObject(node)) continue;
    if (node["type"] === "component") {
      const attrs = isObject(node["attrs"]) ? node["attrs"] : {};
      if (typeof attrs["componentType"] === "string" && allowed.components.includes(attrs["componentType"])) out.push(node);
      continue;
    }
    reduceBlock(node, allowed, out);
  }
  return { ...doc, content: out };
}

/** What a field's editor knows of the model for a directive's component: its defaults and where its body goes. */
export interface ComponentShape {
  defaults(type: string): JsonObject;
  /** The component type's first rich-text field, which a directive's body goes into (as the core does). */
  bodyField(type: string): string | null;
}

/** Markdown read into the stored format for a field: directives as components (with keys), reduced to what it allows. */
export function markdownToDoc(text: string, allowed: Allowed, shape: ComponentShape, newKey: () => string, taken: ReadonlySet<string>): JsonObject | null {
  let parsed: MarkdownDocument;
  try {
    parsed = fromMarkdown(text).doc;
  } catch (error) {
    if (error instanceof MarkdownTooLargeError) return null;
    throw error;
  }
  const keys = new Set(taken);
  const content: JsonValue[] = [];
  for (const node of parsed.content) {
    if (node.type !== "component") {
      content.push(node as unknown as JsonValue);
      continue;
    }
    const { key, componentType, fields, body } = node.attrs;
    const fresh = key && !keys.has(key) ? key : newKey();
    keys.add(fresh);
    const values: JsonObject = { ...shape.defaults(componentType), ...fields };
    const target = body ? shape.bodyField(componentType) : null;
    if (body && target) values[target] = body as unknown as JsonValue;
    content.push({ type: "component", attrs: { key: fresh, componentType, fields: values } });
  }
  return reduce({ type: "doc", attrs: { schemaVersion: 1 }, content }, allowed);
}

/**
 * Whether pasted plain text reads as Markdown: a block marker at a line's start (a heading, a list item, a quote, a
 * fence or a directive, a table row, a thematic break), or inline emphasis, strikethrough, code or a link on a line.
 *
 * A hand-written scan, linear in the text (pasted text is anyone's): every line is read once for its block marker
 * (a bounded prefix and its end), and once left to right for inline marks, where each look-ahead stops at the next
 * delimiter of its kind and the scan carries on from there, so no character is passed over twice by the same rule.
 */
export function looksLikeMarkdown(text: string): boolean {
  let start = 0;
  while (start <= text.length) {
    let end = text.indexOf("\n", start);
    if (end < 0) end = text.length;
    const line = text.slice(start, end);
    if (blockMarker(line) || inlineMarker(line)) return true;
    start = end + 1;
  }
  return false;
}

const isBlank = (c: string | undefined): boolean => c === " " || c === "\t";

/** A line's own end without trailing spaces and tabs. */
function trimmedEnd(line: string): number {
  let end = line.length;
  while (end > 0 && isBlank(line[end - 1])) end--;
  return end;
}

/** A block marker after up to three spaces. */
function blockMarker(line: string): boolean {
  let i = 0;
  while (i < 3 && line[i] === " ") i++;
  const c = line[i];
  if (c === undefined) return false;
  if (c === ">") return true;
  const three = line.slice(i, i + 3);
  if (three === "```" || three === "~~~" || three === ":::") return true;
  if (c === "#") {
    let j = i;
    while (j < line.length && j - i < 7 && line[j] === "#") j++;
    return j - i <= 6 && (j === line.length || isBlank(line[j]));
  }
  const end = trimmedEnd(line);
  // A thematic break: three or more of one of -, *, _ and nothing else.
  if ((c === "-" || c === "*" || c === "_") && end - i >= 3) {
    let j = i;
    while (j < end && line[j] === c) j++;
    if (j === end) return true;
  }
  // A list item: a bullet or a number of up to nine digits with . or ), blanks, then text.
  let j = i;
  if (c === "-" || c === "*" || c === "+") j = i + 1;
  else {
    while (j < line.length && j - i < 10 && line[j]! >= "0" && line[j]! <= "9") j++;
    if (j === i || j - i > 9 || (line[j] !== "." && line[j] !== ")")) j = -1;
    else j++;
  }
  if (j > 0 && isBlank(line[j])) {
    while (isBlank(line[j])) j++;
    if (j < line.length) return true;
  }
  // A table row: | at the start and at the end.
  return c === "|" && end - i >= 2 && line[end - 1] === "|";
}

/** Emphasis (`**`, `__`), strikethrough (`~~`), code or a link somewhere on the line. */
function inlineMarker(line: string): boolean {
  return pairedRuns(line, "*") || pairedRuns(line, "_") || pairedRuns(line, "~") || codeSpan(line) || link(line);
}

/** Two runs of at least two `c` with text between them that has no `c` (`**bold**`). */
function pairedRuns(line: string, c: string): boolean {
  let open = false;
  let i = 0;
  while (i < line.length) {
    if (line[i] !== c) {
      i++;
      continue;
    }
    let j = i;
    while (j < line.length && line[j] === c) j++;
    // This run closes an opened one when text came between (runs are adjacent otherwise, as j moved past i's run).
    if (open && j - i >= 2 && i > 0 && line[i - 1] !== c) return true;
    open = j - i >= 2 && j < line.length;
    i = j;
  }
  return false;
}

/** A backtick, text without one, a backtick. */
function codeSpan(line: string): boolean {
  const first = line.indexOf("`");
  if (first < 0) return false;
  let i = first;
  while (i >= 0) {
    const next = line.indexOf("`", i + 1);
    if (next < 0) return false;
    if (next > i + 1) return true;
    i = next;
  }
  return false;
}

/** `[text](url)` or `[text](url "title")`: text without brackets, a URL without brackets, parentheses or blanks. */
function link(line: string): boolean {
  let open = -1;
  let i = 0;
  while (i < line.length) {
    const c = line[i];
    if (c === "[") {
      open = i;
      i++;
      continue;
    }
    if (c !== "]") {
      i++;
      continue;
    }
    const opened = open;
    open = -1;
    if (opened < 0 || opened === i - 1 || line[i + 1] !== "(") {
      i++;
      continue;
    }
    // The URL: up to the first character it can't hold; the scan carries on from there.
    let j = i + 2;
    while (j < line.length && !"()[] \t".includes(line[j]!) && line[j] !== '"') j++;
    if (j === i + 2) {
      i = j;
      continue;
    }
    if (line[j] === ")") return true;
    if (isBlank(line[j])) {
      let k = j;
      while (isBlank(line[k])) k++;
      if (line[k] === '"') {
        const close = line.indexOf('"', k + 1);
        if (close > 0 && line[close + 1] === ")") return true;
        // On from the quote: a later attempt's title search starts at a later quote, so the searches never overlap.
        i = k + 1;
        continue;
      }
      i = k;
      continue;
    }
    i = j;
  }
  return false;
}

/** Whether pasted HTML has structure worth keeping (a web page, a word processor), rather than only styled text. */
export function hasStructure(html: string): boolean {
  return /data-pm-slice|<(?:p|h[1-6]|ul|ol|li|strong|b|em|i|u|s|a|table|blockquote|pre|code|br|sub|sup)[\s>/]/i.test(html);
}

/** The attribute pasted HTML's `style` is read from. */
export const PASTED_STYLE = "data-rt-style";

/**
 * Pasted HTML with each tag's `style` under another name. The page's CSP refuses a `style` attribute even in a document
 * that is only parsed, so the browser drops it with an error, and a word processor's bold (a style, there) went with it.
 * An attribute's value and the text between tags are left as they are. Linear: each part of a tag is read once.
 */
export function withStylesRenamed(html: string): string {
  const open = /<[a-z]/gi;
  const part = /=\s*(?:"[^"]*"|'[^']*')|\sstyle(?=\s*=)|>/gi;
  let out = "";
  let done = 0;
  while (open.exec(html)) {
    part.lastIndex = open.lastIndex;
    let found = part.exec(html);
    for (; found && found[0] !== ">"; found = part.exec(html)) {
      if (found[0].startsWith("=")) continue;
      out += `${html.slice(done, found.index + 1)}${PASTED_STYLE}`;
      done = part.lastIndex;
    }
    // A tag that never ends is the last one.
    if (!found) break;
    open.lastIndex = part.lastIndex;
  }
  return out + html.slice(done);
}

/** One property of a pasted element's style, in lower case ("" when it has none). */
export function pastedStyle(el: HTMLElement, property: string): string {
  for (const part of (el.getAttribute(PASTED_STYLE) ?? "").split(";")) {
    const colon = part.indexOf(":");
    if (colon > 0 && part.slice(0, colon).trim().toLowerCase() === property) return part.slice(colon + 1).trim().toLowerCase();
  }
  return "";
}
