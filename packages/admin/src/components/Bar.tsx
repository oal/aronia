// The bar at the foot of every page (docs/spec/13-admin.md#structure): the button that opens and closes the panel, the
// address as steps, the page's modes, its save state beside where edits go, and its main action. The modes, the state and
// the action are the page's own, drawn into the bar with BarSlot (components/frame.tsx).
import { Link } from "@tanstack/react-router";
import { useImperativeHandle, useLayoutEffect, useRef, type Ref } from "react";
import { WaitsMark, useWaitsWords } from "../assistant/Waits.js";
import type { AssistantWaits } from "../assistant/AssistantProvider.js";
import { useI18n } from "../i18n/i18n.js";
import { sectionSplat } from "../extensions/sections/runtime.js";
import { searchFromText } from "../extensions/sections/search.js";
import type { BarPlace, BarSize, Crumb } from "./frame.js";
import { Icon, Mark } from "./icons.js";
import { WorkingInSwitch } from "./WorkingIn.js";

export interface BarProps {
  ref?: Ref<HTMLElement>;
  crumbs: readonly Crumb[];
  /** Nothing on the page goes to a draft: no switch for where edits go. */
  plain?: boolean;
  panelOpen: boolean;
  onTogglePanel: () => void;
  toggleRef?: Ref<HTMLButtonElement>;
  /** What the assistant has for the person: marked on the panel's button while the panel is closed. */
  waits?: AssistantWaits | null;
  /** How many reviews wait for the person: on the panel's button, whether it is open or not. */
  waiting?: string | null;
  onSize?: (size: BarSize) => void;
  /** Given the elements a page's modes, save state and action are drawn into. */
  slotRef: (place: BarPlace) => Ref<HTMLDivElement>;
}

export function Bar({ ref, crumbs, plain = false, panelOpen, onTogglePanel, toggleRef, waits = null, waiting = null, onSize, slotRef }: BarProps) {
  const { t } = useI18n();
  const words = useWaitsWords(waits);
  const marked = waits !== null && !panelOpen;
  const bar = useRef<HTMLElement>(null);
  useImperativeHandle(ref, () => bar.current!, []);
  useBarHeight(bar, onSize);
  const name = [t("panel.label"), ...(waiting === null ? [] : [t("today.tab", { count: waiting })]), ...(marked && words !== null ? [words] : [])].join(". ");
  return (
    <section ref={bar} className="bar" data-plain={plain ? "" : undefined} aria-label={t("bar.label")} data-testid="bar">
      {/* The name stays and the state is aria-expanded's; the tooltip says what a press does. */}
      <button
        ref={toggleRef}
        type="button"
        className="bar-panel"
        aria-label={name}
        title={t(panelOpen ? "panel.close" : "panel.open")}
        aria-expanded={panelOpen}
        aria-controls="panel"
        onClick={onTogglePanel}
        data-testid="panel-toggle"
      >
        <Icon name="menu" className="bar-panel-menu" />
        <Mark />
        {waiting !== null ? (
          <span className="bar-waiting" aria-hidden="true" data-testid="panel-waiting">
            {waiting}
          </span>
        ) : null}
        {marked ? <WaitsMark waits={waits} /> : null}
      </button>
      <Steps crumbs={crumbs} />
      <div className="bar-slot bar-modes" ref={slotRef("modes")} />
      <div className="bar-end">
        <div className="bar-layer">
          <div className="bar-slot bar-save" ref={slotRef("state")} />
          {plain ? null : <WorkingInSwitch />}
        </div>
        <div className="bar-slot bar-action" ref={slotRef("action")} />
      </div>
    </section>
  );
}

/**
 * Lays the bar out by its width (`data-size`) and tells the rest of the frame how high the bar is (`--bar-height`). Without the safe area under it, which whoever uses the height adds.
 */
function useBarHeight(bar: { readonly current: HTMLElement | null }, onSize: ((size: BarSize) => void) | undefined) {
  const told = useRef(onSize);
  told.current = onSize;
  useLayoutEffect(() => {
    const el = bar.current;
    if (!el) return;
    const root = document.documentElement;
    const modes = el.querySelector(".bar-modes");
    const action = el.querySelector(".bar-action");
    const measure = () => {
      // Not laid out (the bar is hidden, or there is no layout at all): as with room for everything.
      const rem = el.clientWidth / (Number.parseFloat(getComputedStyle(root).fontSize) || 16);
      const size = el.clientWidth === 0 ? "wide" : barSize(rem, window.innerHeight <= LOW_WINDOW, Number(action?.querySelector<HTMLElement>("[data-bar-row]")?.dataset["barRow"] ?? ONE_ROW));
      told.current?.(size);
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
    if (action) observer?.observe(action);
    // A window that only gets lower doesn't change the bar's own size.
    window.addEventListener("resize", measure);
    return () => {
      observer?.disconnect();
      window.removeEventListener("resize", measure);
      root.style.removeProperty("--bar-height");
    };
  }, [bar]);
}

/**
 * How the bar lays itself out, by how much text fits in it (its width in rem, so larger text counts as a narrower window):
 * all in words; the quieter buttons as icons; the page's modes on a row of their own; then one line with the rest in its
 * "…" menu: with the modes (a small tablet, and a phone on its side, which has no height for two rows), with one button for
 * them (a phone), and that button on a second row (the narrowest, and earlier when the main action's word is long: `rowsBelow`). With very large text the main action has its own row.
 */
export function barSize(rem: number, low = false, rowsBelow = ONE_ROW): BarSize {
  if (rem >= 88) return "wide";
  if (rem >= 70) return "medium";
  if (rem > 51.25 && !low) return "rows";
  return rem >= 38 ? "small" : rem >= rowsBelow ? "phone" : rem >= 18 ? "narrow" : "tight";
}

/** From here a phone's bar is one row, unless its main action says that it needs more. */
const ONE_ROW = 23;

/** A window this low is a phone's on its side. */
const LOW_WINDOW = 480;

/** Where the page is: the section (a link back, its arrow alone on a phone) and the page. */
function Steps({ crumbs }: { crumbs: readonly Crumb[] }) {
  const { t } = useI18n();
  if (crumbs.length === 0) return <span className="crumbs" />;
  return (
    <nav className="crumbs" aria-label={t("shell.breadcrumb")} data-testid="breadcrumbs">
      <ol className="crumbs-list">
        {crumbs.map((crumb, i) => {
          const last = i === crumbs.length - 1;
          const section = crumb.section !== undefined && crumb.path !== undefined ? { section: crumb.section, path: crumb.path, search: crumb.search as Readonly<Record<string, string>> | undefined } : null;
          const link = last ? null : section !== null ? (
            <Link to="/$section/$" params={{ section: section.section, _splat: sectionSplat(section.path) }} search={searchFromText(section.search) as never} className="crumb-link">
              <Icon name="arrowLeft" className="crumb-back" />
              <span className="crumb-label">{crumb.label}</span>
            </Link>
          ) : crumb.to ? (
            <Link to={crumb.to} search={crumb.search ?? {}} className="crumb-link">
              <Icon name="arrowLeft" className="crumb-back" />
              <span className="crumb-label">{crumb.label}</span>
            </Link>
          ) : null;
          return (
            <li key={i} className="crumb">
              {link ?? (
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
