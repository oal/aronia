// What the toolbar and a component's controls do to the document: insert a component at the top level (after the block
// the cursor is in, or in place of an empty paragraph), move one up or down past its neighbour, remove it, and fix the
// components a paste or a drop brings in (types the field doesn't allow go; a key the document already has gets a new
// one, except when a drag moves the component, so keys stay stable).
import type { Editor } from "@tiptap/core";
import { Fragment, Slice, type Node as PMNode } from "@tiptap/pm/model";
import { NodeSelection, TextSelection } from "@tiptap/pm/state";
import type { EditorView } from "@tiptap/pm/view";
import type { ComponentAttrs } from "./schema.js";

/** The keys of the document's components. */
export function componentKeys(doc: PMNode): Set<string> {
  const keys = new Set<string>();
  doc.forEach((node) => {
    const key = (node.attrs as ComponentAttrs).key;
    if (node.type.name === "component" && key) keys.add(key);
  });
  return keys;
}

/** Inserts a component at the top level near the selection; returns its position. */
export function insertComponent(editor: Editor, attrs: ComponentAttrs): number | null {
  const { state } = editor;
  const type = state.schema.nodes["component"];
  if (!type) return null;
  const node = type.create(attrs);
  const sel = state.selection;
  const tr = state.tr;
  let pos: number;
  if (sel.$from.depth === 0) {
    pos = sel instanceof NodeSelection ? sel.to : sel.from;
    tr.insert(pos, node);
  } else {
    const top = sel.$from.node(1);
    if (top.type.name === "paragraph" && top.childCount === 0) {
      pos = sel.$from.before(1);
      tr.replaceWith(pos, sel.$from.after(1), node);
    } else {
      pos = sel.$from.after(1);
      tr.insert(pos, node);
    }
  }
  // Somewhere to type after a component that ends the document.
  const end = pos + node.nodeSize;
  if (end >= tr.doc.content.size) tr.insert(end, state.schema.nodes["paragraph"]!.create());
  tr.setSelection(NodeSelection.create(tr.doc, pos));
  editor.view.dispatch(tr.scrollIntoView());
  return pos;
}

/** Moves the top-level node at `pos` past its neighbour (`-1` up, `1` down); returns its new position, or null. */
export function moveComponent(editor: Editor, pos: number, direction: -1 | 1): number | null {
  const { state } = editor;
  const node = state.doc.nodeAt(pos);
  if (!node) return null;
  const index = state.doc.resolve(pos).index(0);
  const neighbour = index + direction >= 0 && index + direction < state.doc.childCount ? state.doc.child(index + direction) : null;
  if (!neighbour) return null;
  const to = direction < 0 ? pos - neighbour.nodeSize : pos + neighbour.nodeSize;
  const tr = state.tr.delete(pos, pos + node.nodeSize).insert(to, node);
  tr.setSelection(NodeSelection.create(tr.doc, to));
  editor.view.dispatch(tr.scrollIntoView());
  return to;
}

/** Removes the top-level node at `pos`, leaving the cursor where it was. */
export function removeComponent(editor: Editor, pos: number): void {
  const { state } = editor;
  const node = state.doc.nodeAt(pos);
  if (!node) return;
  const tr = state.tr.delete(pos, pos + node.nodeSize);
  if (tr.doc.childCount === 0) tr.insert(0, state.schema.nodes["paragraph"]!.create());
  tr.setSelection(TextSelection.near(tr.doc.resolve(Math.min(pos, tr.doc.content.size))));
  editor.view.dispatch(tr);
}

/**
 * The components a paste or a drop brings: types the field doesn't allow left out, and a key for each one that has none
 * or one the document already has (a drag that moves a component keeps its key: the original goes in the same step).
 */
export function fixPastedComponents(slice: Slice, view: EditorView, allowedTypes: readonly string[], newKey: () => string): Slice {
  let changed = false;
  const taken = componentKeys(view.state.doc);
  const moving = view.dragging?.move === true;
  const nodes: PMNode[] = [];
  slice.content.forEach((node) => {
    if (node.type.name !== "component") {
      nodes.push(node);
      return;
    }
    const attrs = node.attrs as ComponentAttrs;
    if (!attrs.componentType || !allowedTypes.includes(attrs.componentType)) {
      changed = true;
      return;
    }
    let key = attrs.key;
    if (!key || (!moving && taken.has(key))) {
      key = newKey();
      changed = true;
      nodes.push(node.type.create({ ...attrs, key }));
    } else nodes.push(node);
    taken.add(key);
  });
  if (!changed) return slice;
  return nodes.length === 0 ? Slice.empty : new Slice(Fragment.from(nodes), slice.openStart, slice.openEnd);
}
