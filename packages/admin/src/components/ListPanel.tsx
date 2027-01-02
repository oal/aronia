// A list's filters in the panel's Site tab (docs/spec/13-admin.md#content), under Find and in the place of the site's pages,
// which are one press away and give way to the filters again. The list itself is on the stage. Over the page, where the
// panel hides the list, a button at its foot shows it.
import { createContext, useContext, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { Button as AriaButton, Label, Radio, RadioGroup } from "react-aria-components";
import { useI18n } from "../i18n/i18n.js";
import { useMediaQuery } from "../editor/preview/layout.js";
import { PANEL_BESIDE, PanelSlot, ShellContext, useLentPanel } from "./frame.js";
import { Icon, type IconName } from "./icons.js";
import { Button, EmptyState, type Option } from "./ui.js";

const TITLE = "list-panel-title";
const SEARCH = "list-panel-search";

/** How many times Clear filters was pressed, so a search with a write still pending drops it. */
const ListPanelContext = createContext(0);

export interface ListPanelProps {
  /** What the list has, as its page's heading says. */
  name: string;
  /** How many filters are set. */
  active: number;
  onClear: () => void;
  /** How many the list shows, said as it changes; null while it is read. */
  count: string | null;
  /** A panel with nothing else in it (the asset picker's): no way back to the site's pages. */
  alone?: boolean;
  children: ReactNode;
}

/** The filters of the list on the stage, drawn in the panel while its page shows. */
export function ListPanel({ name, active, onClear, count, alone = false, children }: ListPanelProps) {
  const { t } = useI18n();
  const panel = useLentPanel("site");
  const { take, taken } = panel;
  const beside = useMediaQuery(PANEL_BESIDE);
  const back = useRef(false);
  const [cleared, setCleared] = useState(0);
  const pages = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    take(true);
    return () => take(false);
  }, [take]);
  // The way back to the site's pages is gone once it is pressed: the focus goes to the way back to the filters.
  useEffect(() => {
    if (!back.current || taken) return;
    back.current = false;
    pages.current?.querySelector("button")?.focus();
  }, [taken]);
  const filters = () => {
    take(true);
    panel.show("site", TITLE);
  };
  const wayBack = (
    <AriaButton
      className="nav-link list-panel-back"
      onPress={() => {
        back.current = true;
        take(false);
      }}
    >
      <Icon name="arrowLeft" />
      <span>{t("content.tree.label")}</span>
    </AriaButton>
  );
  return (
    <PanelSlot place="site">
      {taken ? (
        <section className="list-panel" aria-labelledby={TITLE} data-testid="list-panel">
          {/* Over the page the person opened the panel to search or filter: that comes first there. */}
          {beside && !alone ? wayBack : null}
          <div className="list-panel-head">
            <h2 id={TITLE} className="list-panel-title" tabIndex={-1}>
              {name}
            </h2>
            <p className="list-panel-count" role="status" data-testid="list-count">
              {count}
            </p>
            {active > 0 ? (
              <div className="list-panel-set">
                <span>{t("list.filtersSet", { count: active })}</span>
                <Button
                  variant="quiet"
                  size="sm"
                  onPress={() => {
                    setCleared((n) => n + 1);
                    onClear();
                    document.getElementById(TITLE)?.focus();
                  }}
                >
                  {t("changesets.clearFilters")}
                </Button>
              </div>
            ) : null}
          </div>
          <ListPanelContext value={cleared}>{children}</ListPanelContext>
          {beside || alone ? null : wayBack}
          <div className="list-panel-done">
            <Button variant="primary" onPress={panel.picked}>
              {t("list.showList")}
            </Button>
          </div>
        </section>
      ) : (
        <div ref={pages}>
          <AriaButton className="nav-link" onPress={filters} data-testid="list-filters-back">
            <Icon name="filter" />
            <span>{t("list.filtersFor", { name })}</span>
            <ActiveCount active={active} />
          </AriaButton>
        </div>
      )}
    </PanelSlot>
  );
}

/** On the stage, while the panel doesn't show the filters: opens them there, with the focus in the search where the list has one, and says how many are set. */
export function ListFiltersButton({ active, search = true }: { active: number; search?: boolean }) {
  const { t } = useI18n();
  const { panel } = useContext(ShellContext);
  if (panel.taken && panel.shown === "site") return null;
  return (
    <Button
      icon={search ? "search" : "filter"}
      onPress={() => {
        panel.take(true);
        panel.show("site", search ? SEARCH : TITLE);
      }}
      data-testid="list-filters"
    >
      {t(search ? "list.searchAndFilter" : "changesets.filters")}
      <ActiveCount active={active} />
    </Button>
  );
}

function ActiveCount({ active }: { active: number }) {
  const { t } = useI18n();
  if (active === 0) return null;
  return (
    <span className="filters-count">
      <span aria-hidden="true">{active}</span>
      <span className="visually-hidden">{t("changesets.filtersActive", { count: active })}</span>
    </span>
  );
}

/** In the list's place when its filters leave nothing: they are cleared here too, and `text`, the list's own search, is found everywhere. */
export function NothingMatches({ icon, title, onClear, text }: { icon: IconName; title: string; onClear: () => void; text?: string | undefined }) {
  const { t } = useI18n();
  const { findText } = useContext(ShellContext);
  const root = useRef<HTMLDivElement>(null);
  return (
    <div ref={root}>
      <EmptyState
        icon={icon}
        title={title}
        actions={
          <>
            <Button
              size="sm"
              onPress={() => {
                // The button goes with the card: the focus goes to the page's heading.
                const heading = root.current?.closest("main, .asset-picker-stage")?.querySelector<HTMLElement>("h1");
                onClear();
                heading?.setAttribute("tabindex", "-1");
                heading?.focus();
              }}
            >
              {t("changesets.clearFilters")}
            </Button>
            {text ? (
              <Button size="sm" icon="search" onPress={() => findText(text)} data-testid="find-everywhere">
                {t("list.findEverywhere", { text })}
              </Button>
            ) : null}
          </>
        }
      />
    </div>
  );
}

/** A list's main filter: its choices all in sight, one press each, with how many there are of each where that is known. */
export function PanelChoice<T extends string>({ label, value, options, onChange }: { label: string; value: T; options: readonly (Option<T> & { count?: number | undefined })[]; onChange: (value: T) => void }) {
  const { number } = useI18n();
  return (
    <RadioGroup className="panel-choice" value={value} onChange={(next) => onChange(next as T)}>
      <Label className="field-label">{label}</Label>
      {options.map((o) => (
        <Radio key={o.id} value={o.id} className="nav-link">
          <span>
            {o.label}
            {o.count === undefined ? null : <span className="panel-choice-count"> {number(o.count)}</span>}
          </span>
          <Icon name="check" className="panel-choice-mark" />
        </Radio>
      ))}
    </RadioGroup>
  );
}

/** A list's own search. `value` changes once the typing pauses, or at Enter, which over the page shows the list too. */
export function PanelSearch({ label, value, onChange, testId, children }: { label: string; value: string; onChange: (value: string) => void; testId?: string; children?: ReactNode }) {
  const { panel } = useContext(ShellContext);
  const cleared = useContext(ListPanelContext);
  const lastClear = useRef(cleared);
  const [text, setText] = useState(value);
  const sent = useRef(value);
  const latest = useRef(onChange);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  useEffect(() => {
    latest.current = onChange;
  });
  // Changed otherwise (Back, a link, Clear filters): that is what the box shows.
  useEffect(() => {
    if (value === sent.current) return;
    sent.current = value;
    setText(value);
  }, [value]);
  // Clear filters drops a write still waiting on its pause, even when `value` was already empty.
  useEffect(() => {
    if (cleared === lastClear.current) return;
    lastClear.current = cleared;
    clearTimeout(timer.current);
    timer.current = undefined;
    sent.current = "";
    setText("");
  }, [cleared]);
  const send = () => {
    if (text.trim() === sent.current.trim()) return;
    sent.current = text.trim();
    latest.current(text.trim());
  };
  // A new redraw of the list doesn't put the pause off: only new text does.
  useEffect(() => {
    if (text.trim() === sent.current.trim()) return;
    timer.current = setTimeout(send, 250);
    return () => {
      clearTimeout(timer.current);
      timer.current = undefined;
    };
  }, [text]);
  return (
    <div className="field panel-search">
      <label className="field-label" htmlFor={SEARCH}>
        {label}
      </label>
      <span className="search-input">
        <Icon name="search" />
        <input
          id={SEARCH}
          className="input"
          type="search"
          value={text}
          spellCheck={false}
          autoComplete="off"
          onChange={(e) => setText(e.target.value)}
          onKeyDown={(e) => {
            if (e.key !== "Enter" || e.nativeEvent.isComposing) return;
            send();
            panel.picked();
          }}
          data-testid={testId}
        />
      </span>
      {children}
    </div>
  );
}
