// The caret where a person clicked on the page (docs/spec/13-admin.md#on-the-page): the overlay says which block of text was
// clicked and where in it, and the same place is found in the field's editor. The page's spaces and line breaks are the
// template's, so places are counted in the letters between them. Holds no rule.
import type { Editor } from "@tiptap/core";
import type { Node as PMNode } from "@tiptap/pm/model";

/** Where in a region's text the person clicked; the numbers count characters of `text`. */
export interface CaretPlace {
  text: string;
  /** How many blocks before it in the region have the same text. */
  nth: number;
  at: number;
  /** The word there. */
  from: number;
  to: number;
  /** A double-click: the word is selected. */
  select: boolean;
}

/** Reads the place in a focus message; undefined for anything else (an older overlay sends none). */
export function readCaretPlace(data: unknown): CaretPlace | undefined {
  if (typeof data !== "object" || data === null) return undefined;
  const m = data as { [key in keyof CaretPlace]?: unknown };
  const count = (n: unknown): n is number => typeof n === "number" && Number.isInteger(n) && n >= 0;
  if (typeof m.text !== "string" || !count(m.nth) || !count(m.at) || !count(m.from) || !count(m.to)) return undefined;
  const { length } = m.text;
  if (m.at > length || m.from > m.at || m.to < m.at || m.to > length) return undefined;
  return { text: m.text, nth: m.nth, at: m.at, from: m.from, to: m.to, select: m.select === true };
}

const squeeze = (text: string) => text.replace(/\s+/g, "");

/** The place in `whole` after `letters` of its letters; past the spaces that follow when the place is before a letter. */
function after(whole: string, letters: number, before: boolean): number {
  let i = 0;
  for (let seen = 0; i < whole.length && seen < letters; i++) if (!/\s/.test(whole[i]!)) seen++;
  if (before) while (i < whole.length && /\s/.test(whole[i]!)) i++;
  return i;
}

/** The place in an editor's texts (one for each block of a rich text, one for a plain field), or null when none has it. */
export function findPlace(texts: readonly string[], place: CaretPlace): { block: number; from: number; to: number } | null {
  const wanted = squeeze(place.text);
  if (wanted.length === 0) return null;
  const same = texts.flatMap((text, block) => (squeeze(text) === wanted ? [block] : []));
  let block = same[Math.min(place.nth, same.length - 1)];
  let skipped = 0;
  // A plain field of several lines, drawn as a paragraph for each.
  if (block === undefined && texts.length === 1) {
    const whole = squeeze(texts[0]!);
    skipped = whole.indexOf(wanted);
    for (let n = 0; n < place.nth && skipped >= 0; n++) {
      const next = whole.indexOf(wanted, skipped + 1);
      if (next < 0) break;
      skipped = next;
    }
    if (skipped >= 0) block = 0;
  }
  if (block === undefined) return null;
  const whole = texts[block]!;
  const to = (offset: number, before: boolean) => after(whole, skipped + squeeze(place.text.slice(0, offset)).length, before);
  if (place.select && place.to > place.from) return { block, from: to(place.from, true), to: to(place.to, false) };
  const at = to(place.at, place.at === 0 || /\s/.test(place.text[place.at - 1]!));
  return { block, from: at, to: at };
}

/** The text blocks of a rich text, each with where its characters are. */
function blocksOf(doc: PMNode): { text: string; positions: number[] }[] {
  const blocks: { text: string; positions: number[] }[] = [];
  doc.descendants((node, pos) => {
    if (!node.isTextblock) return true;
    let text = "";
    const positions: number[] = [];
    node.forEach((child, offset) => {
      const start = pos + 1 + offset;
      const piece = child.isText ? child.text! : "\n";
      for (let i = 0; i < piece.length; i++) positions.push(start + i);
      text += piece;
    });
    positions.push(pos + 1 + node.content.size);
    blocks.push({ text, positions });
    return false;
  });
  return blocks;
}

/** The TipTap editor of a rich text's element, which it puts there itself. */
const editorOf = (element: HTMLElement) => (element as HTMLElement & { editor?: Editor }).editor;

/** Puts the caret (or the selection) at the place, in a field's element that has the focus; at its end when the text isn't there. */
export function putCaret(element: HTMLElement, place: CaretPlace): void {
  const editor = editorOf(element);
  if (editor) {
    const blocks = blocksOf(editor.state.doc);
    const found = findPlace(blocks.map((b) => b.text), place);
    if (found === null) editor.commands.focus("end", { scrollIntoView: true });
    else {
      const { positions } = blocks[found.block]!;
      editor.chain().focus(null, { scrollIntoView: false }).setTextSelection({ from: positions[found.from]!, to: positions[found.to]! }).scrollIntoView().run();
    }
    return;
  }
  if (!(element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement)) return;
  const { value } = element;
  const found = findPlace([value], place) ?? { from: value.length, to: value.length };
  try {
    element.setSelectionRange(found.from, found.to);
  } catch {
    // An input without a caret (a date, a number).
  }
}

/** Types what was pressed while a rich text's editor was on its way, where its caret is. */
export function typeInto(element: HTMLElement, text: string): void {
  const editor = editorOf(element);
  if (editor && text.length > 0) editor.view.dispatch(editor.state.tr.insertText(text));
}
