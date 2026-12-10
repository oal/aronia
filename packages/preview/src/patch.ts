// The page following the form (M17-B, docs/spec/07-frontend.md#editing-on-the-page): while an editor types in a plain
// text field, the admin posts `aronia:patch` with the field's address, the value the form showed before (`previous`)
// and the new one, and the overlay writes the new text into the places on the page that show that field's value and
// nothing else. A server render after the autosave replaces what was patched. What can be patched:
//
// - a text node with a stega mark for the address, holding one marked piece (no other address, nothing after the mark
//   but whitespace) whose text, surrounding whitespace aside, is the previous value: its text changes, its whitespace
//   and its mark stay;
// - an element whose `data-aronia` names the address and whose only child is a text node without marks holding the
//   previous value (a front end that marks with `editable()`, or with stega off): that text changes.
//
// A node patched once keeps taking patches for its address (a refresh that rendered a saved value into it in place, as
// React does, leaves it the field's), so typing on after an autosave keeps the page following. Anything else (the value
// cut to a length, formatted, inside a longer text, in an attribute) waits for the server's render.

import { parseEditableRef } from "./editable.js";
import type { MarkIndex } from "./marks.js";
import { hasStega, stegaClean, stegaSplit } from "./stega.js";

/**
 * Admin to preview: a plain text field's value as the editor types (`previous`: the value the form showed before).
 * `locale` is null for an entry without variants, whose fields read the same in every locale the page shows.
 */
export interface PatchMessage {
  type: "aronia:patch";
  version: number;
  entry: string;
  locale: string | null;
  path: string;
  value: string;
  previous: string;
}

const DELIMITER = "⁤";

/** A node patched so far: the address it was patched for, and the whitespace around the value that is the page's own. */
export interface PatchedNode {
  address: string;
  lead: string;
  trail: string;
}

/** The nodes patched so far. */
export type PatchedNodes = WeakMap<Text, PatchedNode>;

/**
 * The whitespace around `previous` in `text` that is the page's own (a template's line breaks), not the value's: null
 * when `text`, surrounding whitespace aside, isn't `previous`. A value typed with a trailing space keeps it as the value's.
 */
function surrounding(text: string, previous: string): { lead: string; trail: string } | null {
  if (text.trim() !== previous.trim()) return null;
  if (text.trim().length === 0) return { lead: text.slice(0, Math.max(0, text.length - previous.length)), trail: "" };
  const textLead = /^\s*/.exec(text)![0].length;
  const textTrail = /\s*$/.exec(text)![0].length;
  const prevLead = /^\s*/.exec(previous)![0].length;
  const prevTrail = /\s*$/.exec(previous)![0].length;
  return { lead: text.slice(0, Math.max(0, textLead - prevLead)), trail: text.slice(text.length - Math.max(0, textTrail - prevTrail)) };
}

/** Whether an address (`entry:locale:path`) is the patch's field (any locale for an entry without variants). */
function names(ref: { entry: string; locale: string; path: string } | null, message: PatchMessage): boolean {
  return ref !== null && ref.entry === message.entry && ref.path === message.path && (message.locale === null || ref.locale === message.locale);
}

/** The page's own whitespace around the field's value in a node: as recorded when it was first patched, else found. */
function wrapping(text: string, message: PatchMessage, known: PatchedNode | undefined, address: string): { lead: string; trail: string } | null {
  return known?.address === address ? { lead: known.lead, trail: known.trail } : surrounding(text, message.previous);
}

/** The new data for a marked text node and its own whitespace, or null when it doesn't hold exactly the field's value. */
function patchedMarkedText(node: Text, message: PatchMessage, known: PatchedNode | undefined, address: string): { data: string; lead: string; trail: string } | null {
  const data = node.data;
  const segments = stegaSplit(data);
  const marked = segments.filter((segment) => segment.address !== null);
  if (marked.length !== 1 || !names(parseEditableRef(marked[0]!.address), message) || segments[0] !== marked[0]) return null;
  if (segments.slice(1).some((segment) => segment.text.trim().length > 0)) return null;
  const segment = marked[0]!;
  // The mark: the last U+2064 that opens one before the segment's end (its closing delimiter is the last character).
  const markStart = data.lastIndexOf(DELIMITER, segment.end - 2);
  if (markStart < segment.start) return null;
  const around = wrapping(stegaClean(data.slice(segment.start, markStart)), message, known, address);
  if (around === null) return null;
  return { data: around.lead + message.value + around.trail + data.slice(markStart), ...around };
}

/**
 * Applies a patch to the page: the marked text nodes (from the overlay's index) and the `data-aronia` elements that
 * hold exactly the field's value. Returns how many nodes it changed.
 */
export function applyPatch(doc: Document, marks: MarkIndex, message: PatchMessage, patched: PatchedNodes): number {
  const address = `${message.entry}:${message.locale ?? "*"}:${message.path}`;
  let changed = 0;
  const write = (node: Text, data: string, around: { lead: string; trail: string }) => {
    patched.set(node, { address, lead: around.lead, trail: around.trail });
    if (node.data !== data) {
      node.data = data;
      changed++;
    }
  };
  const seen = new Set<Text>();
  for (const region of marks.all()) {
    const node = region.node;
    if (node === null || seen.has(node) || !names(region.ref, message)) continue;
    seen.add(node);
    const next = patchedMarkedText(node, message, patched.get(node), address);
    if (next !== null) write(node, next.data, next);
  }
  for (const element of doc.querySelectorAll("[data-aronia]")) {
    if (!names(parseEditableRef(element.getAttribute("data-aronia")), message) || element.childNodes.length !== 1) continue;
    const node = element.firstChild as Text;
    if (node.nodeType !== 3 || hasStega(node.data)) continue;
    const around = wrapping(node.data, message, patched.get(node), address);
    if (around === null) continue;
    write(node, around.lead + message.value + around.trail, around);
  }
  return changed;
}
