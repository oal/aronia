// Where a rich text's tools are drawn (docs/spec/13-admin.md#rich-text). Without a slot they stand in the text's own
// field. A parent that gives a slot (an element of its own, a strip over a bar say) gets them there instead, for the text
// that is being written in: several texts share one slot, and it is empty while none of them has the focus.
import { createContext, useCallback, useContext, useEffect, useId, useMemo, useRef, useState, type FocusEvent, type ReactNode, type RefObject } from "react";
import { createPortal } from "react-dom";

interface Slot {
  element: HTMLElement | null;
  /** The text whose tools are in it. */
  owner: string | null;
  claim: (owner: string, text: HTMLElement) => void;
  release: (owner: string) => void;
}

const SlotContext = createContext<Slot | null>(null);

/** Draws the tools of the rich texts inside it in `element` (null while it isn't drawn yet: nowhere, meanwhile). */
export function TextToolsSlot({ element, children }: { element: HTMLElement | null; children: ReactNode }) {
  const [owner, setOwner] = useState<string | null>(null);
  const held = useRef<{ owner: string; text: HTMLElement } | null>(null);
  const claim = useCallback((next: string, text: HTMLElement) => {
    held.current = { owner: next, text };
    setOwner(next);
  }, []);
  const release = useCallback((from: string) => {
    if (held.current?.owner !== from) return;
    held.current = null;
    setOwner(null);
  }, []);
  useEffect(() => {
    let left: ReturnType<typeof setTimeout> | undefined;
    // The focus went to nothing (a press beside the text) or into the page's frame, neither of which says so with an event of
    // its own. A closing menu gives it back a moment later, and another window has it only for a while.
    const onLeave = () => {
      clearTimeout(left);
      left = setTimeout(() => {
        const at = document.activeElement;
        if (held.current && (at === null || at === document.body || at instanceof HTMLIFrameElement)) release(held.current.owner);
      }, 250);
    };
    // The tools go when the focus goes to something else on the page. Their own menus and dialogs are drawn outside both.
    const onFocus = (event: globalThis.FocusEvent) => {
      const now = held.current;
      const to = event.target;
      if (!now || !(to instanceof Element) || now.text.contains(to) || element?.contains(to)) return;
      const over = to.closest(".popover, .modal-overlay, .link-picker-overlay");
      if (over && !over.contains(now.text)) return;
      release(now.owner);
    };
    document.addEventListener("focusin", onFocus);
    document.addEventListener("focusout", onLeave);
    return () => {
      clearTimeout(left);
      document.removeEventListener("focusin", onFocus);
      document.removeEventListener("focusout", onLeave);
    };
  }, [element, release]);
  const value = useMemo(() => ({ element, owner, claim, release }), [element, owner, claim, release]);
  return <SlotContext.Provider value={value}>{children}</SlotContext.Provider>;
}

/** The rich texts inside it have their tools in their own field while `when`, whatever slot is around it (a drawer, a dialog). */
export function ToolsInField({ when = true, children }: { when?: boolean; children: ReactNode }) {
  const slot = useContext(SlotContext);
  return <SlotContext.Provider value={when ? null : slot}>{children}</SlotContext.Provider>;
}

/** What a rich text needs to draw its tools: `place` puts them where they go, `onFocus` goes on the text's element, `apart` says they aren't in its field. */
export function useTextTools(text: RefObject<HTMLElement | null>): { place: (tools: ReactNode) => ReactNode; onFocus: (event: FocusEvent) => void; apart: boolean } {
  const slot = useContext(SlotContext);
  const id = useId();
  const release = slot?.release;
  const claim = slot?.claim;
  useEffect(() => () => release?.(id), [release, id]);
  // The form went from the drawer to the stage while this text was written in: its tools go to the slot.
  useEffect(() => {
    const el = text.current;
    if (claim && el && document.activeElement?.closest(".rt") === el) claim(id, el);
  }, [claim, id, text]);
  return {
    apart: slot !== null,
    place: (tools) => (slot === null ? tools : slot.element !== null && slot.owner === id ? createPortal(tools, slot.element) : null),
    onFocus: (event) => {
      // A text inside a component of this one has tools of its own; its focus comes through here too.
      if (slot !== null && text.current !== null && event.target.closest(".rt") === text.current) slot.claim(id, text.current);
    },
  };
}
