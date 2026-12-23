// The compare route's rail (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): the changeset's entries in its order,
// each with a Reviewed tick (Looked at, for a published changeset; the reviewer's own note, kept in this browser), how many are ticked, and for the selected
// entry the pages it shows on: its own address, then the pages that use it one step out, and how many entries use it
// without a page. Picking a page loads it in both frames. On a phone's screen the rail is two selects above the frames
// instead (`ComparePicker`): the entry (ticked ones marked) and the page. Holds no rule.
import { Badge, CheckboxField, SelectField, type Tone } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";

/** What a tick means: Reviewed (an open changeset) or Looked at (a published one, M24-B2). */
export type TickWording = "reviewed" | "looked";

/** An entry in the rail, as the page worked it out from changesets.get. */
export interface RailEntry {
  id: string;
  title: string;
  /** Its type's label and what the changeset does to it, said in a line. */
  meta: string;
  /** Badges for what decides what the frames show (new, taken down) and, for a published changeset, its notes (changed again, moved). */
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
  /** Reviewed (the default) or Looked at. */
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
  const ticked = entries.filter((e) => reviewed.has(e.id)).length;
  const looked = wording === "looked";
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
                  <span className="compare-entry-title">{entry.title}</span>
                  <span className="compare-entry-meta">{entry.meta}</span>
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
                    <ul className="compare-page-list" aria-label={t("compare.pages", { title: entry.title })}>
                      {pages.map((page) => (
                        <li key={page.key}>
                          <button type="button" className="compare-page" aria-current={page.key === current ? "page" : undefined} onClick={() => onPage(page)} data-testid="compare-page">
                            <span className="compare-page-path">{page.label}</span>
                            {page.via !== null ? <span className="compare-page-via">{t("compare.pages.via", { title: page.via })}</span> : null}
                          </button>
                        </li>
                      ))}
                    </ul>
                  )}
                  {withoutPage > 0 ? (
                    <p className="compare-pages-note muted" data-testid="compare-without-page">
                      {t("compare.pages.withoutPage", { count: withoutPage })}
                    </p>
                  ) : null}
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
      {selected !== null ? <SelectField className="compare-pick-entry" label={t("compare.pick.entry")} value={selected} onChange={onSelect} options={entryOptions} /> : null}
      {pageOptions.length > 0 && current !== null && pageOptions.some((o) => o.id === current) ? (
        <SelectField
          className="compare-pick-page"
          label={t("compare.pick.page")}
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
