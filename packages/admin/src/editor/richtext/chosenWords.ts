// The words the link picker is about (docs/spec/13-admin.md#rich-text): what is selected, or the link the caret is in.
// While the picker has the focus the browser draws no selection in the text, so a decoration marks them (a class, no
// inline style), and their place follows changes that arrive meanwhile. Setting and removing a link are one step each,
// and neither moves the selection.
import { Extension, type Editor } from "@tiptap/core";
import { closeHistory } from "@tiptap/pm/history";
import type { Mark, Node as PMNode, ResolvedPos } from "@tiptap/pm/model";
import { CellSelection } from "@tiptap/pm/tables";
import { AllSelection, Plugin, PluginKey, TextSelection, type EditorState } from "@tiptap/pm/state";
import { Decoration, DecorationSet } from "@tiptap/pm/view";
import type { LinkAttrs } from "./LinkPicker.js";

export interface Span {
  from: number;
  to: number;
}

/** What the picker links: some words, the whole of a link, or (nothing chosen) the caret's place. */
export interface ChosenWords {
  /** More than one where cells of a table are chosen. */
  spans: readonly Span[];
  text: string;
  /** The link they are, when they are inside one. */
  link: LinkAttrs | null;
}

const CHOSEN = new PluginKey<ChosenWords | null>("aroniaChosenWords");

const textOf = (doc: PMNode, spans: readonly Span[]) => spans.map((s) => doc.textBetween(s.from, s.to, " ", " ")).join(" ");

const linkOf = (marks: readonly Mark[]) => marks.find((m) => m.type.name === "link") ?? null;

/** The whole link around a place: its neighbours with an equal link, whatever other marks they have. */
function linkAround($pos: ResolvedPos, link: Mark): Span {
  const { parent } = $pos;
  const start = $pos.start();
  let index = $pos.index();
  if (index >= parent.childCount || !link.isInSet(parent.child(index).marks)) index--;
  let first = index;
  while (first > 0 && link.isInSet(parent.child(first - 1).marks)) first--;
  let last = index;
  while (last + 1 < parent.childCount && link.isInSet(parent.child(last + 1).marks)) last++;
  let from = start;
  for (let i = 0; i < first; i++) from += parent.child(i).nodeSize;
  let to = from;
  for (let i = first; i <= last; i++) to += parent.child(i).nodeSize;
  return { from, to };
}

/** What a press of Link is about, or null where a link can't be (a component, a code block). */
export function wordsToLink(state: EditorState): ChosenWords | null {
  const { selection, doc, schema } = state;
  const type = schema.marks["link"];
  if (!type) return null;
  const { $from, from, to, empty } = selection;
  const here = empty ? linkOf($from.marks()) : linkOf($from.nodeAfter?.marks ?? []);
  if (here && $from.parent.isTextblock) {
    const span = linkAround($from, here);
    if (span.from <= from && span.to >= to) return { spans: [span], text: textOf(doc, [span]), link: here.attrs as LinkAttrs };
  }
  if (empty) return $from.parent.isTextblock && $from.parent.type.allowsMarkType(type) ? { spans: [{ from, to }], text: "", link: null } : null;
  if (!(selection instanceof TextSelection || selection instanceof AllSelection || selection instanceof CellSelection)) return null;
  const spans = selection.ranges.map((r) => ({ from: r.$from.pos, to: r.$to.pos }));
  let allowed = false;
  for (const s of spans)
    doc.nodesBetween(s.from, s.to, (node) => {
      if (node.isTextblock && node.type.allowsMarkType(type)) allowed = true;
      return !allowed;
    });
  return allowed ? { spans, text: textOf(doc, spans), link: null } : null;
}

/** Marks the words in the text while the picker is open (null: no longer). */
export function markChosen(editor: Editor, words: ChosenWords | null): void {
  if (editor.isDestroyed || (words === null && !CHOSEN.getState(editor.state))) return;
  editor.view.dispatch(editor.state.tr.setMeta(CHOSEN, { words }).setMeta("addToHistory", false));
}

/** The marked words where they are now, or null when a change from outside took them away. */
function stillChosen(state: EditorState): ChosenWords | null {
  const words = CHOSEN.getState(state) ?? null;
  return words !== null && textOf(state.doc, words.spans) === words.text ? words : null;
}

/** Links the marked words, or puts `text` in as a link where nothing was chosen. False when they are gone. */
export function linkChosen(editor: Editor, attrs: LinkAttrs, text: string): boolean {
  const { state } = editor;
  const words = stillChosen(state);
  const type = state.schema.marks["link"];
  if (!words || !type) return false;
  const tr = closeHistory(state.tr);
  // A new mark with only these attributes: what the link had and isn't given is gone.
  const link = type.create(attrs);
  if (words.text.length === 0) {
    const { from, to } = words.spans[0]!;
    const marks = (state.storedMarks ?? tr.doc.resolve(from).marks()).filter((m) => m.type !== type);
    tr.replaceWith(from, to, state.schema.text(text, link.addToSet(marks)));
    tr.setSelection(TextSelection.create(tr.doc, from + text.length));
  } else for (const s of words.spans) tr.removeMark(s.from, s.to, type).addMark(s.from, s.to, link);
  editor.view.dispatch(tr);
  return true;
}

/** Takes the link off the marked words, which stay. */
export function unlinkChosen(editor: Editor): boolean {
  const { state } = editor;
  const words = stillChosen(state);
  const type = state.schema.marks["link"];
  if (!words || !type) return false;
  const tr = closeHistory(state.tr);
  for (const s of words.spans) tr.removeMark(s.from, s.to, type);
  editor.view.dispatch(tr);
  return true;
}

/** Where the marked words are drawn in the window, or null while they aren't. */
export function chosenBox(editor: Editor): { left: number; top: number; right: number; bottom: number } | null {
  if (editor.isDestroyed) return null;
  const boxes = [...editor.view.dom.querySelectorAll(".rt-chosen")].flatMap((el) => [...el.getClientRects()]);
  if (boxes.length === 0) return null;
  return { left: Math.min(...boxes.map((b) => b.left)), top: Math.min(...boxes.map((b) => b.top)), right: Math.max(...boxes.map((b) => b.right)), bottom: Math.max(...boxes.map((b) => b.bottom)) };
}

export const ChosenWordsMark = Extension.create({
  name: "aroniaChosenWords",
  addProseMirrorPlugins() {
    return [
      new Plugin<ChosenWords | null>({
        key: CHOSEN,
        state: {
          init: () => null,
          apply: (tr, words) => {
            const set = tr.getMeta(CHOSEN) as { words: ChosenWords | null } | undefined;
            if (set) return set.words;
            if (words === null || !tr.docChanged) return words;
            return { ...words, spans: words.spans.map((s) => ({ from: tr.mapping.map(s.from, 1), to: Math.max(tr.mapping.map(s.from, 1), tr.mapping.map(s.to, -1)) })) };
          },
        },
        props: {
          decorations: (state) => {
            const words = CHOSEN.getState(state);
            if (!words) return null;
            return DecorationSet.create(
              state.doc,
              words.spans.map((s) =>
                s.from === s.to
                  ? Decoration.widget(s.from, () => {
                      const caret = document.createElement("span");
                      caret.className = "rt-chosen rt-chosen-caret";
                      return caret;
                    })
                  : Decoration.inline(s.from, s.to, { class: "rt-chosen" }),
              ),
            );
          },
        },
      }),
    ];
  },
});
