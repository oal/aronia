import { toHtml, type BlockNode, type ComponentLike, type ComponentNode, type LinkOrigins, type RichText } from "@aronia-cms/richtext";
import type { ComponentViewProps } from "@aronia-cms/preview";

/**
 * A rich-text field cut where Astro renders: runs of blocks as HTML, each embedded component as itself, and each
 * top-level block with an override (`nodes`) as itself with its default markup.
 */
export type RichTextSegment<C extends ComponentLike> =
  | { kind: "html"; html: string }
  | { kind: "component"; node: ComponentNode<C> }
  | { kind: "node"; node: BlockNode; html: string };

/**
 * Splits a rich-text value for `RichText.astro`: consecutive blocks become one HTML string (`toHtml`, so the markup is
 * the same as everywhere else, internal links by their resolved URL and unsafe links as text), and each embedded
 * component (they are top-level blocks) a segment the page renders with its Astro component. A top-level block whose
 * type is in `overridden` is a segment of its own too, with the markup it would have had. `links` (the page's locale
 * and the site's origins) puts internal links into another locale on its origin, with a host per locale.
 */
export function richTextSegments<C extends ComponentLike>(
  value: RichText<C> | null | undefined,
  overridden: Iterable<string> = [],
  links?: LinkOrigins,
): RichTextSegment<C>[] {
  const segments: RichTextSegment<C>[] = [];
  const own = new Set(overridden);
  let run: BlockNode[] = [];
  const html = (blocks: BlockNode[]) =>
    toHtml({ type: "doc", attrs: { schemaVersion: 1 }, content: blocks } as RichText<never>, links === undefined ? {} : { links });
  const flush = () => {
    if (run.length === 0) return;
    segments.push({ kind: "html", html: html(run) });
    run = [];
  };
  for (const node of value?.content ?? []) {
    if (node.type === "component") {
      flush();
      segments.push({ kind: "component", node: node as ComponentNode<C> });
    } else if (own.has(node.type)) {
      flush();
      segments.push({ kind: "node", node: node as BlockNode, html: html([node as BlockNode]) });
    } else {
      run.push(node as BlockNode);
    }
  }
  flush();
  return segments;
}

/** What an embedded component's view gets: what a component list gives it (`ComponentViewProps`), and the node (type, a shared component's ref). */
export interface RichTextComponentProps<C extends ComponentLike> extends ComponentViewProps<C> {
  node: ComponentNode<C>;
}

/**
 * One Astro component per component type a field allows, for `RichText.astro`'s `components`: a missing one is a type error,
 * null leaves the type out on purpose.
 */
export type RichTextComponents<C extends ComponentLike> = {
  [K in C["type"]]: ((props: RichTextComponentProps<Extract<C, { type: K }>>) => unknown) | null;
};

/**
 * Overrides for top-level block nodes, for `RichText.astro`'s `nodes` (a code block highlighted with Astro's `<Code>`,
 * say): each gets the node and `html`, the markup it would have had. A block nested in a list or a quote renders as
 * `toHtml` does, and marks have no overrides (style them with CSS).
 */
export type RichTextNodes = {
  [K in BlockNode["type"]]?: (props: { node: Extract<BlockNode, { type: K }>; html: string }) => unknown;
};
