// Where a comment's thread stands (docs/spec/15-comments.md#in-the-admin): under the words it is about, over the frame, following them as the
// page scrolls; on a phone a sheet over the bar; and at the top of the stage where no page shows them. Not modal: the page and the
// list stay live. It takes the focus when it opens and gives it back when it closes.
import { useCallback, useEffect, useId, useLayoutEffect, useRef, type ReactNode } from "react";
import { stageBottom } from "../components/frame.js";
import { Button } from "../components/ui.js";
import type { RegionRect } from "../editor/preview/link.js";
import { inWindow } from "../editor/surface/FieldPopover.js";
import { useI18n } from "../i18n/i18n.js";

const GAP = 10;
const EDGE = 12;
/** How long it waits for the page to say where the words are. */
export const PLACE_WAIT_MS = 1500;

export interface PopoverPlace {
  frame: HTMLIFrameElement | null;
  /** Where the words are in the frame; null while that isn't known, or nowhere. */
  rect: RegionRect | null;
  /** The page may still say where they are: it is drawn once it has, or after a moment. */
  waits: boolean;
}

/** Puts the thread at the words: under them, else over them, inside the stage. */
function placeAt(el: HTMLElement, frame: HTMLIFrameElement | null, rect: RegionRect | null) {
  const stage = document.querySelector<HTMLElement>(".editor-stage")?.getBoundingClientRect();
  const whole = stage && stage.width > 0 ? stage : { left: 0, top: 0, right: window.innerWidth };
  const bottom = stageBottom() - EDGE;
  const { offsetWidth: width, offsetHeight: height } = el;
  const top = whole.top + EDGE;
  let at = { left: whole.right - EDGE - width, top };
  if (rect !== null) {
    const words = inWindow(frame, rect);
    const under = words.bottom + GAP;
    const over = words.top - GAP - height;
    at = { left: words.left, top: under + height <= bottom ? under : over >= top ? over : bottom - height };
  }
  el.style.setProperty("--thread-left", `${Math.round(Math.max(whole.left + EDGE, Math.min(at.left, whole.right - EDGE - width)))}px`);
  el.style.setProperty("--thread-top", `${Math.round(Math.max(top, Math.min(at.top, bottom - height)))}px`);
}

export function CommentPopover({ title, hiddenTitle, place, opened, onStep, onClose, closes, children }: { title: string; /** What it is, where the title shown only counts. */ hiddenTitle?: string; place: PopoverPlace; /** Each thread opened takes the focus. */ opened: number; onStep: ((by: 1 | -1) => void) | null; onClose: () => void; /** Whether Escape closes it: not over something typed. */ closes: () => boolean; children: ReactNode }) {
  const { t } = useI18n();
  const titleId = useId();
  const root = useRef<HTMLDivElement>(null);
  const { frame, rect, waits } = place;
  const put = useCallback(() => {
    if (root.current) placeAt(root.current, frame, rect);
  }, [frame, rect]);
  useLayoutEffect(() => {
    const el = root.current;
    if (!el) return;
    if (!waits || rect !== null) {
      put();
      el.dataset["placed"] = "";
      return;
    }
    const timer = window.setTimeout(() => {
      put();
      el.dataset["placed"] = "";
    }, PLACE_WAIT_MS);
    return () => window.clearTimeout(timer);
  }, [put, rect, waits]);
  useEffect(() => {
    const el = root.current;
    const sizes = typeof ResizeObserver === "function" ? new ResizeObserver(put) : null;
    if (el) sizes?.observe(el);
    if (frame) sizes?.observe(frame);
    window.addEventListener("resize", put);
    return () => {
      sizes?.disconnect();
      window.removeEventListener("resize", put);
    };
  }, [put, frame]);
  useEffect(() => {
    const el = root.current;
    // Previous and next keep the focus, so they can be pressed again.
    if (!el || el.contains(document.activeElement)) return;
    (el.querySelector<HTMLElement>("[data-testid=comment-new]") ?? el).focus({ preventScroll: true });
  }, [opened]);
  const latest = useRef({ onClose, closes });
  latest.current = { onClose, closes };
  useEffect(() => {
    const onKey = (event: globalThis.KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented) return;
      // A menu or a dialog has its own Escape.
      if (event.target instanceof Element && event.target !== document.body && event.target.closest(".app") === null) return;
      if (!latest.current.closes()) return;
      event.preventDefault();
      latest.current.onClose();
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, []);
  return (
    <div ref={root} className="comment-popover" role="dialog" aria-labelledby={titleId} tabIndex={-1} data-comment-thread="" data-testid="comment-popover">
      <header className="comment-head">
        <h2 id={titleId}>
          {hiddenTitle ? <span className="visually-hidden">{hiddenTitle}, </span> : null}
          {title}
        </h2>
        {onStep ? (
          <>
            <Button size="sm" variant="quiet" icon="chevronLeft" aria-label={t("comments.previous")} onPress={() => onStep(-1)} data-testid="comment-previous" />
            <Button size="sm" variant="quiet" icon="chevronRight" aria-label={t("comments.next")} onPress={() => onStep(1)} data-testid="comment-next" />
          </>
        ) : null}
        <Button size="sm" variant="quiet" icon="close" aria-label={t("comments.close")} onPress={onClose} data-testid="comment-close" />
      </header>
      <div className="comment-body">{children}</div>
    </div>
  );
}
