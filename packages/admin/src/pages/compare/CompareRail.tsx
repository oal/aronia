// The compare route's rail (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): the changeset's entries in its order,
// each by its title (its type for assistive tech and where titles collide), only the badges that stand out, and a
// Reviewed tick (Checked, for a published changeset; the reviewer's own note, kept in this browser), how many are
// ticked, and for the selected entry its own address and one folded disclosure of the pages that use it one step out
// (leading with page titles, with how many entries use it without a page inside). Picking a page loads it in both
// frames. On a phone's screen the rail is two selects above the frames instead (`ComparePicker`): the entry (ticked
// ones marked) and the page. Holds no rule.
import { useId, useState } from "react";
import { Badge, CheckboxField, SelectField, type Tone } from "../../components/ui.js";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";

/** What a tick means: Reviewed (an open changeset) or Checked (a published one, M24-B2). */
export type TickWording = "reviewed" | "looked";

/** An entry in the rail, as the page worked it out from changesets.get. */
export interface RailEntry {
  id: string;
  title: string;
  /** Its type's label: available to assistive technology, and shown where two entries share a title. */
  type: string;
  /** Only what stands out: new, taken down, moved, changed again since. */
  badges: readonly { tone: Tone; label: string }[];
  /** What it is in the changeset now: its tick holds only while this stays the same. */
  fingerprint: string;
}

/** A page the selected entry shows on. */
export interface RailPage {
  key: string;
  /** The address it is at: after, else before. */
  label: string;
  /** The entry the page is (null for the selected entry's own). */
  via: string | null;
}

export interface CompareRailProps {
  entries: readonly RailEntry[];
  selected: string | null;
  onSelect: (entry: string) => void;
  /** Ticked entries (their ids), as they are now. */
  reviewed: ReadonlySet<string>;
  /** Reviewed (the default) or Checked. */
  wording?: TickWording;
  onReviewed: (entry: RailEntry, reviewed: boolean) => void;
  /** The selected entry's pages; null while they are read. */
  pages: readonly RailPage[] | null;
  /** How many entries use the selected one without a page of their own (none of them shows it). */
  withoutPage: number;
  /** The page both frames show (its key), if it is one of `pages`. */
  current: string | null;
  onPage: (page: RailPage) => void;
}

export function CompareRail({ entries, selected, onSelect, reviewed, wording = "reviewed", onReviewed, pages, withoutPage, current, onPage }: CompareRailProps) {
  const { t } = useI18n();
  const usesId = useId();
  const ticked = entries.filter((e) => reviewed.has(e.id)).length;
  const looked = wording === "looked";
  const duplicates = new Set(entries.map((e) => e.title).filter((title, i, all) => all.indexOf(title) !== i || all.lastIndexOf(title) !== i));
  const [choice, setChoice] = useState<{ key: string; open: boolean } | null>(null);
  return (
    <nav className="compare-rail" aria-label={t("compare.rail")} data-testid="compare-rail">
      <div className="compare-progress">
        <p id="compare-progress-label" className="compare-progress-text" data-testid="compare-progress">
          {t(looked ? "compare.looked.progress" : "compare.progress", { done: ticked, count: entries.length })}
        </p>
        <progress className="compare-progress-bar" max={Math.max(1, entries.length)} value={ticked} aria-labelledby="compare-progress-label" />
      </div>
      <ul className="compare-entries">
        {entries.map((entry) => {
          const isSelected = entry.id === selected;
          return (
            <li key={entry.id} className="compare-entry" data-selected={isSelected ? "true" : undefined} data-testid="compare-entry">
              <div className="compare-entry-row">
                <CheckboxField isSelected={reviewed.has(entry.id)} onChange={(value) => onReviewed(entry, value)}>
                  <span className="visually-hidden">{t(looked ? "compare.lookedEntry" : "compare.reviewedEntry", { title: entry.title })}</span>
                </CheckboxField>
                <button type="button" className="compare-entry-pick" aria-current={isSelected ? "true" : undefined} onClick={() => onSelect(entry.id)} data-testid="compare-entry-pick">
                  <span className="compare-entry-title">
                    {entry.title}
                    <span className={duplicates.has(entry.title) ? "compare-entry-type" : "visually-hidden"}> {entry.type}</span>
                  </span>
                  {entry.badges.length > 0 ? (
                    <span className="compare-entry-badges">
                      {entry.badges.map((badge) => (
                        <Badge key={badge.label} tone={badge.tone} className="compare-entry-badge">
                          {badge.label}
                        </Badge>
                      ))}
                    </span>
                  ) : null}
                </button>
              </div>
              {isSelected ? (
                <div className="compare-pages">
                  {pages === null ? (
                    <p className="compare-pages-note muted">{t("compare.pages.loading")}</p>
                  ) : pages.length === 0 ? (
                    <p className="compare-pages-note muted">{t("compare.pages.none")}</p>
                  ) : (
                    (() => {
                      const own = pages.find((p) => p.key === "own") ?? null;
                      const others = pages.filter((p) => p.key !== "own");
                      const stateKey = `${entry.id}|${current ?? ""}`;
                      const auto = own === null || others.some((p) => p.key === current);
                      const expanded = choice?.key === stateKey ? choice.open : auto;
                      const toggle = () => setChoice({ key: stateKey, open: !expanded });
                      return (
                        <>
                          {own ? (
                            <ul className="compare-page-list" aria-label={t("compare.pages", { title: entry.title })}>
                              <li>
                                <button type="button" className="compare-page compare-page-own" aria-current={own.key === current ? "page" : undefined} onClick={() => onPage(own)} data-testid="compare-page">
                                  <span className="compare-page-path">{own.label}</span>
                                </button>
                              </li>
                            </ul>
                          ) : null}
                          {others.length > 0 || withoutPage > 0 ? (
                            <div className="compare-uses">
                              <button type="button" className="compare-uses-toggle" aria-expanded={expanded} aria-controls={usesId} onClick={toggle} data-testid="compare-uses-toggle">
                                <Icon name={expanded ? "chevronDown" : "chevronRight"} />
                                {t("compare.pages.uses", { count: others.length })}
                              </button>
                              {expanded ? (
                                <div id={usesId} className="compare-uses-body">
                                  {others.length > 0 ? (
                                    <ul className="compare-page-list" aria-label={t("compare.pages.usedBy", { title: entry.title })}>
                                      {others.map((page) => (
                                        <li key={page.key}>
                                          <button type="button" className="compare-page" aria-current={page.key === current ? "page" : undefined} onClick={() => onPage(page)} data-testid="compare-page">
                                            <span className="compare-page-title">{page.via ?? t("entry.untitled")}</span>
                                            <span className="compare-page-path">{page.label}</span>
                                          </button>
                                        </li>
                                      ))}
                                    </ul>
                                  ) : null}
                                  {withoutPage > 0 ? (
                                    <p className="compare-pages-note muted" data-testid="compare-without-page">
                                      {t("compare.pages.withoutPage", { count: withoutPage })}
                                    </p>
                                  ) : null}
                                </div>
                              ) : null}
                            </div>
                          ) : null}
                        </>
                      );
                    })()
                  )}
                </div>
              ) : null}
            </li>
          );
        })}
      </ul>
    </nav>
  );
}

export interface ComparePickerProps {
  entries: readonly RailEntry[];
  selected: string | null;
  onSelect: (entry: string) => void;
  reviewed: ReadonlySet<string>;
  wording?: TickWording;
  pages: readonly RailPage[] | null;
  current: string | null;
  onPage: (page: RailPage) => void;
}

/** The rail on a phone's screen: the entry and the page as two selects, so the frames start near the top. */
export function ComparePicker({ entries, selected, onSelect, reviewed, wording = "reviewed", pages, current, onPage }: ComparePickerProps) {
  const { t } = useI18n();
  const looked = wording === "looked";
  const entryOptions = entries.map((e) => ({ id: e.id, label: reviewed.has(e.id) ? t(looked ? "compare.pick.looked" : "compare.pick.reviewed", { title: e.title }) : e.title }));
  const pageOptions = (pages ?? []).map((p) => ({ id: p.key, label: p.via !== null ? `${p.label} (${p.via})` : p.label }));
  const ticked = entries.filter((e) => reviewed.has(e.id)).length;
  return (
    <div className="compare-picker" role="group" aria-label={t("compare.rail")} data-testid="compare-picker">
      {selected !== null ? <SelectField className="compare-pick-entry" label={t("compare.pick.entry")} hideLabel value={selected} onChange={onSelect} options={entryOptions} /> : null}
      {pageOptions.length > 0 && current !== null && pageOptions.some((o) => o.id === current) ? (
        <SelectField
          className="compare-pick-page"
          label={t("compare.pick.page")}
          hideLabel
          value={current}
          onChange={(key) => {
            const page = pages?.find((p) => p.key === key);
            if (page) onPage(page);
          }}
          options={pageOptions}
        />
      ) : null}
      {pages === null ? <p className="compare-pages-note muted">{t("compare.pages.loading")}</p> : null}
      <p className="compare-picker-progress muted" data-testid="compare-progress">
        {t(looked ? "compare.looked.progress" : "compare.progress", { done: ticked, count: entries.length })}
      </p>
    </div>
  );
}
