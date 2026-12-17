// The drawer of a field open over the page on a phone (M23): not modal, from the bottom, as tall as its field needs and
// at most half of what is visible; the page gives way above it and keeps the field's region in view. The handle, dragged
// or tapped, takes it to nearly the whole height and back; swiped down it closes, keeping the changes (as Done does). It
// stands on the on-screen keyboard, where formatted text and lists take the height that is left.
import { useEffect, useLayoutEffect, useRef, useState, type PointerEvent } from "react";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { SurfaceParts } from "./FieldSurface.js";
import { useVisible } from "./useVisible.js";

/** More of the window covered than a browser's own bar takes: the keyboard. */
const KEYBOARD = 120;
/** What a tap may move. */
const TAP = 6;
/** How far up makes it taller, and how far down smaller (or closes it). */
const UP = 30;
const DOWN = 60;
/** Left above it at its tallest. */
const TOP = 12;

export function FieldDrawer({ root, titleId, title, crumb, editor, rows, question, saving, undo, done, wide, switched }: SurfaceParts & { switched: boolean }) {
  const { t } = useI18n();
  const visible = useVisible();
  const [tall, setTall] = useState(false);
  const full = tall || (wide && visible.under > KEYBOARD);
  const max = full ? visible.height - TOP : Math.round(visible.height / 2);
  // The page's height follows the drawer's; nearly the whole height, the page behind keeps the one it had.
  useLayoutEffect(() => {
    const el = root.current;
    if (!el) return;
    const page = document.documentElement;
    const place = () => {
      el.style.setProperty("bottom", `${visible.under}px`);
      el.style.setProperty("max-height", `${max}px`);
      el.style.setProperty("height", full ? `${max}px` : "auto");
      if (!full) page.style.setProperty("--field-drawer", `${visible.under + el.offsetHeight}px`);
      page.style.setProperty("--field-drawer-top", `${visible.top}px`);
    };
    place();
    if (typeof ResizeObserver !== "function") return;
    const observer = new ResizeObserver(place);
    observer.observe(el);
    return () => observer.disconnect();
  }, [root, visible, max, full]);
  useLayoutEffect(() => {
    const page = document.documentElement;
    page.dataset["fieldDrawer"] = "";
    return () => {
      delete page.dataset["fieldDrawer"];
      page.style.removeProperty("--field-drawer");
      page.style.removeProperty("--field-drawer-top");
    };
  }, []);
  // An input focused as the keyboard comes is kept in view in what is left of the drawer.
  const keyboard = visible.under > KEYBOARD;
  useEffect(() => {
    const at = document.activeElement;
    if (keyboard && at instanceof HTMLElement && root.current?.contains(at) && at !== root.current) at.scrollIntoView?.({ block: "nearest" });
  }, [keyboard, root]);

  const drag = useRef<{ from: number; by: number } | null>(null);
  const dragged = useRef(false);
  const shift = (px: number | null) => (px === null ? root.current?.style.removeProperty("translate") : root.current?.style.setProperty("translate", `0 ${px}px`));
  const start = (event: PointerEvent<HTMLElement>) => {
    if (event.button !== 0 || (event.target as Element).closest("button:not(.field-drawer-handle)")) return;
    dragged.current = false;
    drag.current = { from: event.clientY, by: 0 };
    // The handle keeps its own click: captured by what is around it, the click would go there.
    ((event.target as Element).closest<HTMLElement>(".field-drawer-handle") ?? event.currentTarget).setPointerCapture?.(event.pointerId);
  };
  const move = (event: PointerEvent<HTMLElement>) => {
    if (!drag.current) return;
    drag.current.by = event.clientY - drag.current.from;
    if (Math.abs(drag.current.by) > TAP) dragged.current = true;
    if (dragged.current) shift(Math.max(-UP - 10, drag.current.by));
  };
  const end = (event: PointerEvent<HTMLElement>) => {
    const by = event.type === "pointerup" ? (drag.current?.by ?? 0) : 0;
    // Only a press on the handle is followed by its click, which a drag isn't.
    if (event.type !== "pointerup" || !(event.target as Element).closest(".field-drawer-handle")) dragged.current = false;
    drag.current = null;
    shift(null);
    if (by < -UP) setTall(true);
    else if (by > DOWN && tall) setTall(false);
    else if (by > DOWN) done();
  };
  const dragging = { onPointerDown: start, onPointerMove: move, onPointerUp: end, onPointerCancel: end };
  return (
    <div
      ref={root}
      className="field-surface field-drawer"
      role="dialog"
      aria-labelledby={titleId}
      tabIndex={-1}
      data-testid="field-surface"
      data-surface="drawer"
      data-full={full ? "" : undefined}
      data-switched={switched ? "" : undefined}
    >
      <div className="field-drawer-grip" {...dragging}>
        <button
          type="button"
          className="field-drawer-handle"
          aria-label={tall ? t("fullScreen.field.smaller") : t("fullScreen.field.taller")}
          aria-expanded={tall}
          data-testid="field-drawer-handle"
          onClick={() => {
            if (!dragged.current) setTall(!tall);
            dragged.current = false;
          }}
        >
          <span aria-hidden="true" />
        </button>
        <header className="field-surface-head">
          <div className="field-surface-name">
            {crumb}
            <h2 id={titleId} className="field-surface-title">
              {title}
            </h2>
            {saving}
          </div>
          {editor}
          {question ? null : (
            <Button variant="primary" onPress={done} data-testid="field-surface-done">
              {t("fullScreen.field.done")}
            </Button>
          )}
        </header>
      </div>
      <div className="field-surface-body">{rows}</div>
      {question || undo ? (
        <div className="field-surface-foot">
          {question ?? (
            <Button size="sm" variant="quiet" onPress={() => undo?.()} data-testid="field-surface-undo">
              {t("fullScreen.field.undo")}
            </Button>
          )}
        </div>
      ) : null}
    </div>
  );
}
