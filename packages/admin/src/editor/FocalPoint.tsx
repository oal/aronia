// The focal point picker (docs/spec/13-admin.md#assets): the image large, with a marker where its focal point is (the
// part crops keep). Clicking or dragging on the image moves it; the marker is a slider for the keyboard (arrow keys move
// it by 1%, with Shift by 10%; Home centres it). The point is the blob's `focalPoint` ({ x, y }, 0 to 1 from the top
// left), written through the form like any edit: while dragging only the marker moves, and the value is written when
// the pointer lets go. Positions are CSS variables set through the DOM, which the CSP allows (no style attributes).
import { useEffect, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { clampFocal, type FocalPoint } from "../model/assets.js";

export function FocalPointPicker({
  src,
  alt,
  value,
  readOnly,
  onChange,
  onCommit,
  describedBy,
}: {
  src: string;
  alt: string;
  /** The stored point; null when none is set (crops keep the centre). */
  value: FocalPoint | null;
  readOnly: boolean;
  /** A new point (or null to clear it), written through the form. */
  onChange: (point: FocalPoint | null) => void;
  /** Writes now (the control lost focus, the pointer let go). */
  onCommit: () => void;
  describedBy?: string | undefined;
}) {
  const { t } = useI18n();
  const frame = useRef<HTMLDivElement>(null);
  const marker = useRef<HTMLDivElement>(null);
  // While dragging, the point follows the pointer here; it is written when the pointer lets go.
  const [dragged, setDragged] = useState<FocalPoint | null>(null);
  const dragging = useRef(false);
  const shown = dragged ?? value ?? { x: 0.5, y: 0.5 };

  useEffect(() => {
    frame.current?.style.setProperty("--fx", `${shown.x * 100}%`);
    frame.current?.style.setProperty("--fy", `${shown.y * 100}%`);
  }, [shown.x, shown.y]);

  const pointAt = (event: PointerEvent): FocalPoint | null => {
    const image = frame.current?.querySelector("img");
    const box = image?.getBoundingClientRect();
    if (!box || box.width === 0 || box.height === 0) return null;
    return clampFocal({ x: (event.clientX - box.left) / box.width, y: (event.clientY - box.top) / box.height });
  };

  const onPointerDown = (event: PointerEvent<HTMLDivElement>) => {
    if (readOnly || event.button !== 0) return;
    const point = pointAt(event);
    if (!point) return;
    event.preventDefault();
    dragging.current = true;
    event.currentTarget.setPointerCapture?.(event.pointerId);
    setDragged(point);
    marker.current?.focus({ preventScroll: true });
  };
  const onPointerMove = (event: PointerEvent<HTMLDivElement>) => {
    if (!dragging.current) return;
    const point = pointAt(event);
    if (point) setDragged(point);
  };
  const finish = (event: PointerEvent<HTMLDivElement>) => {
    if (!dragging.current) return;
    dragging.current = false;
    const point = pointAt(event) ?? dragged;
    setDragged(null);
    if (point) {
      onChange(point);
      onCommit();
    }
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (readOnly) return;
    const step = event.shiftKey ? 0.1 : 0.01;
    const from = value ?? { x: 0.5, y: 0.5 };
    let next: FocalPoint | null = null;
    switch (event.key) {
      case "ArrowLeft":
        next = { x: from.x - step, y: from.y };
        break;
      case "ArrowRight":
        next = { x: from.x + step, y: from.y };
        break;
      case "ArrowUp":
        next = { x: from.x, y: from.y - step };
        break;
      case "ArrowDown":
        next = { x: from.x, y: from.y + step };
        break;
      case "Home":
        next = { x: 0.5, y: 0.5 };
        break;
      default:
        return;
    }
    event.preventDefault();
    onChange(clampFocal(next));
  };

  const percent = (v: number) => Math.round(v * 100);
  const where = t("focal.position", { x: percent(shown.x), y: percent(shown.y) });
  return (
    <div className="focal">
      <div
        ref={frame}
        className="focal-frame"
        data-readonly={readOnly ? "" : undefined}
        data-unset={value === null && dragged === null ? "" : undefined}
        onPointerDown={onPointerDown}
        onPointerMove={onPointerMove}
        onPointerUp={finish}
        onPointerCancel={finish}
        data-testid="focal-frame"
      >
        <img src={src} alt={alt} draggable={false} />
        <div className="focal-crosshair" aria-hidden="true" />
        <div
          ref={marker}
          className="focal-marker"
          role="slider"
          tabIndex={readOnly ? -1 : 0}
          aria-label={t("focal.label")}
          aria-roledescription={t("focal.role")}
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={percent(shown.x)}
          aria-valuetext={value === null && dragged === null ? t("focal.unsetText") : where}
          aria-readonly={readOnly || undefined}
          aria-describedby={describedBy}
          onKeyDown={onKeyDown}
          onBlur={onCommit}
          data-testid="focal-marker"
        />
      </div>
      <div className="focal-bar">
        <p className="focal-text" data-testid="focal-text">
          {value === null && dragged === null ? t("focal.unset") : t("focal.at", { where })}
        </p>
        {!readOnly && value !== null ? (
          <Button
            size="sm"
            variant="quiet"
            onPress={() => {
              onChange(null);
              onCommit();
            }}
          >
            {t("focal.clear")}
          </Button>
        ) : null}
        {readOnly ? null : <p className="muted focal-hint">{t("focal.hint")}</p>}
      </div>
    </div>
  );
}
