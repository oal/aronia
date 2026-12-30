// A list's filters in the panel's Site tab (docs/spec/13-admin.md#content), under Find and in the place of the site's pages,
// which are one press away and give way to the filters again. The list itself is on the stage. Over the page, where the
// panel hides the list, a button at its foot shows it.
import { useContext, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { Button as AriaButton, Label, Radio, RadioGroup } from "react-aria-components";
import { useI18n } from "../i18n/i18n.js";
import { PanelSlot, ShellContext, useLentPanel } from "./frame.js";
import { Icon } from "./icons.js";
import { Button, type Option } from "./ui.js";

const TITLE = "list-panel-title";

export interface ListPanelProps {
  /** What the list has, as its page's heading says. */
  name: string;
  /** How many filters are set. */
  active: number;
  onClear: () => void;
  /** How many the list shows, said as it changes; null while it is read. */
  count: string | null;
  children: ReactNode;
}

/** The filters of the list on the stage, drawn in the panel while its page shows. */
export function ListPanel({ name, active, onClear, count, children }: ListPanelProps) {
  const { t } = useI18n();
  const panel = useLentPanel("site");
  const { take, taken } = panel;
  const back = useRef(false);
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
  return (
    <PanelSlot place="site">
      {taken ? (
        <section className="list-panel" aria-labelledby={TITLE} data-testid="list-panel">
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
          <h2 id={TITLE} className="list-panel-title" tabIndex={-1}>
            {name}
          </h2>
          {children}
          <div className="list-panel-foot">
            <p className="list-panel-count" role="status" data-testid="list-count">
              {count}
            </p>
            {active > 0 ? (
              <Button
                variant="quiet"
                size="sm"
                onPress={() => {
                  onClear();
                  document.getElementById(TITLE)?.focus();
                }}
              >
                {t("changesets.clearFilters")}
              </Button>
            ) : null}
          </div>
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

/** On the stage, while the panel doesn't show the filters: opens them there, and says how many are set. */
export function ListFiltersButton({ active }: { active: number }) {
  const { t } = useI18n();
  const { panel } = useContext(ShellContext);
  if (panel.taken && panel.shown === "site") return null;
  return (
    <Button
      icon="filter"
      onPress={() => {
        panel.take(true);
        panel.show("site", TITLE);
      }}
      data-testid="list-filters"
    >
      {t("changesets.filters")}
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
  const id = useId();
  const { panel } = useContext(ShellContext);
  const [text, setText] = useState(value);
  const sent = useRef(value);
  // Changed otherwise (Back, a link, Clear filters): that is what the box shows.
  useEffect(() => {
    if (value === sent.current) return;
    sent.current = value;
    setText(value);
  }, [value]);
  const send = () => {
    if (text.trim() === sent.current.trim()) return;
    sent.current = text.trim();
    onChange(text.trim());
  };
  useEffect(() => {
    if (text.trim() === sent.current.trim()) return;
    const timer = setTimeout(send, 250);
    return () => clearTimeout(timer);
  });
  return (
    <div className="field panel-search">
      <label className="field-label" htmlFor={id}>
        {label}
      </label>
      <span className="search-input">
        <Icon name="search" />
        <input
          id={id}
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
