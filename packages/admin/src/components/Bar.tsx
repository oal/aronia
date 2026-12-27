// The bar at the foot of every page (docs/spec/13-admin.md#structure): the button that opens and closes the panel, the
// address as steps, the page's modes, its save state beside where edits go, and its main action. The modes, the state and
// the action are the page's own, drawn into the bar with BarSlot (components/frame.tsx).
import { Link } from "@tanstack/react-router";
import { useImperativeHandle, useLayoutEffect, useRef, type Ref } from "react";
import { WaitsMark, useWaitsWords } from "../assistant/Waits.js";
import type { AssistantWaits } from "../assistant/AssistantProvider.js";
import { useI18n } from "../i18n/i18n.js";
import type { BarPlace, Crumb } from "./frame.js";
import { Icon, Mark } from "./icons.js";
import { WorkingInSwitch } from "./WorkingIn.js";

export interface BarProps {
  ref?: Ref<HTMLElement>;
  crumbs: readonly Crumb[];
  panelOpen: boolean;
  onTogglePanel: () => void;
  toggleRef?: Ref<HTMLButtonElement>;
  /** What the assistant has for the person: marked on the panel's button while the panel is closed. */
  waits?: AssistantWaits | null;
  /** Given the elements a page's modes, save state and action are drawn into. */
  slotRef: (place: BarPlace) => Ref<HTMLDivElement>;
}

export function Bar({ ref, crumbs, panelOpen, onTogglePanel, toggleRef, waits = null, slotRef }: BarProps) {
  const { t } = useI18n();
  const words = useWaitsWords(waits);
  const marked = waits !== null && !panelOpen;
  const bar = useRef<HTMLElement>(null);
  useImperativeHandle(ref, () => bar.current!, []);
  useBarHeight(bar);
  return (
    <section ref={bar} className="bar" aria-label={t("bar.label")} data-testid="bar">
      {/* The name stays and the state is aria-expanded's; the tooltip says what a press does. */}
      <button
        ref={toggleRef}
        type="button"
        className="bar-panel"
        aria-label={marked ? `${t("panel.label")}. ${words}` : t("panel.label")}
        title={t(panelOpen ? "panel.close" : "panel.open")}
        aria-expanded={panelOpen}
        aria-controls="panel"
        onClick={onTogglePanel}
        data-testid="panel-toggle"
      >
        <Mark />
        {marked ? <WaitsMark waits={waits} /> : null}
      </button>
      <Steps crumbs={crumbs} />
      <div className="bar-slot bar-modes" ref={slotRef("modes")} />
      <div className="bar-end">
        <div className="bar-layer">
          <div className="bar-slot bar-save" ref={slotRef("state")} />
          <WorkingInSwitch />
        </div>
        <div className="bar-slot bar-action" ref={slotRef("action")} />
      </div>
    </section>
  );
}

/**
 * Lays the bar out by its width (`data-size`) and tells the rest of the frame how high the bar is (`--bar-height`): on a phone a page's modes are a row of their own over
 * it. Without the safe area under it, which whoever uses the height adds.
 */
function useBarHeight(bar: { readonly current: HTMLElement | null }) {
  useLayoutEffect(() => {
    const el = bar.current;
    if (!el) return;
    const root = document.documentElement;
    const modes = el.querySelector(".bar-modes");
    const measure = () => {
      const size = barSize(el.clientWidth / (Number.parseFloat(getComputedStyle(root).fontSize) || 16));
      // Modes that say they are many (a review's steps and views) take their own row earlier.
      el.dataset["size"] = size === "medium" && modes?.querySelector("[data-bar-row]") ? "rows" : size;
      const height = el.getBoundingClientRect().height - (Number.parseFloat(getComputedStyle(el).paddingBottom) || 0);
      if (height > 0) root.style.setProperty("--bar-height", `${Math.ceil(height)}px`);
    };
    measure();
    const observer = typeof ResizeObserver === "function" ? new ResizeObserver(measure) : null;
    observer?.observe(el, { box: "border-box" });
    // What a page puts there comes after the bar.
    if (modes) observer?.observe(modes);
    return () => {
      observer?.disconnect();
      root.style.removeProperty("--bar-height");
    };
  }, [bar]);
}

/**
 * How the bar lays itself out, by how much text fits in it (its width in rem, so larger text counts as a narrower window):
 * all in words; the quieter buttons as icons; the page's modes on a row of their own; a phone's two short lines; and with
 * very large text the main action on a row of its own too.
 */
export function barSize(rem: number): "wide" | "medium" | "rows" | "phone" | "tight" {
  return rem >= 88 ? "wide" : rem >= 70 ? "medium" : rem > 51.25 ? "rows" : rem >= 18 ? "phone" : "tight";
}

/** Where the page is: the section (a link back, its arrow alone on a phone) and the page. */
function Steps({ crumbs }: { crumbs: readonly Crumb[] }) {
  const { t } = useI18n();
  if (crumbs.length === 0) return <span className="crumbs" />;
  return (
    <nav className="crumbs" aria-label={t("shell.breadcrumb")} data-testid="breadcrumbs">
      <ol className="crumbs-list">
        {crumbs.map((crumb, i) => {
          const last = i === crumbs.length - 1;
          return (
            <li key={i} className="crumb">
              {crumb.to && !last ? (
                <Link to={crumb.to} className="crumb-link">
                  <Icon name="arrowLeft" className="crumb-back" />
                  <span className="crumb-label">{crumb.label}</span>
                </Link>
              ) : (
                <span className={last ? "crumb-current" : undefined} aria-current={last ? "page" : undefined} title={last ? crumb.label : undefined}>
                  {crumb.label}
                </span>
              )}
              {last ? null : (
                <span className="crumb-sep" aria-hidden="true">
                  /
                </span>
              )}
            </li>
          );
        })}
      </ol>
    </nav>
  );
}
