// The room an on-screen keyboard takes from the frame. On iOS, and on Android by default, the keyboard covers the page
// without resizing it: the visual viewport says how much. The bar, the panel and the dialogs stand on it (styles.css's
// --keyboard), and the control being typed in is kept in view.
import { useEffect, useLayoutEffect } from "react";
import { useVisible } from "../editor/surface/useVisible.js";

/** With less than this in sight what is kept in place (a dialog's buttons, a drawer's head) scrolls with the rest, or takes less. */
export const LOW = 360;

export function useKeyboardRoom(): void {
  const { top, height, under, keyboard: up } = useVisible();
  useLayoutEffect(() => {
    const root = document.documentElement;
    if (up) {
      root.dataset["keyboard"] = "";
      root.style.setProperty("--keyboard", `${under}px`);
      root.style.setProperty("--visible-top", `${top}px`);
    } else {
      delete root.dataset["keyboard"];
      root.style.removeProperty("--keyboard");
      root.style.removeProperty("--visible-top");
    }
    if (height < LOW) root.dataset["low"] = "";
    else delete root.dataset["low"];
  }, [up, under, top, height]);
  useLayoutEffect(
    () => () => {
      const root = document.documentElement;
      delete root.dataset["keyboard"];
      delete root.dataset["low"];
      root.style.removeProperty("--keyboard");
      root.style.removeProperty("--visible-top");
    },
    [],
  );
  // The bar and the panel moved up over what was at the window's foot.
  useEffect(() => {
    if (!up) return;
    const at = document.activeElement;
    if (at instanceof HTMLElement && at !== document.body && at.matches("input, textarea, select, [contenteditable]")) at.scrollIntoView?.({ block: "nearest" });
  }, [up]);
}
