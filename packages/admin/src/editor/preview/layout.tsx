// Whether a media query matches, and the tab bars of the frame's panel and the entry's drawer: one tab stop, the arrow keys,
// Home and End move along it and select (the WAI-ARIA tabs pattern), each panel kept in the page while another shows
// (`hidden`), so the form keeps what is typed.
import { useLayoutEffect, useRef, useState, useSyncExternalStore, type KeyboardEvent, type ReactNode } from "react";
import { Icon, type IconName } from "../../components/icons.js";

/** Whether a media query matches, following changes. */
export function useMediaQuery(query: string): boolean {
  return useSyncExternalStore(
    (onChange) => {
      if (typeof window.matchMedia !== "function") return () => {};
      const list = window.matchMedia(query);
      list.addEventListener("change", onChange);
      return () => list.removeEventListener("change", onChange);
    },
    () => (typeof window.matchMedia === "function" ? window.matchMedia(query).matches : false),
    () => false,
  );
}

export interface TabItem<T extends string> {
  id: T;
  label: string;
  icon?: IconName;
  /** Drawn alone in place of the words while another tab is shown, where the tabs have no room for every word. */
  small?: IconName;
  /** A count beside the label (problems). */
  count?: string | null;
  /** A mark after the label, and the sentence it adds to the tab's name (something waits there). */
  mark?: { drawn: ReactNode; words: string } | null;
}

/**
 * Whether the tabs' words don't fit beside each other: measured on an unseen row of them (`.tab-ruler`), so it follows the language, the size of the
 * text and the panel's width. While nothing is laid out (the panel is closed) it stays as it was.
 */
function useCrowded(shrinks: boolean) {
  const list = useRef<HTMLDivElement>(null);
  const ruler = useRef<HTMLDivElement>(null);
  const [crowded, setCrowded] = useState(false);
  useLayoutEffect(() => {
    const [row, words] = [list.current, ruler.current];
    if (!shrinks || row === null || words === null) return;
    const measure = () => {
      if (row.clientWidth > 0) setCrowded(words.offsetWidth > row.clientWidth);
    };
    measure();
    if (typeof ResizeObserver !== "function") return;
    const sizes = new ResizeObserver(measure);
    sizes.observe(row);
    sizes.observe(words);
    return () => sizes.disconnect();
  }, [shrinks]);
  return { list, ruler, crowded };
}

/** The id of a tab and of the panel it controls. */
export const tabIds = (prefix: string, id: string) => ({ tab: `${prefix}-tab-${id}`, panel: `${prefix}-panel-${id}` });

export function TabBar<T extends string>({
  label,
  prefix,
  tabs,
  selected,
  onSelect,
  end,
  className,
}: {
  label: string;
  prefix: string;
  tabs: readonly TabItem<T>[];
  selected: T;
  /** `by`: pressed (a click, Enter or Space on it), or reached with the arrow keys along the bar. */
  onSelect: (id: T, by: "press" | "keys") => void;
  end?: ReactNode;
  className?: string;
}) {
  const shrinks = tabs.some((tab) => tab.small !== undefined);
  const { list, ruler, crowded } = useCrowded(shrinks);
  const move = (event: KeyboardEvent<HTMLButtonElement>, index: number) => {
    const last = tabs.length - 1;
    const to = event.key === "ArrowRight" ? (index === last ? 0 : index + 1) : event.key === "ArrowLeft" ? (index === 0 ? last : index - 1) : event.key === "Home" ? 0 : event.key === "End" ? last : null;
    if (to === null) return;
    event.preventDefault();
    const next = tabs[to]!;
    onSelect(next.id, "keys");
    document.getElementById(tabIds(prefix, next.id).tab)?.focus();
  };
  return (
    <div className={`split-tabs${className ? ` ${className}` : ""}`}>
      <div ref={list} className="split-tablist" role="tablist" aria-label={label}>
        {tabs.map((tab, index) => {
          const ids = tabIds(prefix, tab.id);
          const isSelected = tab.id === selected;
          const short = crowded && !isSelected && tab.small !== undefined;
          const icon = short ? tab.small : tab.icon;
          return (
            <button
              key={tab.id}
              type="button"
              role="tab"
              id={ids.tab}
              className="split-tab"
              aria-selected={isSelected}
              aria-controls={ids.panel}
              tabIndex={isSelected ? 0 : -1}
              title={short ? tab.label : undefined}
              data-short={short ? "" : undefined}
              data-testid={`${prefix}-tab-${tab.id}`}
              onClick={() => onSelect(tab.id, "press")}
              onKeyDown={(e) => move(e, index)}
            >
              {icon ? <Icon name={icon} /> : null}
              <span className={short ? "visually-hidden" : "split-tab-words"}>{tab.label}</span>
              {tab.count ? <span className="panel-count">{tab.count}</span> : null}
              {tab.mark ? (
                <>
                  {tab.mark.drawn}
                  <span className="visually-hidden"> {tab.mark.words}</span>
                </>
              ) : null}
            </button>
          );
        })}
      </div>
      {shrinks ? (
        <div ref={ruler} className="split-tablist tab-ruler" aria-hidden="true">
          {tabs.map((tab) => (
            <span key={tab.id} className="split-tab">
              <span data-words={tab.label} />
              {tab.mark?.drawn}
            </span>
          ))}
        </div>
      ) : null}
      {end ? <div className="split-tabs-end">{end}</div> : null}
    </div>
  );
}
