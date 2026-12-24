import type {
  BlockNode,
  ComponentLike,
  ComponentNode,
  InlineNode,
  Mark,
  RichText,
  TableCellAttrs,
  TableCellNode,
  TableHeaderNode,
} from "./types.js";
import { isMarkdownSpace } from "./space.js";

/** Renders one embedded component to HTML. The returned string is inserted as is. */
export type ComponentHtmlRenderer<C extends ComponentLike> = (node: ComponentNode<C>) => string;

/**
 * Where internal links go on a site with a host per locale: the page's locale and the site's origin per locale
 * (`cms.site()`'s `origins`). A link whose URL is in another locale (`ref.sys.locale`) is made absolute on that
 * locale's origin; without it, links keep the URL as the Query API returns it.
 */
export interface LinkOrigins {
  readonly locale: string;
  readonly origins: Readonly<Record<string, string>>;
}

export interface ToHtmlOptions<C extends ComponentLike = never> {
  /**
   * Renderers for embedded components, by component type. A component without a renderer renders nothing.
   */
  components?: { [K in C["type"]]?: ComponentHtmlRenderer<Extract<C, { type: K }>> };
  /** The page's locale and the site's origins, for internal links into another locale's origin (`LinkOrigins`). */
  links?: LinkOrigins;
}

// The links option of the toHtml call in progress (rendering is synchronous; a nested call restores it).
let currentLinks: LinkOrigins | undefined;

const SAFE_SCHEMES = ["https:", "http:", "mailto:", "tel:"];

/**
 * Renders a document to an HTML string. Pure string building with no DOM, so it runs on every runtime.
 *
 * Rich text is validated when it is saved, so this only escapes. As a second line of defence, a link whose href
 * has an unsafe scheme renders as plain text.
 */
export function toHtml<C extends ComponentLike = never>(doc: RichText<C>, options: ToHtmlOptions<C> = {}): string {
  const previous = currentLinks;
  currentLinks = options.links;
  try {
    let html = "";
    for (const node of doc.content) {
      html += node.type === "component" ? component(node as ComponentNode<C>, options) : block(node as BlockNode);
    }
    return html;
  } finally {
    currentLinks = previous;
  }
}

function component<C extends ComponentLike>(node: ComponentNode<C>, options: ToHtmlOptions<C>): string {
  const renderers = options.components as Record<string, ComponentHtmlRenderer<C> | undefined> | undefined;
  const type = node.attrs.componentType;
  // An own renderer only: a type called "constructor" isn't Object's.
  const render = renderers !== undefined && Object.hasOwn(renderers, type) ? renderers[type] : undefined;
  // A shared component past what an entry's read expands is left as stored, without fields: it renders nothing.
  return render && node.attrs.fields ? render(node) : "";
}

function block(node: BlockNode): string {
  switch (node.type) {
    case "paragraph":
      return `<p>${inlines(node.content)}</p>`;
    case "heading": {
      const level = headingLevel(node);
      if (level === null) return "";
      const id = node.attrs.id ? ` id="${escapeAttr(node.attrs.id)}"` : "";
      return `<h${level}${id}>${inlines(node.content)}</h${level}>`;
    }
    case "bulletList":
      return `<ul>${node.content.map((item) => `<li>${blocks(item.content)}</li>`).join("")}</ul>`;
    case "orderedList": {
      const start = wholeNumber(node.attrs?.start);
      const startAttr = start !== null && start !== 1 ? ` start="${start}"` : "";
      return `<ol${startAttr}>${node.content.map((item) => `<li>${blocks(item.content)}</li>`).join("")}</ol>`;
    }
    case "blockquote":
      return `<blockquote>${blocks(node.content)}</blockquote>`;
    case "codeBlock": {
      const language = node.attrs?.language;
      const cls = language ? ` class="language-${escapeAttr(language)}"` : "";
      const code = (node.content ?? []).map((t) => escapeText(t.text)).join("");
      return `<pre><code${cls}>${code}</code></pre>`;
    }
    case "horizontalRule":
      return "<hr>";
    case "table":
      return `<table><tbody>${node.content
        .map((row) => `<tr>${row.content.map(cell).join("")}</tr>`)
        .join("")}</tbody></table>`;
  }
}

function blocks(nodes: BlockNode[]): string {
  return nodes.map(block).join("");
}

function cell(node: TableHeaderNode | TableCellNode): string {
  const tag = node.type === "tableHeader" ? "th" : "td";
  return `<${tag}${cellAttrs(node.attrs)}>${blocks(node.content)}</${tag}>`;
}

function cellAttrs(attrs: TableCellAttrs | undefined): string {
  let out = "";
  const colspan = wholeNumber(attrs?.colspan);
  const rowspan = wholeNumber(attrs?.rowspan);
  if (colspan !== null && colspan !== 1) out += ` colspan="${colspan}"`;
  if (rowspan !== null && rowspan !== 1) out += ` rowspan="${rowspan}"`;
  return out;
}

/** A numeric attribute as markup may have it: a whole number (32 bits, as the host's), else null. */
export function wholeNumber(value: unknown): number | null {
  return typeof value === "number" && Number.isInteger(value) && Math.abs(value) <= 0x7fffffff ? value : null;
}

/** A heading's level, 1 to 6, or null for one there is no element for (which renders nothing). */
export function headingLevel(node: { readonly attrs: { readonly level: unknown } }): number | null {
  const level = wholeNumber(node.attrs.level);
  return level !== null && level >= 1 && level <= 6 ? level : null;
}

function inlines(nodes: InlineNode[] | undefined): string {
  if (!nodes) return "";
  return nodes.map(inline).join("");
}

function inline(node: InlineNode): string {
  if (node.type === "hardBreak") return "<br>";
  let html = escapeText(node.text);
  // The first mark is the outermost element.
  const marks = node.marks ?? [];
  for (let i = marks.length - 1; i >= 0; i--) {
    html = wrap(marks[i]!, html);
  }
  return html;
}

function wrap(mark: Mark, inner: string): string {
  switch (mark.type) {
    case "bold":
      return `<strong>${inner}</strong>`;
    case "italic":
      return `<em>${inner}</em>`;
    case "underline":
      return `<u>${inner}</u>`;
    case "strike":
      return `<s>${inner}</s>`;
    case "code":
      return `<code>${inner}</code>`;
    case "subscript":
      return `<sub>${inner}</sub>`;
    case "superscript":
      return `<sup>${inner}</sup>`;
    case "link": {
      const href = linkHref(mark, currentLinks);
      if (href === null) return inner;
      const newTab = mark.attrs.newTab === true ? ' target="_blank" rel="noopener"' : "";
      const title = mark.attrs.title ? ` title="${escapeAttr(mark.attrs.title)}"` : "";
      return `<a href="${escapeAttr(href)}"${newTab}${title}>${inner}</a>`;
    }
  }
}

/**
 * The URL a link mark points to, or null when it can't be rendered as a link. With `links`, an internal link whose URL
 * is in another locale than the page's goes to that locale's origin (a host per locale).
 */
export function linkHref(mark: Extract<Mark, { type: "link" }>, links?: LinkOrigins): string | null {
  const href =
    mark.attrs.kind === "internal"
      ? mark.attrs.url !== undefined
        ? mark.attrs.url
        : (mark.attrs.ref.sys?.url ?? null)
      : mark.attrs.href;
  if (href === null || !isSafeHref(href)) return null;
  if (mark.attrs.kind !== "internal" || links === undefined || !href.startsWith("/")) return href;
  const locale = mark.attrs.ref.sys?.locale;
  const origin = locale !== null && locale !== undefined && locale !== links.locale ? links.origins[locale] : undefined;
  return origin === undefined || origin === links.origins[links.locale] ? href : origin.replace(/\/+$/, "") + href;
}

/**
 * True for `https`, `http`, `mailto` and `tel` URLs and for relative paths: the rule the server's validator applies
 * (RichTextValidator.IsSafeHref), so `fromMarkdown` makes the same links the server's Markdown conversion does. What a
 * browser would read as something else than it looks like is neither: it takes `\\` for `/` (so `/\\host` is another
 * host) and drops tabs and line breaks. tests/fixtures/links/cases.json holds both.
 */
export function isSafeHref(href: string): boolean {
  let start = 0;
  let end = href.length;
  while (start < end && isMarkdownSpace(href[start]!)) start++;
  while (end > start && isMarkdownSpace(href[end - 1]!)) end--;
  const trimmed = href.slice(start, end);
  // Browsers skip control characters before an address.
  if (trimmed.length === 0 || trimmed.charCodeAt(0) < 0x20) return false;
  if (trimmed.startsWith("/") || trimmed.startsWith("\\")) {
    const [first, second, third] = trimmed.replace(/[\t\n\r]/g, "");
    if (second !== "/" && second !== "\\") return true;
    // Protocol-relative (//host/…): https, when a host follows and no \ hides it.
    return first === "/" && second === "/" && third !== undefined && third !== "/" && third !== "\\";
  }
  if (trimmed.startsWith("#") || trimmed.startsWith("?")) return true;
  const colon = trimmed.indexOf(":");
  if (colon < 0) return true;
  return SAFE_SCHEMES.includes(trimmed.slice(0, colon + 1).toLowerCase());
}

/** Escapes text content for HTML. */
export function escapeText(value: string): string {
  return value.replace(/[&<>]/g, (c) => (c === "&" ? "&amp;" : c === "<" ? "&lt;" : "&gt;"));
}

/** Escapes an attribute value for a double-quoted HTML attribute. */
export function escapeAttr(value: string): string {
  return value.replace(/[&<>"']/g, (c) =>
    c === "&" ? "&amp;" : c === "<" ? "&lt;" : c === ">" ? "&gt;" : c === '"' ? "&quot;" : "&#39;",
  );
}
