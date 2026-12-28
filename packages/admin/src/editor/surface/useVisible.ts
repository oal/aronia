// What of the window can be seen above the on-screen keyboard (M23). On iOS, and on Android by default, the keyboard
// covers the page without resizing it: only the visual viewport says so.
import { useEffect, useState } from "react";

/** More of the window covered than a browser's own bar takes. */
const KEYBOARD = 120;

export interface Visible {
  /** The top of what is seen, in the window's pixels (iOS moves it up to show the input). */
  top: number;
  height: number;
  /** How much of the window's bottom is covered. */
  under: number;
  /**
   * Whether the keyboard is up. By how much lower than the window the view is, not by what is covered at the foot: iOS
   * moves the view down to an input there, and may leave nothing covered below it.
   */
  keyboard: boolean;
}

export function readVisible(): Visible {
  const view = window.visualViewport;
  if (!view) return { top: 0, height: window.innerHeight, under: 0, keyboard: false };
  if (view.scale > 1.05) {
    // Pinched in, the visual viewport is a small part of the page: what its height at no zoom leaves is the keyboard's.
    const under = Math.max(0, Math.round(window.innerHeight - view.height * view.scale));
    return { top: 0, height: window.innerHeight - under, under, keyboard: under >= KEYBOARD };
  }
  return { top: Math.round(view.offsetTop), height: Math.round(view.height), under: Math.max(0, Math.round(window.innerHeight - view.height - view.offsetTop)), keyboard: window.innerHeight - view.height >= KEYBOARD };
}

export function useVisible(): Visible {
  const [visible, setVisible] = useState(readVisible);
  useEffect(() => {
    const read = () =>
      setVisible((was) => {
        const next = readVisible();
        return next.top === was.top && next.height === was.height && next.under === was.under && next.keyboard === was.keyboard ? was : next;
      });
    read();
    const view = window.visualViewport;
    window.addEventListener("resize", read);
    view?.addEventListener("resize", read);
    view?.addEventListener("scroll", read);
    return () => {
      window.removeEventListener("resize", read);
      view?.removeEventListener("resize", read);
      view?.removeEventListener("scroll", read);
    };
  }, []);
  return visible;
}
