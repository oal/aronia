// A value from outside (another person's save, Take theirs, a restore) in the text (docs/spec/13-admin.md#rich-text).
import { closeHistory } from "@tiptap/pm/history";
import type { Fragment, Node as PMNode } from "@tiptap/pm/model";
import { TextSelection, type EditorState, type Transaction } from "@tiptap/pm/state";
import { ReplaceStep } from "@tiptap/pm/transform";
import { hunksOf } from "../../model/joinText.js";
import { EXTERNAL_CHANGE } from "./entryLinks.js";

/**
 * The text as `next`, in a step for each block that differs, over what lies between its first and its last difference, so
 * what keeps a place in the rest (the caret, the link picker's words, the `@` menu) keeps it, also between two blocks that
 * changed. Null when there is no difference. `writing`: the person has the caret in the text now (`followCaret`).
 *
 * They aren't steps to undo, and what was typed before them isn't undone after them: an older step may lie over the new
 * text and would take that away.
 */
export function takeIn(state: EditorState, next: PMNode, writing = false): Transaction | null {
  const { doc } = state;
  if (doc.content.eq(next.content)) return null;
  let tr = state.tr;
  if (!inBlocks(tr, doc, next, 0) || !tr.doc.content.eq(next.content)) tr = state.tr.replaceWith(0, doc.content.size, next.content);
  followCaret(state, tr, writing);
  return outside(tr);
}

/** How many characters two texts begin and end with in common. */
function common(a: string, b: string): number {
  const most = Math.min(a.length, b.length);
  let start = 0;
  while (start < most && a[start] === b[start]) start++;
  let end = 0;
  while (end < most - start && a[a.length - 1 - end] === b[b.length - 1 - end]) end++;
  return start + end;
}

/**
 * Keeps the caret in the person's own paragraph where that was moved, or made another kind of block. Where it is gone and the
 * person is `writing`, the caret gets an empty paragraph beside where it was, so the next words don't go into a neighbour's.
 */
function followCaret(state: EditorState, tr: Transaction, writing: boolean): void {
  const { selection } = state;
  if (!(selection instanceof TextSelection) || !selection.$anchor.sameParent(selection.$head)) return;
  const { $anchor, $head } = selection;
  const block = $head.parent;
  const own = block.textContent;
  const at = tr.selection.$head;
  if (at.parent.isTextblock && at.parent.textContent === own && !tr.mapping.mapResult($head.pos).deleted) return;
  const others: string[] = [];
  state.doc.descendants((node) => void (node.isTextblock && node !== block && others.push(node.textContent)));
  // A block that was there already, or is more like another one that was, isn't this one.
  const found: { start: number; node: PMNode; score: number }[] = [];
  if (own !== "") tr.doc.descendants((node, pos) => {
    if (!node.isTextblock) return;
    const text = node.textContent;
    const alike = common(own, text);
    const here = pos + 1 === at.start() && at.parent.isTextblock;
    if (alike * 2 < (here ? own.length : Math.max(own.length, text.length)) || (text !== own && others.some((other) => common(other, text) > alike || other === text))) return;
    found.push({ start: pos + 1, node, score: text === own ? 2 : here ? 1 : alike / Math.max(own.length, text.length) });
  });
  const best = found.sort((a, b) => b.score - a.score || Math.abs(a.start - at.pos) - Math.abs(b.start - at.pos))[0];
  if (best) {
    if (best.start === at.start()) return;
    const place = (offset: number) => best.start + Math.min(offset, best.node.content.size);
    tr.setSelection(TextSelection.create(tr.doc, place($anchor.parentOffset), place($head.parentOffset)));
  } else if (writing && !(own === "" && at.parent.isTextblock && at.parent.content.size === 0)) emptyBeside(state, tr, tr.mapping.map($head.before(), -1));
}

/** An empty paragraph at a place, or after what the place is inside of, with the caret in it. */
function emptyBeside(state: EditorState, tr: Transaction, pos: number): void {
  const { paragraph } = state.schema.nodes;
  let $pos = tr.doc.resolve(pos);
  for (;;) {
    // (In a list, in an item of its own.)
    const around = $pos.parent.inlineContent ? null : $pos.parent.contentMatchAt($pos.index()).findWrapping(paragraph!);
    if (around && $pos.parent.canReplaceWith($pos.index(), $pos.index(), around[0] ?? paragraph!)) {
      const node = around.reduceRight((inner, type) => type.create(null, inner), paragraph!.create());
      tr.insert($pos.pos, node).setSelection(TextSelection.create(tr.doc, $pos.pos + around.length + 1));
      return;
    }
    if ($pos.depth === 0) return;
    $pos = tr.doc.resolve($pos.after());
  }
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
