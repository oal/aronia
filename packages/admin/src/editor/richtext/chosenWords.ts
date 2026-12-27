// The words the link picker is about (docs/spec/13-admin.md#rich-text): what is selected, or the link the caret is in.
// While the picker has the focus the browser draws no selection in the text, so a decoration marks them (a class, no
// inline style), and their place follows changes that arrive meanwhile. Setting and removing a link are one step each,
// and neither moves the selection.
import { Extension, type Editor } from "@tiptap/core";
import { closeHistory } from "@tiptap/pm/history";
import type { Mark, MarkType, Node as PMNode, ResolvedPos } from "@tiptap/pm/model";
import { CellSelection } from "@tiptap/pm/tables";
import { AllSelection, Plugin, PluginKey, Selection, TextSelection, type EditorState, type Transaction } from "@tiptap/pm/state";
import { Decoration, DecorationSet } from "@tiptap/pm/view";
import type { JsonValue } from "@aronia-cms/client";
import { canonical } from "../../model/diff.js";
import { identityOf } from "../../model/patch.js";
import type { Box } from "../../pages/preview/fieldPlacement.js";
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
  /** A change from outside took them, or the caret's place, away: nothing can be linked any more. */
  gone?: boolean;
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

/** The caret's place at a position, or null where text can't be linked. */
function caretAt($pos: ResolvedPos, type: MarkType): ChosenWords | null {
  return $pos.parent.isTextblock && $pos.parent.type.allowsMarkType(type) ? { spans: [{ from: $pos.pos, to: $pos.pos }], text: "", link: null } : null;
}

/** What a press of Link is about, or null where a link can't be (a component, a code block). */
export function wordsToLink(state: EditorState): ChosenWords | null {
  const { selection, doc, schema } = state;
  const type = schema.marks["link"];
  if (!type) return null;
  const { $from, $to, empty } = selection;
  let { from, to } = selection;
  // The space a double click takes along isn't part of the link it is beside.
  if (!empty && $from.sameParent($to) && $from.parent.isTextblock) {
    const text = doc.textBetween(from, to, undefined, "\ufffc");
    if (text.trim() !== "") {
      from += text.length - text.trimStart().length;
      to -= text.length - text.trimEnd().length;
    }
  }
  const $first = doc.resolve(from);
  const here = empty ? linkOf($from.marks()) : linkOf($first.nodeAfter?.marks ?? []);
  if (here && $first.parent.isTextblock) {
    const span = linkAround($first, here);
    if (span.from <= from && span.to >= to) return { spans: [span], text: textOf(doc, [span]), link: here.attrs as LinkAttrs };
  }
  if (empty) return caretAt($from, type);
  if (!(selection instanceof TextSelection || selection instanceof AllSelection || selection instanceof CellSelection)) return null;
  const spans = selection.ranges.map((r) => ({ from: r.$from.pos, to: r.$to.pos }));
  const text = textOf(doc, spans);
  // Only spaces are no words: a link on them couldn't be seen. The title goes in after them.
  if (text.trim() === "") return caretAt(Selection.near(selection.ranges[0]!.$to, -1).$to, type);
  let allowed = false;
  for (const s of spans)
    doc.nodesBetween(s.from, s.to, (node) => {
      if (node.isTextblock && node.type.allowsMarkType(type)) allowed = true;
      return !allowed;
    });
  return allowed ? { spans, text, link: null } : null;
}

/** Marks the words in the text while the picker is open (null: no longer). */
export function markChosen(editor: Editor, words: ChosenWords | null): void {
  if (editor.isDestroyed || (words === null && !CHOSEN.getState(editor.state))) return;
  editor.view.dispatch(editor.state.tr.setMeta(CHOSEN, { words }).setMeta("addToHistory", false));
}

/** The marked words where they are now, with whether they are gone; null while nothing is marked. */
export const chosenNow = (state: EditorState): ChosenWords | null => CHOSEN.getState(state) ?? null;

/** The marked words, or null when they can't be changed: a change from outside took them away, or the field is read-only now. */
function stillChosen(editor: Editor): ChosenWords | null {
  const words = chosenNow(editor.state);
  return words !== null && !words.gone && editor.isEditable ? words : null;
}

/** The links on some words, each with how much of them it covers. A page's title in one, read again, is no change to it. */
function linksOn(doc: PMNode, spans: readonly Span[]): string {
  const runs: { link: string; length: number }[] = [];
  for (const { from, to } of spans)
    doc.nodesBetween(from, to, (node, pos) => {
      if (!node.isInline) return;
      const link = canonical(identityOf((linkOf(node.marks)?.attrs ?? null) as JsonValue) ?? null);
      const length = Math.min(to, pos + node.nodeSize) - Math.max(from, pos);
      const last = runs.at(-1);
      if (last?.link === link) last.length += length;
      else runs.push({ link, length });
    });
  return JSON.stringify(runs);
}

/** The words after a change to the text. Words are gone when they, or the links on them, changed; so is the caret's place when the text on both sides of it is. */
function follow(words: ChosenWords, tr: Transaction): ChosenWords {
  if (words.gone) return words;
  if (words.text.length === 0) {
    const place = tr.mapping.mapResult(words.spans[0]!.from, 1);
    return { ...words, spans: [{ from: place.pos, to: place.pos }], gone: place.deletedAcross };
  }
  const spans = words.spans.map((s) => {
    const from = tr.mapping.map(s.from, 1);
    return { from, to: Math.max(from, tr.mapping.map(s.to, -1)) };
  });
  return { ...words, spans, gone: textOf(tr.doc, spans) !== words.text || linksOn(tr.doc, spans) !== linksOn(tr.before, words.spans) };
}

/** Links the marked words, or puts `text` in as a link where nothing was chosen. False when they are gone, or read-only. */
export function linkChosen(editor: Editor, attrs: LinkAttrs, text: string): boolean {
  const { state } = editor;
  const words = stillChosen(editor);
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
  const words = stillChosen(editor);
  const type = state.schema.marks["link"];
  if (!words || !type) return false;
  const tr = closeHistory(state.tr);
  for (const s of words.spans) tr.removeMark(s.from, s.to, type);
  editor.view.dispatch(tr);
  return true;
}

/** Where something is drawn in the window, and what scrolls it there (null: the page). */
export interface Drawn extends Box {
  scroller: HTMLElement | null;
  /** The height of the text's tools, which stay at the top of what scrolls. */
  tools: number;
}

/** Where the marked words are drawn, or null while they aren't. */
export function chosenBox(editor: Editor): Drawn | null {
  if (editor.isDestroyed) return null;
  const boxes = [...editor.view.dom.querySelectorAll(".rt-chosen")].flatMap((el) => [...el.getClientRects()]);
  if (boxes.length === 0) return null;
  let scroller = editor.view.dom.parentElement;
  while (scroller && !(/auto|scroll/.test(getComputedStyle(scroller).overflowY) && scroller !== document.body)) scroller = scroller.parentElement;
  return { left: Math.min(...boxes.map((b) => b.left)), top: Math.min(...boxes.map((b) => b.top)), right: Math.max(...boxes.map((b) => b.right)), bottom: Math.max(...boxes.map((b) => b.bottom)), scroller: scroller === document.documentElement ? null : scroller, tools: editor.view.dom.closest(".rt")?.querySelector<HTMLElement>(".rt-toolbar")?.offsetHeight ?? 0 };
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
            return words === null || !tr.docChanged ? words : follow(words, tr);
          },
        },
        props: {
          decorations: (state) => {
            const words = CHOSEN.getState(state);
            if (!words || words.gone) return null;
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
