// The strip of text tools over the bar (docs/spec/13-admin.md#rich-text): the tools of the text being written in, always in the
// same place, and a line on how to begin while there is none. On a phone it is there only with the tools, over the keyboard.
import { useEffect, useLayoutEffect, type ReactNode, type RefObject } from "react";
import { useI18n } from "../i18n/i18n.js";
import { useVisible } from "../pages/preview/useVisible.js";
import { keepLineInView } from "./keepLine.js";

export function TextToolsStrip({ slot, page }: { slot: (element: HTMLElement | null) => void; /** The page has the stage, not a text to write in. */ page: boolean }) {
  const { t, rich } = useI18n();
  const kbd = (key: string): ReactNode => <kbd>{key}</kbd>;
  return (
    <div
      className="editor-tools"
      data-testid="text-tools"
      onMouseDown={(e) => {
        if (e.target instanceof Element && e.currentTarget.contains(e.target)) e.preventDefault();
      }}
    >
      <div className="editor-slot" ref={slot} />
      <p className="editor-tools-hint">{page ? t("tools.hintPage") : rich("tools.hint", { slash: kbd("/"), at: kbd("@") })}</p>
    </div>
  );
}

/** What of a window's foot is a browser's own bar rather than a keyboard. */
const KEYBOARD_MIN = 120;

/**
 * The on-screen keyboard covers the bar and the foot of the page: the entry ends over it, and so does the strip of tools. The
 * line being written stays in sight when the strip or the keyboard comes.
 */
export function useOverKeyboard(editor: RefObject<HTMLElement | null>, stage: RefObject<HTMLElement | null>): void {
  const { under } = useVisible();
  useLayoutEffect(() => {
    const el = editor.current;
    if (!el) return;
    if (under >= KEYBOARD_MIN) el.style.setProperty("--keyboard", `${under}px`);
    else el.style.removeProperty("--keyboard");
  }, [editor, under]);
  useEffect(() => {
    const el = stage.current;
    if (!el || typeof ResizeObserver !== "function") return;
    let height = el.clientHeight;
    const watch = new ResizeObserver(() => {
      const shorter = el.clientHeight < height;
      height = el.clientHeight;
      if (shorter) keepLineInView(el);
    });
    watch.observe(el);
    return () => watch.disconnect();
  }, [stage]);
}
