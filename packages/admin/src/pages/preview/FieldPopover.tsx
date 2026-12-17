// The popover of a field open over the page (M23): beside its region, following it as the page scrolls, on the side it
// first took. Not modal: the page stays live, and a click on another region takes its place. Where no side leaves the
// region in view, or the editor grows over it as its code loads, the surface is a dialog instead (`onNoRoom`).
import { useCallback, useEffect, useLayoutEffect, useRef } from "react";
import type { PreviewChannel, RegionRect } from "../../editor/preview/link.js";
import { SurfaceFoot, type SurfaceParts } from "./FieldSurface.js";
import { EDGE, placeBeside, placeOn, type Box, type Side } from "./fieldPlacement.js";
import { readVisible } from "./useVisible.js";

/** Where the region is in the admin's window (the frame may be drawn scaled: Tablet, Phone). */
function inWindow(frame: HTMLIFrameElement | null, rect: RegionRect | null): Box {
  const box = frame?.getBoundingClientRect() ?? new DOMRect(0, 0, window.innerWidth, window.innerHeight);
  const scale = frame && frame.offsetWidth > 0 ? box.width / frame.offsetWidth : 1;
  // A page that doesn't show the region (yet): near the top, in the middle.
  const r = rect ?? { x: box.width / scale / 2, y: 96, width: 0, height: 0 };
  return { left: box.left + r.x * scale, top: box.top + r.y * scale, right: box.left + (r.x + r.width) * scale, bottom: box.top + (r.y + r.height) * scale };
}

/** The window above the bar and the on-screen keyboard. */
function room(): Box {
  const seen = readVisible();
  const bar = document.querySelector(".fs-bar")?.getBoundingClientRect();
  const bottom = seen.top + seen.height;
  return { left: 0, top: seen.top, right: document.documentElement.clientWidth || window.innerWidth, bottom: bar && bar.height > 0 ? Math.min(bar.top, bottom) : bottom };
}

/** The assistant's window, where it is open over the page. */
function assistantWindow(): Box | null {
  const box = document.querySelector('#assistant-panel[data-variant="window"]')?.getBoundingClientRect();
  return box && box.width > 0 && box.height > 0 ? box : null;
}

export function FieldPopover({ root, titleId, title, crumb, editor, rows, question, saving, undo, done, wide, rect, channel, onNoRoom }: SurfaceParts & { rect: RegionRect | null; channel: PreviewChannel; onNoRoom: () => void }) {
  const side = useRef<Side | null>(null);
  // Scrolled out of the page or not drawn for a moment: it stays where it was.
  const last = useRef<RegionRect | null>(rect);
  if (rect !== null) last.current = rect;
  const place = useCallback(
    (grew: boolean) => {
      const el = root.current;
      if (!el) return;
      const within = room();
      el.style.setProperty("max-height", `${Math.max(160, within.bottom - within.top - EDGE * 2)}px`);
      const size = { width: el.offsetWidth, height: el.offsetHeight };
      const region = inWindow(channel.element, last.current);
      side.current ??= placeBeside(region, size, within, assistantWindow())?.side ?? null;
      if (side.current === null) {
        onNoRoom();
        return;
      }
      const at = placeOn(side.current, region, size, within);
      if (grew && at.covers) onNoRoom();
      el.style.setProperty("left", `${Math.round(at.left)}px`);
      el.style.setProperty("top", `${Math.round(at.top)}px`);
      el.style.setProperty("--field-arrow", `${Math.round(Math.max(14, Math.min(size.height - 28, Math.max(region.top, within.top) + 16 - at.top)))}px`);
      el.dataset["side"] = at.side;
      el.dataset["placed"] = "";
    },
    [root, channel, onNoRoom],
  );
  useLayoutEffect(() => place(false), [place, rect]);
  useEffect(() => {
    const el = root.current;
    const frame = channel.element;
    const moved = () => place(false);
    const grown = typeof ResizeObserver === "function" ? new ResizeObserver(() => place(true)) : null;
    const resized = typeof ResizeObserver === "function" ? new ResizeObserver(moved) : null;
    if (el) grown?.observe(el);
    if (frame) resized?.observe(frame);
    window.addEventListener("resize", moved);
    window.visualViewport?.addEventListener("resize", moved);
    return () => {
      grown?.disconnect();
      resized?.disconnect();
      window.removeEventListener("resize", moved);
      window.visualViewport?.removeEventListener("resize", moved);
    };
  }, [root, channel, place]);
  return (
    <div ref={root} className={`field-surface field-popover${wide ? " field-popover-wide" : ""}`} role="dialog" aria-labelledby={titleId} tabIndex={-1} data-testid="field-surface" data-surface="popover">
      <header className="field-surface-head">
        <div className="field-surface-name">
          {crumb}
          <h2 id={titleId} className="field-surface-title">
            {title}
          </h2>
        </div>
        {editor}
      </header>
      <div className="field-surface-body">{rows}</div>
      <SurfaceFoot question={question} saving={saving} undo={undo} done={done} />
    </div>
  );
}
