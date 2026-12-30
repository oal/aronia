// A press on a region of the page opens something over it at once (a field, the note about another entry), and the second
// press of a double press then lands on what wasn't there when the person began: a dialog's overlay, Done, a button.
// The presses that can be that one, soon after and where the region was, reach nothing of the admin's. The frame's own
// page still gets its presses (they never come here), and a press beside the region is one of its own.
import { useCallback, useEffect, useRef } from "react";
import type { RegionRect } from "../preview/link.js";
import { inWindow } from "./FieldPopover.js";

/** How long after a press another may be its second: what systems allow a double-click at most, by default. */
export const SECOND_PRESS_MS = 500;
/** How far a finger moves between the two. */
const SLOP = 12;
const PRESS = ["pointerdown", "touchstart", "mousedown", "pointerup", "touchend", "mouseup", "click", "dblclick"] as const;

/** Returns what is called as a press on a region opens something; `onSecond` hears of a second press that was kept from the admin. */
export function useSecondPress(): (frame: HTMLIFrameElement | null, region: RegionRect | null, onSecond?: () => void) => void {
  const stop = useRef<(() => void) | null>(null);
  useEffect(() => () => stop.current?.(), []);
  return useCallback((frame, region, onSecond) => {
    stop.current?.();
    // Where the region is now, before what opens moves the page. Not said (an older overlay): anywhere on the page.
    const box = region !== null || frame === null ? inWindow(frame, region) : frame.getBoundingClientRect();
    const until = performance.now() + SECOND_PRESS_MS;
    // A press that began is swallowed to its end, its click with it.
    let swallowing = false;
    const onPress = (event: Event) => {
      const point = event instanceof MouseEvent ? event : (event as TouchEvent).changedTouches?.[0];
      if (event.type === "pointerdown") {
        swallowing = performance.now() < until && point !== undefined && point.clientX >= box.left - SLOP && point.clientX <= box.right + SLOP && point.clientY >= box.top - SLOP && point.clientY <= box.bottom + SLOP;
        if (!swallowing && performance.now() >= until) return stop.current?.();
      }
      if (!swallowing) return;
      if (event.cancelable) event.preventDefault();
      event.stopImmediatePropagation();
      if (event.type === "click") onSecond?.();
    };
    for (const type of PRESS) window.addEventListener(type, onPress, { capture: true, passive: false });
    stop.current = () => {
      for (const type of PRESS) window.removeEventListener(type, onPress, { capture: true });
      stop.current = null;
    };
  }, []);
}
