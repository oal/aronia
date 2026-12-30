// The rich-text editor's schema (docs/spec/13-admin.md#rich-text, ADR 0007): TipTap's open-source extensions, named as
// Aronia' document format names its nodes and marks, with exactly the attributes the format has, so the editor reads
// and writes the stored document with no converter (convert.ts only leaves out attributes the stored document didn't
// have). The schema holds only what the field allows: the toolbar, the shortcuts, the input rules and pasted HTML then
// can't make anything else. Components are a node of their own at the top level only (the document's content, never
// the `block` group a list item or a quote holds). No styles: nothing here renders a `style` attribute (the page's CSP
// refuses them), and the editor is made with `injectCSS: false` (its base CSS is in styles.css).
import { Extension, Mark, Node, type AnyExtension, type NodeViewRenderer } from "@tiptap/core";
import { Blockquote } from "@tiptap/extension-blockquote";
import { Bold } from "@tiptap/extension-bold";
import { Code } from "@tiptap/extension-code";
import { CodeBlock } from "@tiptap/extension-code-block";
import { Document } from "@tiptap/extension-document";
import { HardBreak } from "@tiptap/extension-hard-break";
import { Heading } from "@tiptap/extension-heading";
import { HorizontalRule } from "@tiptap/extension-horizontal-rule";
import { Italic } from "@tiptap/extension-italic";
import { BulletList, ListItem, ListKeymap, OrderedList } from "@tiptap/extension-list";
import { Paragraph } from "@tiptap/extension-paragraph";
import { Strike } from "@tiptap/extension-strike";
import { Subscript } from "@tiptap/extension-subscript";
import { Superscript } from "@tiptap/extension-superscript";
import { Table, TableCell, TableHeader, TableRow } from "@tiptap/extension-table";
import { Text } from "@tiptap/extension-text";
import { Underline } from "@tiptap/extension-underline";
import { Dropcursor, Gapcursor, Placeholder, UndoRedo } from "@tiptap/extensions";
import { isSafeHref } from "@aronia-cms/richtext";
import type { RichTextAllow } from "../../model/form.js";
import { PASTED_STYLE, pastedStyle } from "./convert.js";

/** The block nodes of the format (what `allow.nodes` names, with `hardBreak`). */
export const BLOCK_NODES = ["paragraph", "heading", "bulletList", "orderedList", "blockquote", "codeBlock", "horizontalRule", "table"] as const;

/** Every mark of the format, in the schema's order (a text node's marks come back in this order). */
export const MARKS = ["link", "bold", "italic", "underline", "strike", "code", "subscript", "superscript"] as const;

export type MarkName = (typeof MARKS)[number];

/**
 * Node types whose attributes have defaults the stored document may leave out: the editor remembers which attributes
 * a loaded node had (`storedAttrs`), so one it didn't have stays left out while it holds its default.
 */
export const TRACKED_NODES = ["heading", "orderedList", "codeBlock", "tableCell", "tableHeader"] as const;

/** Attributes always written (the format requires them). */
export const REQUIRED_ATTRS: { readonly [node: string]: readonly string[] } = { heading: ["level"] };

/** What a field allows, as sets (every node and mark when the field doesn't restrict them). */
export interface Allowed {
  nodes: ReadonlySet<string>;
  marks: ReadonlySet<string>;
  /** The component types the field allows (none: no component node). */
  components: readonly string[];
}

export function allowedOf(allow: RichTextAllow | null, components: readonly string[]): Allowed {
  return {
    nodes: new Set(allow ? allow.nodes : [...BLOCK_NODES, "hardBreak"]),
    marks: new Set(allow ? allow.marks : MARKS),
    components,
  };
}

/** An attribute the editor keeps but never renders into HTML or reads from it (pasted HTML can't set it). */
const hidden = <T,>(fallback: T) => ({ default: fallback, rendered: false, keepOnSplit: false, parseHTML: () => null });

/** Which attributes a loaded node had: kept on the node, never rendered. */
const StoredAttrs = Extension.create({
  name: "aroniaStoredAttrs",
  addGlobalAttributes() {
    return [{ types: [...TRACKED_NODES], attributes: { storedAttrs: hidden<string[] | null>(null) } }];
  },
});

/** A heading's `id` (an anchor), not copied when the heading splits. */
const AroniaHeading = Heading.extend({
  addAttributes() {
    return {
      level: { default: 1, rendered: false },
      id: { default: null, keepOnSplit: false, parseHTML: (el: HTMLElement) => el.getAttribute("id"), renderHTML: (attrs: { id?: string | null }) => (attrs.id ? { id: attrs.id } : {}) },
    };
  },
});

/** The core's limits on these attributes (RichTextValidator): a list's start from 0, a cell's span from 1 to 1000. */
const MAX_INT = 2_147_483_647;
const MAX_SPAN = 1000;

/**
 * A whole number from pasted HTML within the core's limits, else the fallback (the attribute's default): "2.5", "-3",
 * "5000" or "x" never reach a write the core would refuse.
 */
export function wholeNumber(raw: string | null, min: number, max: number, fallback: number): number {
  if (raw === null || !/^\s*\d{1,10}\s*$/.test(raw)) return fallback;
  const value = Number.parseInt(raw, 10);
  return value >= min && value <= max ? value : fallback;
}

/** An ordered list's `start` only (TipTap's `type` isn't in the format). */
const AroniaOrderedList = OrderedList.extend({
  addAttributes() {
    return {
      start: {
        default: 1,
        parseHTML: (el: HTMLElement) => wholeNumber(el.getAttribute("start"), 0, MAX_INT, 1),
        renderHTML: (attrs: { start?: number }) => (attrs.start !== undefined && attrs.start !== 1 ? { start: attrs.start } : {}),
      },
    };
  },
});

/** A code block's `language` (rendered as the class the site's renderers use too). */
const AroniaCodeBlock = CodeBlock.extend({
  addAttributes() {
    return {
      language: {
        default: null,
        parseHTML: (el: HTMLElement) => {
          const code = el.firstElementChild?.tagName === "CODE" ? el.firstElementChild : el;
          const cls = [...code.classList].find((c) => c.startsWith("language-"));
          return cls ? cls.slice("language-".length) : null;
        },
        rendered: false,
      },
    };
  },
  renderHTML({ node }) {
    const language = typeof node.attrs["language"] === "string" ? node.attrs["language"] : null;
    return ["pre", ["code", language ? { class: `language-${language}` } : {}, 0]];
  },
});

/** A cell's span and widths (`data-colwidth` in HTML), never TipTap's `align` (a `style`). */
function cellAttributes() {
  return {
    colspan: { default: 1, parseHTML: (el: HTMLElement) => wholeNumber(el.getAttribute("colspan"), 1, MAX_SPAN, 1), renderHTML: (a: { colspan?: number }) => (a.colspan && a.colspan !== 1 ? { colspan: a.colspan } : {}) },
    rowspan: { default: 1, parseHTML: (el: HTMLElement) => wholeNumber(el.getAttribute("rowspan"), 1, MAX_SPAN, 1), renderHTML: (a: { rowspan?: number }) => (a.rowspan && a.rowspan !== 1 ? { rowspan: a.rowspan } : {}) },
    colwidth: {
      default: null,
      parseHTML: (el: HTMLElement) => {
        const raw = el.getAttribute("data-colwidth");
        const widths = raw ? raw.split(",").map((w) => Number.parseInt(w, 10)) : [];
        return widths.length > 0 && widths.every((w) => Number.isFinite(w)) ? widths : null;
      },
      renderHTML: (a: { colwidth?: number[] | null }) => (a.colwidth ? { "data-colwidth": a.colwidth.join(",") } : {}),
    },
  };
}

const AroniaTableCell = TableCell.extend({ addAttributes: cellAttributes });
const AroniaTableHeader = TableHeader.extend({ addAttributes: cellAttributes });

/** A table without TipTap's column group and `style` (the format keeps widths on the cells). */
const AroniaTable = Table.extend({
  addAttributes() {
    return {};
  },
  renderHTML() {
    return ["table", ["tbody", 0]];
  },
}).configure({ resizable: false });

/**
 * A mark a word processor writes as a style (`withStylesRenamed` keeps it readable). The element may be a paragraph too,
 * so its other rules are read after this one.
 */
const styled = (holds: (el: HTMLElement) => boolean) => ({ tag: `[${PASTED_STYLE}]`, consuming: false, getAttrs: (el: HTMLElement) => (holds(el) ? null : (false as const)) });
/** Not in a link, whose underline is only how links look there. */
const decorated = (line: string) => styled((el) => el.closest("a") === null && `${pastedStyle(el, "text-decoration")} ${pastedStyle(el, "text-decoration-line")}`.includes(line));

/** Bold. Google Docs wraps what it copies in a `<b>` of normal weight, which isn't bold. */
const AroniaBold = Bold.extend({
  parseHTML() {
    return [{ tag: "strong" }, { tag: "b", getAttrs: (el: HTMLElement) => (/^(normal|400)$/.test(pastedStyle(el, "font-weight")) ? false : null) }, styled((el) => el.tagName !== "B" && /^(bold|bolder|[6-9]00)$/.test(pastedStyle(el, "font-weight")))];
  },
});
const AroniaItalic = Italic.extend({
  parseHTML() {
    return [...(this.parent?.() ?? []), styled((el) => /^(italic|oblique)/.test(pastedStyle(el, "font-style")))];
  },
});
const AroniaUnderline = Underline.extend({
  parseHTML() {
    return [...(this.parent?.() ?? []), decorated("underline")];
  },
});
const AroniaStrike = Strike.extend({
  parseHTML() {
    return [...(this.parent?.() ?? []), decorated("line-through")];
  },
});

/** Inline code that may carry other marks (the format allows a linked or bold code span). */
const AroniaCode = Code.extend({ excludes: "code" });

/** The internal link's reference, as the read gives it (`sys` has the target's title and URL) or as the editor made it. */
export interface LinkRef {
  id: string;
  type?: string;
  sys?: { title?: string | null; url: string | null };
}

/**
 * An internal link from HTML: its target's id and type only. A title or address in pasted HTML is anyone's to write,
 * so the editor never shows one from there: the link picker reads the title of the entry the id names.
 */
function linkRefFrom(el: HTMLElement): LinkRef | null {
  const id = el.getAttribute("data-aronia-ref");
  if (!id) return null;
  const type = el.getAttribute("data-aronia-type");
  return { id, ...(type ? { type } : {}) };
}

/**
 * The format's link: `{ kind: "external", href, title?, newTab? }` (a safe scheme or a relative path, `isSafeHref`) or
 * `{ kind: "internal", ref, title?, newTab? }` (a reference to an entry). `newTab: true` opens in a new tab; false is
 * left out. Only the editor's own `data-aronia-new-tab` marker sets it, never a foreign `target`; pasted HTML links
 * with an unsafe scheme lose the mark.
 */
const AroniaLink = Mark.create({
  name: "link",
  priority: 1000,
  inclusive: false,
  keepOnSplit: false,
  addAttributes() {
    return {
      kind: hidden<string>("external"),
      href: hidden<string | undefined>(undefined),
      ref: hidden<LinkRef | undefined>(undefined),
      title: hidden<string | undefined>(undefined),
      anchor: hidden<string | undefined>(undefined),
      query: hidden<string | undefined>(undefined),
      newTab: hidden<boolean>(false),
    };
  },
  parseHTML() {
    const newTabOf = (el: HTMLElement) => (el.hasAttribute("data-aronia-new-tab") ? { newTab: true } : {});
    return [
      {
        tag: "a[data-aronia-ref]",
        priority: 60,
        getAttrs: (el: HTMLElement) => {
          const ref = linkRefFrom(el);
          if (!ref) return false;
          const title = el.getAttribute("title");
          const anchor = el.getAttribute("data-aronia-anchor");
          const query = el.getAttribute("data-aronia-query");
          return {
            kind: "internal",
            ref,
            ...(title ? { title } : {}),
            ...(anchor ? { anchor } : {}),
            ...(query ? { query } : {}),
            ...newTabOf(el),
          };
        },
      },
      {
        tag: "a[href]",
        getAttrs: (el: HTMLElement) => {
          const href = el.getAttribute("href")?.trim() ?? "";
          if (href.length === 0 || !isSafeHref(href)) return false;
          const title = el.getAttribute("title");
          return { kind: "external", href, ...(title ? { title } : {}), ...newTabOf(el) };
        },
      },
    ];
  },
  renderHTML({ mark }) {
    const a = mark.attrs as { kind: string; href?: string; ref?: LinkRef; title?: string; anchor?: string; query?: string; newTab?: boolean };
    const title = a.title ? { title: a.title } : {};
    const newTab = a.newTab ? { target: "_blank", rel: "noopener", "data-aronia-new-tab": "" } : {};
    if (a.kind === "internal" && a.ref) {
      return [
        "a",
        {
          class: "rt-link rt-link-internal",
          "data-aronia-ref": a.ref.id,
          ...(a.ref.type ? { "data-aronia-type": a.ref.type } : {}),
          ...(a.ref.sys?.title ? { "data-aronia-title": a.ref.sys.title } : {}),
          ...(a.ref.sys?.url ? { "data-aronia-url": a.ref.sys.url } : {}),
          ...(a.anchor ? { "data-aronia-anchor": a.anchor } : {}),
          ...(a.query ? { "data-aronia-query": a.query } : {}),
          ...newTab,
          ...title,
        },
        0,
      ];
    }
    return [
      "a",
      {
        class: "rt-link",
        href: a.href ?? "",
        rel: "noopener noreferrer nofollow",
        ...(a.newTab ? { target: "_blank", "data-aronia-new-tab": "" } : {}),
        ...title,
      },
      0,
    ];
  },
});

/** What a component node holds: the format's attributes (a shared one has `ref`, and `sys` as reads give it). */
export interface ComponentAttrs {
  key?: string;
  componentType?: string;
  fields?: { [key: string]: unknown };
  ref?: string;
  sys?: { ref: string | null; locale?: string };
}

function parseFields(raw: string | null): { [key: string]: unknown } {
  if (!raw) return {};
  try {
    const value: unknown = JSON.parse(raw);
    return typeof value === "object" && value !== null && !Array.isArray(value) ? (value as { [key: string]: unknown }) : {};
  } catch {
    return {};
  }
}

/** An embedded component: an atom at the top level, its form drawn by the node view, dragged by its handle. */
function componentNode(view: NodeViewRenderer | null) {
  return Node.create({
    name: "component",
    atom: true,
    selectable: true,
    draggable: true,
    isolating: true,
    addAttributes() {
      return {
        key: hidden<string | undefined>(undefined),
        componentType: hidden<string | undefined>(undefined),
        fields: hidden<{ [key: string]: unknown } | undefined>(undefined),
        ref: hidden<string | undefined>(undefined),
        sys: hidden<{ ref: string | null; locale?: string } | undefined>(undefined),
      };
    },
    parseHTML() {
      return [
        {
          tag: "div[data-aronia-component]",
          getAttrs: (el: HTMLElement) => {
            const type = el.getAttribute("data-type");
            if (!type) return false;
            const ref = el.getAttribute("data-ref");
            return { key: el.getAttribute("data-key") ?? undefined, componentType: type, fields: parseFields(el.getAttribute("data-fields")), ...(ref ? { ref, sys: { ref } } : {}) };
          },
        },
      ];
    },
    renderHTML({ node }) {
      const a = node.attrs as ComponentAttrs;
      return [
        "div",
        {
          "data-aronia-component": "",
          ...(a.key ? { "data-key": a.key } : {}),
          "data-type": a.componentType ?? "",
          "data-fields": JSON.stringify(a.fields ?? {}),
          ...(a.ref ? { "data-ref": a.ref } : {}),
        },
      ];
    },
    renderText({ node }) {
      return `[${String(node.attrs["componentType"] ?? "component")}]`;
    },
    ...(view ? { addNodeView: () => view } : {}),
  });
}

export interface SchemaOptions {
  allowed: Allowed;
  /** Draws a component's form (the React node view); none in tests that only read and write documents. */
  componentView?: NodeViewRenderer | null;
  /** The empty paragraph's hint: a text, or a function read when it is drawn (the field's placeholder may change). */
  placeholder?: string | (() => string);
  /** More extensions (the paste handling and shortcuts the field editor adds). */
  extra?: readonly AnyExtension[];
}

/** The extensions of an editor for a field: the format's nodes and marks the field allows, plus history and cursors. */
export function richTextExtensions({ allowed, componentView = null, placeholder, extra = [] }: SchemaOptions): AnyExtension[] {
  const n = allowed.nodes;
  const m = allowed.marks;
  const components = allowed.components.length > 0;
  const out: AnyExtension[] = [
    Document.extend({ content: components ? "(block | component)+" : "block+" }),
    // A paragraph always: the editor needs a text block to type into (the core refuses one the field doesn't allow).
    Paragraph,
    Text,
    StoredAttrs,
    UndoRedo,
    Dropcursor.configure({ class: "rt-dropcursor", color: false, width: 2 }),
    Gapcursor,
  ];
  if (placeholder) out.push(Placeholder.configure({ placeholder: typeof placeholder === "string" ? placeholder : () => placeholder(), showOnlyCurrent: true }));
  if (n.has("heading")) out.push(AroniaHeading.configure({ levels: [1, 2, 3, 4, 5, 6] }));
  if (n.has("bulletList") || n.has("orderedList")) out.push(ListItem, ListKeymap);
  if (n.has("bulletList")) out.push(BulletList);
  if (n.has("orderedList")) out.push(AroniaOrderedList);
  if (n.has("blockquote")) out.push(Blockquote);
  if (n.has("codeBlock")) out.push(AroniaCodeBlock.configure({ defaultLanguage: null, enableTabIndentation: false }));
  if (n.has("horizontalRule")) out.push(HorizontalRule);
  if (n.has("hardBreak")) out.push(HardBreak);
  if (n.has("table")) out.push(AroniaTable, TableRow, AroniaTableHeader, AroniaTableCell);
  if (m.has("link")) out.push(AroniaLink);
  if (m.has("bold")) out.push(AroniaBold);
  if (m.has("italic")) out.push(AroniaItalic);
  if (m.has("underline")) out.push(AroniaUnderline);
  if (m.has("strike")) out.push(AroniaStrike);
  if (m.has("code")) out.push(AroniaCode);
  if (m.has("subscript")) out.push(Subscript);
  if (m.has("superscript")) out.push(Superscript);
  if (components) out.push(componentNode(componentView));
  out.push(...extra);
  return out;
}
