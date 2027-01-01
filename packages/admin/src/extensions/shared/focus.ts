// Keeps the focus in the topmost Dialog or Drawer: when the control that had it is disabled or taken away, focus goes to
// the dialog itself rather than to body, so Escape and the keyboard keep working.
import { useEffect, type RefObject } from "react";

interface OpenOverlay {
  element: HTMLElement;
  ensureFocus: () => void;
}

const openOverlays: OpenOverlay[] = [];

function isTop(element: HTMLElement): boolean {
  return openOverlays.length > 0 && openOverlays[openOverlays.length - 1]?.element === element;
}

function isUnavailable(element: HTMLElement): boolean {
  if (element.closest("[inert]") !== null) return true;
  if (element instanceof HTMLButtonElement || element instanceof HTMLInputElement || element instanceof HTMLSelectElement || element instanceof HTMLTextAreaElement) {
    return element.disabled;
  }
  return element.getAttribute("aria-disabled") === "true";
}

function ensureFocus(element: HTMLElement): void {
  if (!element.isConnected || !isTop(element)) return;
  const active = document.activeElement;
  if (active instanceof HTMLElement && element.contains(active) && !isUnavailable(active)) return;
  element.focus({ preventScroll: true });
}

/** Watches a modal dialog's element: while it is the topmost, focus stays in it, or on it when where it was is gone. */
export function useOverlayFocus(ref: RefObject<HTMLElement | null>): void {
  useEffect(() => {
    const element = ref.current;
    if (element === null) return;
    if (!element.hasAttribute("tabindex")) element.setAttribute("tabindex", "-1");
    let timer: ReturnType<typeof setTimeout> | undefined;
    const schedule = () => {
      if (timer !== undefined) clearTimeout(timer);
      timer = setTimeout(() => {
        timer = undefined;
        ensureFocus(element);
      }, 0);
    };
    const entry: OpenOverlay = { element, ensureFocus: () => ensureFocus(element) };
    openOverlays.push(entry);
    const onFocusOut = () => schedule();
    element.addEventListener("focusout", onFocusOut);
    const observer = new MutationObserver(() => schedule());
    observer.observe(element, {
      childList: true,
      subtree: true,
      attributes: true,
      attributeFilter: ["disabled", "inert", "aria-disabled", "hidden"],
    });
    return () => {
      element.removeEventListener("focusout", onFocusOut);
      observer.disconnect();
      if (timer !== undefined) clearTimeout(timer);
      const index = openOverlays.lastIndexOf(entry);
      if (index >= 0) openOverlays.splice(index, 1);
      const next = openOverlays[openOverlays.length - 1];
      if (next !== undefined) setTimeout(() => next.ensureFocus(), 0);
    };
  }, [ref]);
}
