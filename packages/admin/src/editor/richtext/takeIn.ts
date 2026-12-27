// A value from outside (another person's save, Take theirs, a restore) in the text (docs/spec/13-admin.md#rich-text).
import { closeHistory } from "@tiptap/pm/history";
import type { Node as PMNode } from "@tiptap/pm/model";
import type { EditorState, Transaction } from "@tiptap/pm/state";
import { ReplaceStep } from "@tiptap/pm/transform";
import { EXTERNAL_CHANGE } from "./entryLinks.js";

/**
 * The text as `next`, in one step over what lies between the first and the last difference, so what keeps a place in the
 * rest (the caret, the link picker's words, the `@` menu) keeps it. Null when there is no difference.
 *
 * It isn't a step to undo, and what was typed before it isn't undone after it: an older step may lie over the new text
 * and would take that away.
 */
export function takeIn(state: EditorState, next: PMNode): Transaction | null {
  const { content } = state.doc;
  const start = content.findDiffStart(next.content);
  const end = content.findDiffEnd(next.content);
  if (start === null || end === null) return null;
  // Text repeated around the change is counted from both ends: once is enough.
  const twice = Math.max(0, start - Math.min(end.a, end.b));
  const tr = state.tr;
  const { failed } = tr.maybeStep(new ReplaceStep(start, end.a + twice, next.slice(start, end.b + twice)));
  if (failed || !tr.doc.content.eq(next.content)) {
    const whole = state.tr.replaceWith(0, content.size, next.content);
    return outside(whole);
  }
  return outside(tr);
}

// Without `preventClearDocument` TipTap makes an empty heading that comes while the whole text is selected a paragraph.
// `rebased` with a count over every item empties the history (`Branch.rebased`); typing after it starts a step of its own.
const outside = (tr: Transaction) => closeHistory(tr).setMeta(EXTERNAL_CHANGE, true).setMeta("addToHistory", false).setMeta("preventClearDocument", true).setMeta("rebased", Number.MAX_SAFE_INTEGER);
