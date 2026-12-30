// The strip of text tools over the bar (docs/spec/13-admin.md#rich-text): the tools of the text being written in, always in the
// same place, and a line on how to begin while there is none. On a phone it is there only with the tools.
import { useEffect, type ReactNode, type RefObject } from "react";
import { useI18n } from "../i18n/i18n.js";
import { keepLineInView } from "./keepLine.js";

export function TextToolsStrip({ slot, on }: { slot: (element: HTMLElement | null) => void; /** What there is to press on: a text to write in, or the page; null for nothing. */ on: "text" | "page" | null }) {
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
      <p className="editor-tools-hint">
        {on === "page" ? t("tools.hintPage") : on === "text" ? rich("tools.hint", { slash: kbd("/"), at: kbd("@") }) : null}
        {on === "text" ? <span className="keys-only"> {rich("tools.keys", { keys: kbd("Alt+F10") })}</span> : null}
      </p>
    </div>
  );
}

/** The line being written stays in sight when the strip or the on-screen keyboard takes some of the stage. */
export function useLineInView(stage: RefObject<HTMLElement | null>): void {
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
