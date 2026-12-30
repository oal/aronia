// Editing on the page (M17-C, docs/spec/07-frontend.md#editing-on-the-page): in the admin's pane, a double-click on a
// region holding a plain text field's value (or Enter on one with keyboard focus) turns it into an editor in place, and
// every change goes to the admin as `aronia:edit`, which sets the field through the editor session as typing in the
// form does. The site never writes: its preview token stays read-only.
//
// What can be edited: a text node with one stega mark for the field (nothing after it but whitespace) that is its
// element's only content, or a `data-aronia` element whose only content is a text node, unmarked or marked with the
// attribute's address; its field is in
// the admin's last `aronia:fields` (the open form's fields it takes from the page), for the form's entry and locale.
//
// How the page's DOM is handled: the region's element gets `contenteditable` (and `role`, `aria-label`) for the edit's
// length, and its children are set aside but the text node, whose data becomes the bare value (the mark and the
// template's whitespace go, so the caret can't land inside the invisible mark). When the edit ends the element's
// children are put back as they were, the same nodes, with the text node holding the template's whitespace, the new
// value and its mark again, and the attributes as they were: the framework finds the nodes it rendered.

import { caretAt, wordAt } from "./caret.js";
import { parseEditableRef } from "./editable.js";
import { cleanSelectedText, type MarkRegion } from "./marks.js";
import { hideHint } from "./patch.js";
import { hasStega, stegaSplit } from "./stega.js";

type EditableRef = { entry: string; locale: string; path: string };

/** A field the admin takes edits for from the page: its form path, label (in the admin's language), and lines. */
export interface EditableField {
  path: string;
  label: string;
  multiLine: boolean;
}

/**
 * What the overlay announces as an edit starts and ends, in the admin's language; `{label}` is the field's label. The
 * overlay has no catalogue of its own: without these it says it in plain English.
 */
export interface EditMessages {
  start?: string;
  startMultiLine?: string;
  commit?: string;
  cancel?: string;
  /** Beside a link that holds a field (M17-C3): how to reach the field, since a plain click follows the link. */
  linkHint?: string;
  /** Beside a link a tap just selected (`open: "tap"`): how to follow it. */
  followHint?: string;
}

/**
 * How the admin opens a region's field over the page: `double`, a double-click, Enter or
 * Alt-click on a region that isn't edited in place; `tap`, on a phone, where a tap selects the region (one inside a link
 * too) and the admin offers to edit it.
 */
export type OpenMode = "double" | "tap";

/** Admin to preview: the open form's entry, locale (null for an entry without variants) and the fields it takes from the page. */
export interface FieldsMessage {
  type: "aronia:fields";
  version: number;
  entry: string;
  locale: string | null;
  editable: EditableField[];
  messages?: EditMessages;
  /** Whether and how the admin opens fields over the page; left out where it doesn't (the editor's pane, an older admin). */
  open?: OpenMode;
}

/** Preview to admin: a region's text edited in place (`start`, each `input`, then `commit`, which carries the final value, or `cancel`). */
export interface EditMessage {
  type: "aronia:edit";
  version: number;
  entry: string;
  locale: string;
  path: string;
  value: string;
  phase: "start" | "input" | "commit" | "cancel";
}

const DELIMITER = "⁤";

/** Reads a fields message of this protocol version: null for anything else. */
export function readFields(data: unknown, version: number): FieldsMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; entry?: unknown; locale?: unknown; editable?: unknown; messages?: unknown; open?: unknown };
  if (m.type !== "aronia:fields" || m.version !== version) return null;
  if (typeof m.entry !== "string" || m.entry.length === 0 || (m.locale !== null && typeof m.locale !== "string") || !Array.isArray(m.editable)) return null;
  const editable: EditableField[] = [];
  for (const item of m.editable as unknown[]) {
    if (typeof item !== "object" || item === null) continue;
    const f = item as { path?: unknown; label?: unknown; multiLine?: unknown };
    if (typeof f.path === "string" && f.path.length > 0) editable.push({ path: f.path, label: typeof f.label === "string" ? f.label : f.path, multiLine: f.multiLine === true });
  }
  const messages: EditMessages = {};
  if (typeof m.messages === "object" && m.messages !== null) {
    for (const key of ["start", "startMultiLine", "commit", "cancel", "linkHint", "followHint"] as const) {
      const text = (m.messages as Record<string, unknown>)[key];
      if (typeof text === "string") messages[key] = text;
    }
  }
  return { type: "aronia:fields", version, entry: m.entry, locale: m.locale, editable, messages, ...(m.open === "double" || m.open === "tap" ? { open: m.open } : {}) };
}

/** A region that can be edited: the element made editable, the text node holding the value, and its field. */
export interface EditTarget {
  element: HTMLElement;
  node: Text;
  ref: EditableRef;
  field: EditableField;
  /** The region is a placeholder hint (docs/spec/07-frontend.md#field-hints): empty, edited from "". */
  placeholder?: boolean;
}

/** An element's children that show something (comments and whitespace-only text aside). */
function contentOf(element: Element): Node[] {
  return [...element.childNodes].filter((child) => child.nodeType === 1 || (child.nodeType === 3 && (child as Text).data.trim().length > 0));
}

/** Whether a text node holds one marked piece and nothing after its mark but whitespace. */
function holdsOneMarkedValue(node: Text): boolean {
  const segments = stegaSplit(node.data);
  return segments.length > 0 && segments[0]!.address !== null && segments.slice(1).every((s) => s.address === null && s.text.trim().length === 0);
}

/**
 * The region at an element that can be edited, or null: an attributed region (the innermost `data-aronia` around it)
 * whose only content is a text node (unmarked, or holding one value marked with the attribute's address), else the region found from a mark (`region`) whose text node holds
 * one marked value and is its element's only content; its field in the last `aronia:fields`, for the same entry and
 * locale (any locale for an entry without variants).
 */
export function findEditTarget(target: Element | null, region: MarkRegion | null, fields: FieldsMessage | null): EditTarget | null {
  if (target === null || fields === null) return null;
  let element: HTMLElement | null = null;
  let node: Text | null = null;
  let ref: EditableRef | null = null;
  const attributed = typeof target.closest === "function" ? target.closest<HTMLElement>("[data-aronia]") : null;
  if (attributed) {
    ref = parseEditableRef(attributed.getAttribute("data-aronia"));
    if (attributed.hasAttribute("data-aronia-hint")) {
      const field = ref ? offers(fields, ref) : null;
      const content = contentOf(attributed);
      const hintNode = content.length === 1 && content[0]!.nodeType === 3 ? (content[0] as Text) : null;
      return ref && field && hintNode ? { element: attributed, node: hintNode, ref, field, placeholder: true } : null;
    }
    const content = contentOf(attributed);
    // Its text unmarked (stega off), or marked with the attribute's own address (both on).
    const text = content.length === 1 && content[0]!.nodeType === 3 ? (content[0] as Text) : null;
    if (ref && text && (!hasStega(text.data) || (holdsOneMarkedValue(text) && stegaSplit(text.data)[0]!.address === attributed.getAttribute("data-aronia")))) {
      element = attributed;
      node = text;
    }
  } else if (region?.node && region.element === region.node.parentElement && holdsOneMarkedValue(region.node)) {
    const content = contentOf(region.element);
    if (content.length === 1 && content[0] === region.node) {
      element = region.element as HTMLElement;
      node = region.node;
      ref = region.ref;
    }
  }
  if (element === null || node === null || ref === null) return null;
  const field = offers(fields, ref);
  return field ? { element, node, ref, field } : null;
}

/** The field a fields message offers for a region's address (same entry and locale, any locale for an entry without variants), or null. */
export function offers(fields: FieldsMessage, ref: EditableRef): EditableField | null {
  if (ref.entry !== fields.entry || (fields.locale !== null && ref.locale !== fields.locale)) return null;
  return fields.editable.find((f) => f.path === ref.path) ?? null;
}

/** The text a person sees in an element being edited: line breaks for `<br>` and the blocks an editor may insert. */
function readText(element: Element, nbsp: boolean): string {
  let out = "";
  const walk = (parent: Node) => {
    for (let child = parent.firstChild; child !== null; child = child.nextSibling) {
      if (child.nodeType === 3) out += (child as Text).data;
      else if (child.nodeType === 1) {
        const tag = (child as Element).tagName;
        if (tag === "BR") {
          // The placeholder an emptied editable keeps isn't a line.
          if (child !== element.lastChild) out += "\n";
        } else {
          if ((tag === "DIV" || tag === "P") && out.length > 0 && !out.endsWith("\n")) out += "\n";
          walk(child);
        }
      }
    }
  };
  walk(element);
  const clean = cleanSelectedText(out);
  // A browser writes spaces it would otherwise collapse as no-break spaces: the value's own are kept.
  return nbsp ? clean : clean.replace(/ /g, " ");
}

/** The attributes an edit sets on the region's element, put back as they were when it ends. */
const EDIT_ATTRIBUTES = ["contenteditable", "role", "aria-label", "aria-multiline", "data-aronia-editing", "spellcheck"] as const;
/** The attributes a hint's span carries, restored with the hint or removed once it holds a value (class among them). */
const HINT_ATTRIBUTES = ["class", "data-aronia-hint", "data-kind", "role", "aria-label"] as const;

export interface InPlaceEditOptions {
  doc: Document;
  target: EditTarget;
  /** Posts the edit's message to the admin. */
  post: (phase: EditMessage["phase"], value: string) => void;
  /** Announces a short status in the overlay's live region. */
  announce: (text: string) => void;
  messages: EditMessages;
  /** The point the edit started at, for the caret; `select` (a double-click) selects the word there. */
  point?: { x: number; y: number; select: boolean };
  /** Called once the edit ended and the page's DOM is back as it was (with the new value). */
  onEnd: (result: { phase: "commit" | "cancel"; value: string; node: Text; lead: string; trail: string }) => void;
}

function fill(template: string, label: string): string {
  return template.replace(/\{label\}/g, label);
}

/** One edit in place, from the double-click to Enter, a blur or Escape. */
export class InPlaceEdit {
  readonly element: HTMLElement;
  private readonly node: Text;
  private readonly children: Node[];
  private readonly attributes = new Map<string, string | null>();
  private readonly lead: string;
  private readonly trail: string;
  private readonly mark: string;
  private readonly after: string;
  readonly startValue: string;
  private last: string;
  private ended = false;
  private readonly nbsp: boolean;
  private readonly listeners: [string, EventListener][] = [];
  /** The text node as the person's typing left it, and the caret in it. */
  private typed = "";
  private caret: { from: number; to: number } | null = null;
  private watch: MutationObserver | null = null;
  /** The person's own change is on its way: a page's own `input` listener may let the observer run before `onInput`. */
  private typing = false;
  /** An input method is composing: `typed` and `caret` are as they were before its words. */
  private composing = false;
  /** The hint a placeholder target showed, restored when the edit ends empty. */
  private readonly hintText: string | null = null;

  constructor(private readonly options: InPlaceEditOptions) {
    const { target } = options;
    this.element = target.element;
    this.node = target.node;
    this.children = [...this.element.childNodes];
    if (target.placeholder === true) {
      // A hint is empty: its text is the placeholder, not a value, and editing starts from "". `end` puts its hint
      // back with its attributes, or leaves the typed value with the hint attributes removed.
      this.hintText = this.node.data;
      for (const name of HINT_ATTRIBUTES) this.attributes.set(name, this.element.getAttribute(name));
      this.lead = "";
      this.trail = "";
      this.startValue = "";
      this.mark = "";
      this.after = "";
      this.last = "";
      this.nbsp = false;
      return;
    }
    const data = this.node.data;
    let text = data;
    let mark = "";
    let after = "";
    const first = stegaSplit(data)[0];
    if (first && first.address !== null) {
      const markStart = data.lastIndexOf(DELIMITER, first.end - 2);
      text = data.slice(0, markStart);
      mark = data.slice(markStart, first.end);
      after = data.slice(first.end);
    }
    this.lead = /^\s*/.exec(text)![0];
    this.trail = text.length > this.lead.length ? /\s*$/.exec(text)![0] : "";
    this.startValue = text.slice(this.lead.length, text.length - this.trail.length);
    this.mark = mark;
    this.after = after;
    this.last = this.startValue;
    this.nbsp = this.startValue.includes(" ");
  }

  get multiLine(): boolean {
    return this.options.target.field.multiLine;
  }

  start(): void {
    const { element, node, options } = this;
    const { doc, target, messages } = options;
    for (const name of EDIT_ATTRIBUTES) if (!this.attributes.has(name)) this.attributes.set(name, element.getAttribute(name));
    // Only the value while it is edited: the template's whitespace and the mark (or the hint's text) are set aside.
    element.replaceChildren(node);
    node.data = this.startValue;
    element.setAttribute("contenteditable", "plaintext-only");
    // A browser without plain-text editing: rich editing, kept plain by the handlers below (paste, drop, formatting).
    if (element.contentEditable !== "plaintext-only") element.setAttribute("contenteditable", "true");
    element.setAttribute("role", "textbox");
    element.setAttribute("aria-label", target.field.label);
    if (this.multiLine) element.setAttribute("aria-multiline", "true");
    else element.removeAttribute("aria-multiline");
    element.setAttribute("data-aronia-editing", "");
    this.on("keydown", (event) => this.onKey(event as KeyboardEvent));
    this.on("input", () => this.onInput());
    this.on("paste", (event) => this.onPaste(event as ClipboardEvent));
    this.on("drop", (event) => event.preventDefault());
    this.on("beforeinput", (event) => this.onBeforeInput(event as InputEvent));
    this.on("focusout", () => this.end("commit"));
    element.focus({ preventScroll: true });
    this.placeCaret(doc);
    this.guard(doc);
    options.post("start", this.startValue);
    const startText = this.multiLine ? (messages.startMultiLine ?? messages.start) : messages.start;
    options.announce(fill(startText ?? (this.multiLine ? "Editing {label}. Ctrl+Enter saves, Escape cancels." : "Editing {label}. Enter saves, Escape cancels."), target.field.label));
  }

  /**
   * A refresh that was under way as the edit started still renders: it writes the text anew, which takes the caret to its
   * start, so the next words would go there. What the person has typed, and their caret, are put back at once. Words an input
   * method is still composing are left out, as it writes them whole when it is done.
   */
  private guard(doc: Document): void {
    const { node } = this;
    const Observer = doc.defaultView?.MutationObserver;
    if (!Observer) return;
    this.typed = node.data;
    const keepCaret = () => {
      if (this.composing) return;
      const selection = doc.getSelection?.();
      if (!selection || selection.anchorNode === null || !this.element.contains(selection.anchorNode)) return;
      // In another line's node the caret stays where it is, whatever is written here.
      if (selection.anchorNode !== node || selection.focusNode !== node) this.caret = null;
      else if (node.data === this.typed) this.caret = { from: selection.anchorOffset, to: selection.focusOffset };
    };
    keepCaret();
    this.on("compositionstart", () => {
      keepCaret();
      this.composing = true;
    });
    this.on("compositionend", () => {
      this.composing = false;
      this.typed = node.data;
    });
    this.watch = new Observer(() => {
      if (this.ended || this.typing || !node.isConnected) return;
      // A render writes the value with its mark. Anything else is the person's, by a spelling tool, say.
      if (this.mark.length > 0 && !hasStega(node.data)) return;
      if (node.data !== this.typed) node.data = this.typed;
      this.watch?.takeRecords();
      const { caret } = this;
      const { length } = node.data;
      if (caret) doc.getSelection?.()?.setBaseAndExtent(node, Math.min(caret.from, length), node, Math.min(caret.to, length));
    });
    this.watch.observe(node, { characterData: true });
    this.keepCaret = keepCaret;
    doc.addEventListener("selectionchange", keepCaret);
  }

  private keepCaret: () => void = () => {};

  private on(type: string, listener: EventListener): void {
    this.element.addEventListener(type, listener);
    this.listeners.push([type, listener]);
  }

  /** The caret where the person clicked, or the word there selected (else the caret at the end). */
  private placeCaret(doc: Document): void {
    const selection = doc.getSelection?.();
    if (!selection) return;
    const range = doc.createRange();
    const point = this.options.point;
    const at = point ? caretAt(doc, point.x, point.y) : null;
    const { length } = this.node.data;
    const start = at && at.node === this.node ? Math.min(at.offset, length) : length;
    const { from, to } = point?.select && start < length ? wordAt(this.node.data, start) : { from: start, to: start };
    range.setStart(this.node, from);
    range.setEnd(this.node, to);
    selection.removeAllRanges();
    selection.addRange(range);
  }

  private onKey(event: KeyboardEvent): void {
    // The site's own key handlers (and the overlay's Enter to start) don't act on keys typed here.
    event.stopPropagation();
    if (event.key === "Escape") {
      event.preventDefault();
      this.end("cancel");
    } else if (event.key === "Enter" && !event.isComposing && (!this.multiLine || event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      this.end("commit");
    }
  }

  /** Until `onInput`, or the end of this task when nothing is changed after all. */
  private expectInput(): void {
    this.typing = true;
    setTimeout(() => (this.typing = false));
  }

  private onBeforeInput(event: InputEvent): void {
    this.expectInput();
    const type = event.inputType ?? "";
    // Plain text only (a browser editing richly offers bold and the like); a single line takes no line break.
    if (type.startsWith("format") || (!this.multiLine && (type === "insertParagraph" || type === "insertLineBreak"))) event.preventDefault();
  }

  private onInput(): void {
    if (this.ended) return;
    this.typing = false;
    // The person's own change, not a render's.
    this.watch?.takeRecords();
    if (!this.composing) {
      this.typed = this.node.data;
      this.keepCaret();
    }
    const value = readText(this.element, this.nbsp);
    if (value === this.last) return;
    this.last = value;
    this.options.post("input", value);
  }

  private onPaste(event: ClipboardEvent): void {
    event.preventDefault();
    this.expectInput();
    let text = cleanSelectedText(event.clipboardData?.getData("text/plain") ?? "");
    if (!this.multiLine) text = text.replace(/\s*[\r\n]+\s*/g, " ");
    else text = text.replace(/\r\n?/g, "\n");
    if (text.length === 0) return;
    const doc = this.options.doc;
    const exec = doc as Document & { execCommand?: (command: string, ui: boolean, value: string) => boolean };
    let inserted = false;
    try {
      inserted = typeof exec.execCommand === "function" && exec.execCommand("insertText", false, text);
    } catch {
      inserted = false;
    }
    if (!inserted) {
      const selection = doc.getSelection?.();
      if (selection && selection.rangeCount > 0 && this.element.contains(selection.getRangeAt(0).startContainer)) {
        const range = selection.getRangeAt(0);
        range.deleteContents();
        const piece = doc.createTextNode(text);
        range.insertNode(piece);
        range.setStartAfter(piece);
        range.collapse(true);
        selection.removeAllRanges();
        selection.addRange(range);
      } else {
        this.element.append(text);
      }
      this.onInput();
    }
  }

  /**
   * Ends the edit: the page's DOM as it was, with the new value (or the start's, cancelled); the admin is told. A commit
   * carries the final value itself (M17-C2): after a blur into the admin no activation is left for an `input`.
   */
  end(phase: "commit" | "cancel"): void {
    if (this.ended) return;
    const value = phase === "cancel" ? this.startValue : readText(this.element, this.nbsp);
    this.last = value;
    this.ended = true;
    this.watch?.disconnect();
    this.element.ownerDocument.removeEventListener("selectionchange", this.keepCaret);
    for (const [type, listener] of this.listeners) this.element.removeEventListener(type, listener);
    const { element, node } = this;
    const focused = element.ownerDocument.activeElement === element;
    const restored = this.hintText !== null && value.length === 0;
    element.replaceChildren(...this.children);
    node.data = this.hintText !== null ? (restored ? this.hintText! : value) : this.lead + value + this.trail + (value.length > 0 ? this.mark : "") + this.after;
    for (const [name, before] of this.attributes) {
      if (this.hintText !== null && !restored && before !== null && HINT_ATTRIBUTES.includes(name as (typeof HINT_ATTRIBUTES)[number])) continue;
      if (before === null) element.removeAttribute(name);
      else element.setAttribute(name, before);
    }
    if (this.hintText !== null && !restored) {
      // A value is in the hint's span now: no longer a placeholder or a note for assistive tech.
      hideHint(element);
    }
    if (focused) element.blur();
    this.options.post(phase, value);
    const { messages, target } = this.options;
    this.options.announce(fill((phase === "commit" ? messages.commit : messages.cancel) ?? (phase === "commit" ? "{label} changed." : "Edit cancelled."), target.field.label));
    this.options.onEnd({ phase, value, node, lead: this.lead, trail: this.trail });
  }
}
