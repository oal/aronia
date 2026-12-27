// The entry editor's arrangement (docs/spec/13-admin.md#layout): the Canvas layout on a wide screen (the preview the
// main area, the form an inspector column on the right), else the narrow arrangement (the form a centred column, the
// preview a sheet over the page), and the tab bars the inspector uses: one tab stop, the arrow keys, Home and End move
// along it and select (the WAI-ARIA tabs pattern), each panel kept in the page while another shows (`hidden`), so the
// form keeps what is typed.
import { useSyncExternalStore, type KeyboardEvent, type ReactNode } from "react";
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

/** The width from which the editor uses the Canvas layout. */
export const CANVAS_MIN_WIDTH = 1180;
export const CANVAS_QUERY = `(min-width: ${CANVAS_MIN_WIDTH}px)`;

/**
 * How the editor arranges the form and the preview: `canvas` (wide, with a preview, not translating: the preview the
 * main area, the form the inspector beside it), `write` (the same, for an entry written in write mode: the document the
 * main area, the preview and the entry's panels beside it), `narrow` (the form centred, the preview a sheet it opens),
 * or `plain` (no preview to show: the form centred alone). Translation mode needs two columns of form, so it is never
 * `canvas` or `write` (and lays out the form, not the document).
 */
export type Arrangement = "canvas" | "write" | "narrow" | "plain";

export function editorArrangement({ preview, wide, translating, write = false }: { preview: boolean; wide: boolean; translating: boolean; write?: boolean }): Arrangement {
  if (!preview) return "plain";
  if (!wide || translating) return "narrow";
  return write ? "write" : "canvas";
}

/** The two arrangements of a `[WriteMode]` type the person chooses between (the header's switch). */
export type WriteChoice = "write" | "canvas";

const choiceKey = (user: string | null, type: string) => `aronia:arrangement:${user ?? "-"}:${type}`;

/** The arrangement the person last chose for a type, Write unless they chose Canvas. */
export function readWriteChoice(user: string | null, type: string): WriteChoice {
  try {
    return localStorage.getItem(choiceKey(user, type)) === "canvas" ? "canvas" : "write";
  } catch {
    return "write";
  }
}

export function storeWriteChoice(user: string | null, type: string, choice: WriteChoice): void {
  try {
    if (choice === "write") localStorage.removeItem(choiceKey(user, type));
    else localStorage.setItem(choiceKey(user, type), choice);
  } catch {
    // Without storage, the choice lasts as long as the form.
  }
}

export interface TabItem<T extends string> {
  id: T;
  label: string;
  icon?: IconName;
  /** A count beside the label (problems). */
  count?: string | null;
  /** A mark after the label, and the sentence it adds to the tab's name (something waits there). */
  mark?: { drawn: ReactNode; words: string } | null;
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
      <div className="split-tablist" role="tablist" aria-label={label}>
        {tabs.map((tab, index) => {
          const ids = tabIds(prefix, tab.id);
          const isSelected = tab.id === selected;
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
              data-testid={`${prefix}-tab-${tab.id}`}
              onClick={() => onSelect(tab.id, "press")}
              onKeyDown={(e) => move(e, index)}
            >
              {tab.icon ? <Icon name={tab.icon} /> : null}
              <span>{tab.label}</span>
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
      {end ? <div className="split-tabs-end">{end}</div> : null}
    </div>
  );
}
