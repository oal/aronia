// The open Dialogs and Drawers of an extension's section. While one is open the focus is never lost: when the control
// that had it is disabled or taken away, it goes to the dialog itself, so Escape and the keyboard keep working. What is
// drawn outside the dialog's element (a select's list, a toast, a dialog of the admin's own) keeps the focus it has.
import { useEffect, useRef, useSyncExternalStore, type RefObject } from "react";

/**
 * A closing list or dialog gives the focus back in the next frame, so it counts as lost only twice in a row, the second
 * time in a frame after this long. Time alone isn't enough: on a busy computer the frame may come later.
 */
const LOOK_MS = 50;

export interface OpenOverlay {
  element: HTMLElement;
  kind: "dialog" | "drawer";
  /** Closes it as Escape does; nothing while it can't be dismissed. */
  dismiss: () => void;
  look: () => void;
}

/** In the order they opened. */
let open: readonly OpenOverlay[] = [];
const listeners = new Set<() => void>();

function setOpen(next: readonly OpenOverlay[]): void {
  open = next;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** The drawer opened last, or null while none is open. */
export function useOpenDrawer(): OpenOverlay | null {
  return useSyncExternalStore(subscribe, () => open.findLast((overlay) => overlay.kind === "drawer") ?? null);
}

/** Nowhere, or on a control in the dialog that takes no keys. A pending button is only `aria-disabled`, and keeps it. */
function isLost(element: HTMLElement): boolean {
  const active = document.activeElement;
  if (active === null || active === document.body) return true;
  return element.contains(active) && (active.matches(":disabled") || active.closest("[inert]") !== null);
}

/** Something modal is over it, which has the focus to look after. */
function isCovered(element: HTMLElement): boolean {
  return element.closest('[inert], [aria-hidden="true"]') !== null;
}

/** Watches an open dialog's element from when it is drawn until it is gone. */
export function useOverlayFocus(ref: RefObject<HTMLElement | null>, kind: OpenOverlay["kind"], dismiss: () => void): void {
  const latest = useRef(dismiss);
  latest.current = dismiss;
  useEffect(() => {
    const element = ref.current;
    if (element === null) return;
    if (!element.hasAttribute("tabindex")) element.setAttribute("tabindex", "-1");
    let timer: ReturnType<typeof setTimeout> | undefined;
    let frame = 0;
    const lost = () => element.isConnected && !isCovered(element) && isLost(element);
    const stop = () => {
      clearTimeout(timer);
      cancelAnimationFrame(frame);
    };
    const takeIfLost = () => {
      if (lost()) element.focus({ preventScroll: true });
    };
    const onChange = () => {
      stop();
      timer = setTimeout(() => {
        if (!lost()) return;
        timer = setTimeout(() => {
          frame = requestAnimationFrame(takeIfLost);
        }, LOOK_MS);
      }, 0);
    };
    const overlay: OpenOverlay = { element, kind, dismiss: () => latest.current(), look: onChange };
    setOpen([...open, overlay]);
    element.addEventListener("focusout", onChange);
    const observer = new MutationObserver(onChange);
    observer.observe(element, { childList: true, subtree: true, attributes: true, attributeFilter: ["disabled", "inert", "hidden", "aria-hidden"] });
    // Something over it covers its top element (directly under body) with inert or aria-hidden. When that goes, the
    // guard must look again even though nothing inside the dialog changed.
    let top: HTMLElement = element;
    while (top.parentElement !== null && top.parentElement !== document.body) top = top.parentElement;
    if (top !== element) observer.observe(top, { attributes: true, attributeFilter: ["inert", "aria-hidden"] });
    return () => {
      element.removeEventListener("focusout", onChange);
      observer.disconnect();
      stop();
      setOpen(open.filter((other) => other !== overlay));
      open.at(-1)?.look();
    };
  }, [ref, kind]);
}
