// Moving the caret between write mode's places: into what a place writes in, at its start or end, once it is drawn.

/** The first thing to write in inside an element: rich text, else a text box, else a control (in that order, not the page's). */
export function writable(root: Element): HTMLElement | null {
  return (
    root.querySelector<HTMLElement>('.ProseMirror[contenteditable="true"]') ??
    root.querySelector<HTMLElement>('input:not([type="hidden"]):not([disabled]):not([type="checkbox"]):not([type="file"]), textarea:not([disabled]), [role="combobox"]') ??
    root.querySelector<HTMLElement>('button:not([disabled]):not([tabindex="-1"])')
  );
}

/** Focuses what a place writes in, at its start or end (rich text through its editor, which TipTap puts on its element). */
export function focusInto(root: Element, at: "start" | "end"): boolean {
  const el = writable(root);
  if (!el) return false;
  const editor = (el as HTMLElement & { editor?: { commands: { focus: (at: "start" | "end") => boolean } } }).editor;
  if (editor) {
    editor.commands.focus(at);
    return true;
  }
  el.focus();
  if (el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement) {
    try {
      const end = at === "end" ? el.value.length : 0;
      el.setSelectionRange(end, end);
    } catch {
      // Inputs without a caret (a date, a number) take the focus only.
    }
  }
  return true;
}

/** Tries for a moment: what a new item or a lazily loaded editor brings is drawn a frame or two later. */
export function whenDrawn(find: () => Element | null, then: (el: Element) => void, tries = 30) {
  const el = find();
  if (el) then(el);
  else if (tries > 0) requestAnimationFrame(() => whenDrawn(find, then, tries - 1));
}

