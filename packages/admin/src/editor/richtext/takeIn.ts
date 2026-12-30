// A value from outside (another person's save, Take theirs, a restore) in the text (docs/spec/13-admin.md#rich-text).
import { closeHistory } from "@tiptap/pm/history";
import type { Fragment, Node as PMNode } from "@tiptap/pm/model";
import type { EditorState, Transaction } from "@tiptap/pm/state";
import { ReplaceStep } from "@tiptap/pm/transform";
import { hunksOf } from "../../model/joinText.js";
import { EXTERNAL_CHANGE } from "./entryLinks.js";

/**
 * The text as `next`, in a step for each block that differs, over what lies between its first and its last difference, so
 * what keeps a place in the rest (the caret, the link picker's words, the `@` menu) keeps it, also between two blocks that
 * changed. Null when there is no difference.
 *
 * They aren't steps to undo, and what was typed before them isn't undone after them: an older step may lie over the new
 * text and would take that away.
 */
export function takeIn(state: EditorState, next: PMNode): Transaction | null {
  const { doc } = state;
  if (doc.content.eq(next.content)) return null;
  const tr = state.tr;
  if (!inBlocks(tr, doc, next, 0) || !tr.doc.content.eq(next.content)) return outside(state.tr.replaceWith(0, doc.content.size, next.content));
  return outside(tr);
}

const childrenOf = (node: PMNode) => Array.from({ length: node.childCount }, (_, i) => node.child(i));

/** Changes what is in a node, which starts at `at`, from its last block to its first: the places before stay true. */
function inBlocks(tr: Transaction, node: PMNode, next: PMNode, at: number): boolean {
  if (node.inlineContent) return between(tr, node.content, next, 0, next.content.size, at);
  const [before, after] = [childrenOf(node), childrenOf(next)];
  const startsOf = (blocks: readonly PMNode[]) => blocks.reduce<number[]>((starts, b) => [...starts, starts.at(-1)! + b.nodeSize], [0]);
  const [old, now] = [startsOf(before), startsOf(after)];
  const print = (block: PMNode) => JSON.stringify(block.toJSON());
  return hunksOf(before.map(print), after.map(print))
    .reverse()
    .every(({ from, to, start, end }) => {
      const [was, is] = [before[from], after[start]];
      if (to - from === 1 && end - start === 1 && was!.sameMarkup(is!) && !was!.isLeaf) return inBlocks(tr, was!, is!, at + old[from]! + 1);
      return between(tr, node.content.cut(old[from]!, old[to]!), next, now[start]!, now[end]!, at + old[from]!);
    });
}

/** One step from this content, which starts at `at`, to what `next` has in `[from, to)`, over what differs. */
function between(tr: Transaction, content: Fragment, next: PMNode, from: number, to: number, at: number): boolean {
  const part = next.copy(next.content.cut(from, to));
  const start = content.findDiffStart(part.content);
  const end = content.findDiffEnd(part.content);
  if (start === null || end === null) return true;
  // Text repeated around the change is counted from both ends: once is enough.
  const twice = Math.max(0, start - Math.min(end.a, end.b));
  return !tr.maybeStep(new ReplaceStep(at + start, at + end.a + twice, part.slice(start, end.b + twice))).failed;
}

// Without `preventClearDocument` TipTap makes an empty heading that comes while the whole text is selected a paragraph.
// `rebased` with a count over every item empties the history (`Branch.rebased`); typing after it starts a step of its own.
const outside = (tr: Transaction) => closeHistory(tr).setMeta(EXTERNAL_CHANGE, true).setMeta("addToHistory", false).setMeta("preventClearDocument", true).setMeta("rebased", Number.MAX_SAFE_INTEGER);
