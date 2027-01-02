import { createElement, Fragment, type ComponentType, type ReactNode } from "react";
import {
  headingLevel,
  linkHref,
  wholeNumber,
  type BlockNode,
  type LinkOrigins,
  type ComponentLike,
  type ComponentNode,
  type InlineNode,
  type Mark,
  type RichText as RichTextValue,
  type TableCellNode,
  type TableHeaderNode,
} from "@aronia-cms/richtext";
import type { JsonLdContext, JsonLdInput, JsonLdPieces } from "@aronia-cms/client";
import { componentEdit, viewFor, type ComponentViewProps, type Edit, type EditableComponent, type EditableEntry } from "@aronia-cms/preview";
import { usePreview } from "./preview.js";

/** What an embedded component's view gets: what a component list gives it (`ComponentViewProps`), and the node (type, a shared component's ref). */
export interface RichTextComponentProps<C extends ComponentLike> extends ComponentViewProps<C> {
  node: ComponentNode<C>;
}

/** What a rich-text component view's `jsonLd` gets: its fields, the page's JSON-LD context, and the component it is for (with its key, type, sys and fields, as in a list). */
export type RichTextComponentJsonLd<C extends ComponentLike> = (fields: C["fields"], context: JsonLdContext, component: C & EditableComponent) => ReturnType<JsonLdPieces>;

/** A rich-text component view: a React component for one component type embedded in rich text, which may add nodes to the page's structured data with `jsonLd`. */
export type RichTextComponent<C extends ComponentLike> = ComponentType<RichTextComponentProps<C>> & { jsonLd?: RichTextComponentJsonLd<C> };

/** One React component per component type the field allows: a missing one is a type error, null leaves the type out on purpose. */
export type RichTextComponents<C extends ComponentLike> = { [K in C["type"]]: RichTextComponent<Extract<C, { type: K }>> | null };

/**
 * Gives a rich-text component view its `jsonLd`, for the template's `componentJsonLd` to collect with
 * `richTextComponentJsonLd()`. A view can also set `View.jsonLd = ...` directly; this keeps the type.
 */
export function defineRichTextComponentView<C extends ComponentLike>(
  component: ComponentType<RichTextComponentProps<C>>,
  jsonLd: RichTextComponentJsonLd<C>,
): RichTextComponent<C> {
  return Object.assign(component, { jsonLd });
}

/**
 * The nodes the embedded component views in a rich-text value add to the page's structured data, in document order:
 * each top-level component's view's `jsonLd(fields, context, component)` is called like a component view's in a list,
 * with the node's key, type, sys and fields as the component. Components without fields, without a view or without
 * `jsonLd` add nothing.
 */
export function richTextComponentJsonLd<C extends ComponentLike>(
  value: RichTextValue<C> | null | undefined,
  components: Readonly<Record<string, { readonly jsonLd?: RichTextComponentJsonLd<any> } | ((...args: never[]) => unknown) | null | undefined>>,
  context: JsonLdContext,
): JsonLdInput[] {
  const nodes: JsonLdInput[] = [];
  for (const block of value?.content ?? []) {
    if (block.type !== "component" || !block.attrs.fields) continue;
    const attrs = block.attrs;
    const view = viewFor(components as Record<string, { readonly jsonLd?: RichTextComponentJsonLd<any> } | null | undefined>, attrs.componentType) as
      | { readonly jsonLd?: RichTextComponentJsonLd<any> }
      | null;
    const component = { key: attrs.key, type: attrs.componentType, sys: attrs.sys ?? { ref: attrs.ref ?? null }, fields: attrs.fields } as C & EditableComponent;
    const given = view?.jsonLd?.(attrs.fields, context, component);
    const pieces = (Array.isArray(given) ? given : [given]) as readonly (JsonLdInput | null | undefined)[];
    for (const piece of pieces) {
      if (piece) nodes.push(piece);
    }
  }
  return nodes;
}

/** Overrides for marks: each gets the mark and the rendered text inside it. */
export type RichTextMarks = { [K in Mark["type"]]?: ComponentType<{ mark: Extract<Mark, { type: K }>; children: ReactNode }> };

/** Overrides for block nodes: each gets the node and its rendered content. */
export type RichTextNodes = { [K in BlockNode["type"]]?: ComponentType<{ node: Extract<BlockNode, { type: K }>; children: ReactNode }> };

type RichTextBaseProps<C extends ComponentLike> = {
  value: RichTextValue<C> | null | undefined;
  marks?: RichTextMarks;
  nodes?: RichTextNodes;
  /** Wraps the content in a `<div>` with this class; without it the content renders as a fragment. */
  className?: string;
  /**
   * The page's locale and the site's origins (`{ locale: page.entry.locale, origins: site.origins }`): with a host per
   * locale, internal links into another locale go to its origin.
   */
  links?: LinkOrigins;
  /**
   * The entry the text is in, or the `edit` of the component it is in, with `field`: the fields of the components in the
   * text can then be edited on the page. The text itself needs neither.
   */
  of?: EditableEntry | Edit;
  /** The field the text is in (`"body"`). */
  field?: string;
};

/** `components` is required exactly when the field allows components. */
export type RichTextProps<C extends ComponentLike> = RichTextBaseProps<C> & ([C] extends [never] ? { components?: never } : { components: RichTextComponents<C> });

/**
 * Renders a rich-text field as React elements (docs/spec/07-frontend.md#rich-text): the same output as `toHtml`,
 * with embedded components rendered by the `components` registry and internal links by their resolved URL. React
 * escapes every value, and a link with an unsafe scheme renders as its text.
 */
export function RichText<C extends ComponentLike = never>(props: RichTextProps<C>): ReactNode {
  const { value, className } = props;
  const active = usePreview() !== null;
  if (!value || value.content.length === 0) return null;
  const context: Context = {
    components: props.components as Components | undefined,
    edit: (node) => componentEdit(props.of, props.field, node.attrs.key, node.attrs.sys, active),
    marks: props.marks ?? {},
    nodes: props.nodes ?? {},
    links: props.links,
  };
  const content = value.content.map((node, i) =>
    node.type === "component" ? component(node as ComponentNode<ComponentLike>, context, i) : block(node as BlockNode, context, i),
  );
  return className === undefined ? createElement(Fragment, null, ...content) : createElement("div", { className }, ...content);
}

type Components = Record<string, ComponentType<RichTextComponentProps<ComponentLike>> | null | undefined>;

interface Context {
  components: Components | undefined;
  edit: (node: ComponentNode<ComponentLike>) => Edit;
  marks: RichTextMarks;
  nodes: RichTextNodes;
  links: LinkOrigins | undefined;
}

function component(node: ComponentNode<ComponentLike>, context: Context, key: number): ReactNode {
  // A shared component past what an entry's read expands is left as stored, without fields, and out of the page.
  const Component = context.components && node.attrs.fields ? viewFor(context.components, node.attrs.componentType) : null;
  return Component ? createElement(Component, { key: node.attrs.key || key, fields: node.attrs.fields, componentKey: node.attrs.key, edit: context.edit(node), node }) : null;
}

function block(node: BlockNode, context: Context, key: number): ReactNode {
  const children = blockChildren(node, context);
  const Override = (Object.hasOwn(context.nodes, node.type) ? context.nodes[node.type] : undefined) as ComponentType<{ node: BlockNode; children: ReactNode }> | undefined;
  if (Override) return createElement(Override, { key, node, children });
  switch (node.type) {
    case "paragraph":
      return createElement("p", { key }, children);
    case "heading": {
      const level = headingLevel(node);
      if (level === null) return null;
      return createElement(`h${level}`, { key, ...(node.attrs.id ? { id: node.attrs.id } : {}) }, children);
    }
    case "bulletList":
      return createElement("ul", { key }, children);
    case "orderedList": {
      const start = wholeNumber(node.attrs?.start);
      return createElement("ol", { key, ...(start !== null && start !== 1 ? { start } : {}) }, children);
    }
    case "blockquote":
      return createElement("blockquote", { key }, children);
    case "codeBlock": {
      const language = node.attrs?.language;
      return createElement("pre", { key }, createElement("code", language ? { className: `language-${language}` } : null, children));
    }
    case "horizontalRule":
      return createElement("hr", { key });
    case "table":
      return createElement("table", { key }, createElement("tbody", null, children));
  }
}

function blockChildren(node: BlockNode, context: Context): ReactNode[] {
  switch (node.type) {
    case "paragraph":
    case "heading":
      return inlines(node.content, context);
    case "bulletList":
    case "orderedList":
      return node.content.map((item, i) => createElement("li", { key: i }, ...item.content.map((child, j) => block(child, context, j))));
    case "blockquote":
      return node.content.map((child, i) => block(child, context, i));
    case "codeBlock":
      return [(node.content ?? []).map((t) => t.text).join("")];
    case "horizontalRule":
      return [];
    case "table":
      return node.content.map((row, i) => createElement("tr", { key: i }, ...row.content.map((c, j) => cell(c, context, j))));
  }
}

function cell(node: TableHeaderNode | TableCellNode, context: Context, key: number): ReactNode {
  const attrs: Record<string, number | string> = { key };
  const colSpan = wholeNumber(node.attrs?.colspan);
  const rowSpan = wholeNumber(node.attrs?.rowspan);
  if (colSpan !== null && colSpan !== 1) attrs["colSpan"] = colSpan;
  if (rowSpan !== null && rowSpan !== 1) attrs["rowSpan"] = rowSpan;
  return createElement(node.type === "tableHeader" ? "th" : "td", attrs, ...node.content.map((child, i) => block(child, context, i)));
}

function inlines(nodes: InlineNode[] | undefined, context: Context): ReactNode[] {
  return (nodes ?? []).map((node, i) => inline(node, context, i));
}

function inline(node: InlineNode, context: Context, key: number): ReactNode {
  if (node.type === "hardBreak") return createElement("br", { key });
  let element: ReactNode = node.text;
  // The first mark is the outermost element.
  const marks = node.marks ?? [];
  for (let i = marks.length - 1; i >= 0; i--) {
    element = wrap(marks[i]!, element, context);
  }
  return createElement(Fragment, { key }, element);
}

function wrap(mark: Mark, inner: ReactNode, context: Context): ReactNode {
  const Override = (Object.hasOwn(context.marks, mark.type) ? context.marks[mark.type] : undefined) as ComponentType<{ mark: Mark; children: ReactNode }> | undefined;
  if (Override) return createElement(Override, { mark, children: inner });
  switch (mark.type) {
    case "bold":
      return createElement("strong", null, inner);
    case "italic":
      return createElement("em", null, inner);
    case "underline":
      return createElement("u", null, inner);
    case "strike":
      return createElement("s", null, inner);
    case "code":
      return createElement("code", null, inner);
    case "subscript":
      return createElement("sub", null, inner);
    case "superscript":
      return createElement("sup", null, inner);
    case "link": {
      const href = linkHref(mark, context.links);
      if (href === null) return inner;
      return createElement(
        "a",
        {
          href,
          ...(mark.attrs.newTab === true ? { target: "_blank", rel: "noopener" } : {}),
          ...(mark.attrs.title ? { title: mark.attrs.title } : {}),
        },
        inner,
      );
    }
  }
}
