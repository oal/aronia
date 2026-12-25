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
// A node patched once keeps taking patches for its address while it holds the previous value or a value the field has
// had in this page's patches (a refresh that rendered an autosaved value into it in place, as React does), so typing on
// after an autosave keeps the page following; a node a later render filled with something else (the value reformatted,
// cut) is left alone. Anything else (the value cut to a length, formatted, inside a longer text, in an attribute) waits
// for the server's render.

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

/** How many of a field's values the page remembers (the values a node it patched may hold after a refresh). */
const REMEMBERED = 64;

/** What a placeholder hint's span looked like before its hint was hidden by an edit or patch. */
export interface HintNode {
  text: string;
  className: string | null;
  kind: string | null;
  role: string | null;
  ariaLabel: string | null;
}

/** The nodes patched so far, the values each field has had in the patches (and edits) this page took, and hints. */
export class PatchMemory {
  readonly nodes = new WeakMap<Text, PatchedNode>();
  private readonly values = new Map<string, string[]>();
  private readonly hints = new WeakMap<Text, HintNode>();

  /** Notes values a field has had (by address, `entry:locale:path` with `*` for any locale). */
  remember(address: string, ...values: string[]): void {
    const list = this.values.get(address) ?? [];
    for (const value of values) {
      const at = list.indexOf(value);
      if (at >= 0) list.splice(at, 1);
      list.push(value);
    }
    if (list.length > REMEMBERED) list.splice(0, list.length - REMEMBERED);
    this.values.set(address, list);
  }

  /** Whether the field had the value in this page's patches. */
  had(address: string, value: string): boolean {
    return this.values.get(address)?.includes(value) ?? false;
  }

  /** A node now holding the field's value (patched, or edited in place), with the page's own whitespace around it. */
  take(node: Text, address: string, lead: string, trail: string): void {
    this.nodes.set(node, { address, lead, trail });
  }

  /** Remembers the hint a placeholder span showed, before an edit or patch hides it, so an empty value restores it. */
  rememberHint(node: Text, element: Element): void {
    if (this.hints.has(node) || !element.hasAttribute("data-aronia-hint")) return;
    this.hints.set(node, {
      text: element.textContent ?? "",
      className: element.getAttribute("class"),
      kind: element.getAttribute("data-kind"),
      role: element.getAttribute("role"),
      ariaLabel: element.getAttribute("aria-label"),
    });
  }

  /** The hint a node was, if it ever was one. */
  hintOf(node: Text): HintNode | null {
    return this.hints.get(node) ?? null;
  }
}

function showHint(element: Element, hint: HintNode): void {
  for (const [name, value] of [["class", hint.className], ["data-kind", hint.kind], ["role", hint.role], ["aria-label", hint.ariaLabel]] as const) {
    if (value === null) element.removeAttribute(name);
    else element.setAttribute(name, value);
  }
  element.setAttribute("data-aronia-hint", "");
}

/** Strips a hint's class and attributes from its span, leaving a value (or a site's own classes) in place. */
export function hideHint(element: Element): void {
  element.removeAttribute("data-aronia-hint");
  element.removeAttribute("data-kind");
  element.removeAttribute("role");
  element.removeAttribute("aria-label");
  const classes = (element.getAttribute("class") ?? "").split(/\s+/).filter((c) => c.length > 0 && c !== "aronia-hint");
  if (classes.length > 0) element.setAttribute("class", classes.join(" "));
  else element.removeAttribute("class");
}

/** The address patches for a field use: any locale (`*`) for an entry without variants. */
export function patchAddress(entry: string, locale: string | null, path: string): string {
  return `${entry}:${locale ?? "*"}:${path}`;
}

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

/**
 * The page's own whitespace around the field's value in a node: as recorded when it was first patched, while the node
 * still holds the previous value or one the field has had; else found around the previous value.
 */
function wrapping(text: string, message: PatchMessage, known: PatchedNode | undefined, address: string, memory: PatchMemory): { lead: string; trail: string } | null {
  if (known?.address === address) {
    // The whitespace recorded, or (a render wrote the node with other whitespace) the whitespace it has now.
    const same = text.startsWith(known.lead) && text.endsWith(known.trail) && text.length >= known.lead.length + known.trail.length;
    const lead = same ? known.lead : /^\s*/.exec(text)![0];
    const trail = same ? known.trail : text.length > lead.length ? /\s*$/.exec(text)![0] : "";
    const core = text.slice(lead.length, text.length - trail.length);
    if (core === message.previous || memory.had(address, core)) return { lead, trail };
  }
  return surrounding(text, message.previous);
}

/** The new data for a marked text node and its own whitespace, or null when it doesn't hold exactly the field's value. */
function patchedMarkedText(node: Text, message: PatchMessage, known: PatchedNode | undefined, address: string, memory: PatchMemory): { data: string; lead: string; trail: string } | null {
  const data = node.data;
  const segments = stegaSplit(data);
  const marked = segments.filter((segment) => segment.address !== null);
  if (marked.length !== 1 || !names(parseEditableRef(marked[0]!.address), message) || segments[0] !== marked[0]) return null;
  if (segments.slice(1).some((segment) => segment.text.trim().length > 0)) return null;
  const segment = marked[0]!;
  // The mark: the last U+2064 that opens one before the segment's end (its closing delimiter is the last character).
  const markStart = data.lastIndexOf(DELIMITER, segment.end - 2);
  if (markStart < segment.start) return null;
  const around = wrapping(stegaClean(data.slice(segment.start, markStart)), message, known, address, memory);
  if (around === null) return null;
  return { data: around.lead + message.value + around.trail + data.slice(markStart), ...around };
}

/**
 * Applies a patch to the page: the marked text nodes (from the overlay's index) and the `data-aronia` elements that
 * hold exactly the field's value, except nodes `skip` names (the region being edited in place). Returns how many nodes
 * it changed.
 */
export function applyPatch(doc: Document, marks: MarkIndex, message: PatchMessage, memory: PatchMemory, skip: (node: Text) => boolean = () => false): number {
  const address = patchAddress(message.entry, message.locale, message.path);
  memory.remember(address, message.previous);
  let changed = 0;
  const write = (node: Text, data: string, around: { lead: string; trail: string }) => {
    memory.take(node, address, around.lead, around.trail);
    if (node.data !== data) {
      node.data = data;
      changed++;
    }
  };
  const seen = new Set<Text>();
  for (const region of marks.all()) {
    const node = region.node;
    if (node === null || seen.has(node) || !names(region.ref, message) || skip(node)) continue;
    seen.add(node);
    const next = patchedMarkedText(node, message, memory.nodes.get(node), address, memory);
    if (next !== null) write(node, next.data, next);
  }
  for (const element of doc.querySelectorAll("[data-aronia]")) {
    if (!names(parseEditableRef(element.getAttribute("data-aronia")), message) || element.childNodes.length !== 1) continue;
    const node = element.firstChild as Text;
    if (node.nodeType !== 3 || hasStega(node.data) || skip(node)) continue;
    if (element.hasAttribute("data-aronia-hint")) {
      // The form typed into an empty field shown as a hint: hide the hint and show the value (or keep the hint).
      if (message.previous !== "" || message.value === "" || element.getAttribute("data-kind") !== "text") continue;
      memory.rememberHint(node, element);
      memory.take(node, address, "", "");
      hideHint(element);
      if (node.data !== message.value) {
        node.data = message.value;
        changed++;
      }
      continue;
    }
    const around = wrapping(node.data, message, memory.nodes.get(node), address, memory);
    if (around === null) continue;
    const hint = memory.hintOf(node);
    if (hint !== null && message.value === "") {
      // Cleared back to empty on a node that was a hint before: show the hint again.
      showHint(element, hint);
      memory.take(node, address, "", "");
      if (node.data !== hint.text) {
        node.data = hint.text;
        changed++;
      }
      continue;
    }
    write(node, around.lead + message.value + around.trail, around);
  }
  memory.remember(address, message.value);
  return changed;
}
