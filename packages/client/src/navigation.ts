// Navigation helpers (docs/spec/07-frontend.md#navigation): framework-free, from what the Query API returns.

import type { TreeItem, TreeNode } from "./types.js";

/**
 * Nests the items of a tree walk (every page of `q.tree`, in order) under their parents: the first item is the root,
 * each later one goes under its parent (`sys.parent`) among the items before it, so siblings keep the walk's sort order.
 * An item seen before (a walk resumed after the tree changed can repeat pages) is left out, and so is one whose parent
 * isn't among the items before it, with its descendants. Null for no items.
 *
 * ```ts
 * const items = [];
 * for await (const page of cms.pages(cms.q.tree({ root: section, depth: 2 }))) items.push(...page.items);
 * const tree = nestTree(items);
 * ```
 */
export function nestTree<E extends { id: string; sys: { parent: string | null } }>(items: readonly TreeItem<E>[]): TreeNode<E> | null {
  const [first, ...rest] = items;
  if (first === undefined) return null;
  const root: TreeNode<E> = { ...first, children: [] };
  const nodes = new Map<string, TreeNode<E>>([[root.id, root]]);
  for (const item of rest) {
    const parent = item.sys.parent === null ? undefined : nodes.get(item.sys.parent);
    if (nodes.has(item.id) || parent === undefined) continue;
    const node: TreeNode<E> = { ...item, children: [] };
    parent.children.push(node);
    nodes.set(node.id, node);
  }
  return root;
}
