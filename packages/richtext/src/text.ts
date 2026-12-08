import type { BlockNode, ComponentLike, ComponentNode, InlineNode, RichText } from "./types.js";

export interface ToPlainTextOptions<C extends ComponentLike = never> {
  /** Text for an embedded component. Components contribute nothing by default. */
  component?: (node: ComponentNode<C>) => string;
}

/**
 * The document's text without markup: blocks are separated by a blank line, list items and table rows by a line
 * break, table cells by a tab, and hard breaks become line breaks. Useful for meta descriptions, search and agents.
 */
export function toPlainText<C extends ComponentLike = never>(doc: RichText<C>, options: ToPlainTextOptions<C> = {}): string {
  const parts: string[] = [];
  for (const node of doc.content) {
    const text =
      node.type === "component" ? (options.component?.(node as ComponentNode<C>) ?? "") : block(node as BlockNode);
    if (text.length > 0) parts.push(text);
  }
  return parts.join("\n\n");
}

function block(node: BlockNode): string {
  switch (node.type) {
    case "paragraph":
    case "heading":
      return inlines(node.content);
    case "bulletList":
    case "orderedList":
      return node.content.map((item) => blocks(item.content, "\n")).join("\n");
    case "blockquote":
      return blocks(node.content, "\n\n");
    case "codeBlock":
      return (node.content ?? []).map((t) => t.text).join("");
    case "horizontalRule":
      return "";
    case "table":
      return node.content.map((row) => row.content.map((cell) => blocks(cell.content, " ")).join("\t")).join("\n");
  }
}

function blocks(nodes: BlockNode[], separator: string): string {
  return nodes
    .map(block)
    .filter((t) => t.length > 0)
    .join(separator);
}

function inlines(nodes: InlineNode[] | undefined): string {
  if (!nodes) return "";
  return nodes.map((n) => (n.type === "hardBreak" ? "\n" : n.text)).join("");
}
