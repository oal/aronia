// The rich-text AST: ProseMirror-shaped JSON under the schema Aronia owns (schema version 1).
// See docs/adr/0007-portable-rich-text-ast.md and docs/spec/07-frontend.md#rich-text. The domain core validates
// every save against this schema, so a value read from the Query API always has this shape.

/** The version of the allowed node, mark and attribute list these types describe. */
export const RICH_TEXT_SCHEMA_VERSION = 1;

// Marks

export interface BoldMark {
  type: "bold";
}
export interface ItalicMark {
  type: "italic";
}
export interface UnderlineMark {
  type: "underline";
}
export interface StrikeMark {
  type: "strike";
}
export interface CodeMark {
  type: "code";
}
export interface SubscriptMark {
  type: "subscript";
}
export interface SuperscriptMark {
  type: "superscript";
}

/** An external link: a safe scheme (`https`, `http`, `mailto`, `tel`) or a relative path. */
export interface ExternalLinkAttrs {
  kind: "external";
  href: string;
  title?: string;
  /** Open in a new tab (`target="_blank"` with `rel="noopener"`). Omitted when false. */
  newTab?: boolean;
}

/**
 * An internal link is a reference to an entry, resolved to its current URL when read. `url` is the server's resolved
 * address (the target's URL with its query and anchor); it is absent from an older host's read, ignored on input, and
 * null when the target has no URL.
 */
export interface InternalLinkAttrs {
  kind: "internal";
  /** `sys.locale`: the locale `sys.url` is in (with a host per locale, the origin to put it on; see `LinkOrigins`). */
  ref: { id: string; type: string; sys: { title?: string | null; url: string | null; locale?: string | null } };
  title?: string;
  /** An id on the target page, without `#`. */
  anchor?: string;
  /** A query string on the target page, without `?`. */
  query?: string;
  /** The target's URL with its query and anchor; absent from an older host's reads. */
  url?: string | null;
  /** Open in a new tab (`target="_blank"` with `rel="noopener"`). Omitted when false. */
  newTab?: boolean;
}

export interface LinkMark {
  type: "link";
  attrs: ExternalLinkAttrs | InternalLinkAttrs;
}

export type Mark =
  | BoldMark
  | ItalicMark
  | UnderlineMark
  | StrikeMark
  | CodeMark
  | SubscriptMark
  | SuperscriptMark
  | LinkMark;

export type MarkType = Mark["type"];

// Inline nodes

export interface TextNode {
  type: "text";
  /** Never empty. */
  text: string;
  marks?: Mark[];
}

export interface HardBreakNode {
  type: "hardBreak";
}

export type InlineNode = TextNode | HardBreakNode;

// Block nodes

export interface ParagraphNode {
  type: "paragraph";
  content?: InlineNode[];
}

export type HeadingLevel = 1 | 2 | 3 | 4 | 5 | 6;

export interface HeadingNode {
  type: "heading";
  attrs: { level: HeadingLevel; id?: string | null };
  content?: InlineNode[];
}

export interface BulletListNode {
  type: "bulletList";
  content: ListItemNode[];
}

export interface OrderedListNode {
  type: "orderedList";
  attrs?: { start?: number };
  content: ListItemNode[];
}

export interface ListItemNode {
  type: "listItem";
  content: BlockNode[];
}

export interface BlockquoteNode {
  type: "blockquote";
  content: BlockNode[];
}

export interface CodeBlockNode {
  type: "codeBlock";
  attrs?: { language?: string | null };
  /** Text without marks. */
  content?: TextNode[];
}

export interface HorizontalRuleNode {
  type: "horizontalRule";
}

export interface TableCellAttrs {
  colspan?: number;
  rowspan?: number;
  colwidth?: number[] | null;
}

export interface TableHeaderNode {
  type: "tableHeader";
  attrs?: TableCellAttrs;
  content: BlockNode[];
}

export interface TableCellNode {
  type: "tableCell";
  attrs?: TableCellAttrs;
  content: BlockNode[];
}

export interface TableRowNode {
  type: "tableRow";
  content: (TableHeaderNode | TableCellNode)[];
}

export interface TableNode {
  type: "table";
  content: TableRowNode[];
}

/** The block nodes allowed at the top of a document, in list items, block quotes and table cells. */
export type BlockNode =
  | ParagraphNode
  | HeadingNode
  | BulletListNode
  | OrderedListNode
  | BlockquoteNode
  | CodeBlockNode
  | HorizontalRuleNode
  | TableNode;

// Components

/** The shape of a component value the generated module passes to `RichText<…>`. */
export interface ComponentLike {
  type: string;
  fields: object;
}

/**
 * An embedded component. The field's allowed component types decide `C`; a field that allows none has no
 * component nodes at all. Components in rich text arrive with M2.
 */
export interface ComponentNode<C extends ComponentLike> {
  type: "component";
  /** A shared component (a standalone component entry) also carries `ref`, its entry's id, and `sys.ref`. */
  attrs: { key: string; componentType: C["type"]; fields: C["fields"]; ref?: string; sys?: { ref: string | null; locale?: string } };
}

/** Every node type except the document. */
export type RichTextNode =
  | BlockNode
  | ListItemNode
  | TableRowNode
  | TableHeaderNode
  | TableCellNode
  | InlineNode;

/** The type names of the block nodes a document may hold at the top. */
export type BlockType = BlockNode["type"];

/**
 * A rich-text document. `C` is the union of component types the field allows (`never` when it allows none). `B` is
 * the block node types it allows at the top, every one unless the field restricts them (`[RichText(Allow = …)]`;
 * marks and nested nodes are checked when saved, not narrowed here).
 */
export interface RichText<C extends ComponentLike = never, B extends BlockType = BlockType> {
  type: "doc";
  attrs: { schemaVersion: typeof RICH_TEXT_SCHEMA_VERSION };
  content: ([C] extends [never] ? BlockNodeOf[B] : BlockNodeOf[B] | ComponentNode<C>)[];
}

/**
 * The block nodes by type. `RichText` looks its top-level nodes up here rather than with `Extract`, so TypeScript sees
 * it as covariant in `B`: a field restricted to some blocks (`RichText<never, "paragraph">`) is assignable where any
 * rich text is accepted (`RichText<ComponentLike>`, what the renderers take).
 */
export type BlockNodeOf = { [N in BlockNode as N["type"]]: N };

/** The empty document: the default value of a rich-text field. */
export function emptyRichText(): RichText {
  return { type: "doc", attrs: { schemaVersion: RICH_TEXT_SCHEMA_VERSION }, content: [] };
}

/** True when the document has no content. */
export function isEmptyRichText(doc: RichText<ComponentLike> | null | undefined): boolean {
  return doc == null || doc.content.length === 0;
}
