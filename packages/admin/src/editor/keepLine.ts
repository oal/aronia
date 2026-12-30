// Keeps the line being written in sight when what it scrolls in gets lower (the strip of tools or the keyboard came).

const ROOM = 12;

/** The box of the line with the caret, or null without one in `inside`. */
function caretBox(inside: Element): { top: number; bottom: number } | null {
  const at = document.activeElement;
  if (!(at instanceof HTMLElement) || !inside.contains(at)) return null;
  // A tall text box's own scrolling follows its caret, which can't be asked for: its foot is what the keyboard covers.
  if (at instanceof HTMLInputElement || at instanceof HTMLTextAreaElement) return at.getBoundingClientRect();
  if (!at.isContentEditable) return null;
  const selection = window.getSelection();
  const node = selection?.focusNode;
  if (!selection || !node || !at.contains(node)) return null;
  const range = document.createRange();
  range.setStart(node, selection.focusOffset);
  const line = range.getClientRects()[0];
  if (line) return line;
  // An empty paragraph has no text to measure.
  const block = node instanceof Element ? (node.childNodes[selection.focusOffset] ?? node) : node.parentElement;
  return (block instanceof Element ? block : at).getBoundingClientRect();
}

/** `foot`: where what is in sight ends, when something stands over the scroller's own foot. */
export function keepLineInView(scroller: HTMLElement, foot = scroller.getBoundingClientRect().bottom): void {
  const line = caretBox(scroller);
  if (!line) return;
  const box = scroller.getBoundingClientRect();
  const below = line.bottom + ROOM - foot;
  // Only a line that fell under the edge just now is brought back: one the person scrolled away from stays there.
  if (below > 0 && line.top < box.bottom + 2 * box.height && line.bottom > box.top) scroller.scrollTop += Math.min(below, line.top - box.top);
}

/** Keeps the line being written over something that stands at the foot of what scrolls, while it is there. */
export function keepLineOver(over: HTMLElement): () => void {
  const keep = () => {
    let scroller = over.parentElement;
    while (scroller !== null && !/auto|scroll/.test(getComputedStyle(scroller).overflowY)) scroller = scroller.parentElement;
    // Under the line where the text is short: it covers nothing.
    if (scroller !== null && !over.contains(document.activeElement)) keepLineInView(scroller, over.getBoundingClientRect().top);
  };
  keep();
  document.addEventListener("selectionchange", keep);
  return () => document.removeEventListener("selectionchange", keep);
}
