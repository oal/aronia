// The entries of a changeset under review, in the panel: each with this person's tick, its title and only what stands out,
// and under the selected one its changes to go to (or their wording), the pages it shows on and what can be done with it.
// Holds no rule.
import { Fragment, useId, useState, type ReactNode } from "react";
import { Badge, CheckboxField } from "../../components/ui.js";
import { Icon } from "../../components/icons.js";
import { fieldNameOf } from "../../components/FieldDiff.js";
import { useI18n } from "../../i18n/i18n.js";
import type { EntryChange } from "../../model/changes.js";
import { changeKey, topField } from "../../model/diff.js";
import type { FormModel } from "../../model/form.js";
import type { EntryDiff } from "../changeset/decision.js";
import { structuralChanges } from "../changeset/EntryChanges.js";
import type { ReviewRow } from "./entries.js";
import type { ReviewPage } from "./pages.js";
import type { SinceReview } from "./since.js";

/** What a tick means: Reviewed (an open changeset) or Checked (a published one). */
export type TickWording = "reviewed" | "looked";

export interface ReviewEntriesProps {
  rows: readonly ReviewRow[];
  /** The earlier review: an entry with something new since says so. */
  since: SinceReview | null;
  selected: string | null;
  onSelect: (entry: string) => void;
  ticked: ReadonlySet<string>;
  wording: TickWording;
  onTick: (row: ReviewRow, ticked: boolean) => void;
  /** Under an entry's title, while it isn't selected: what it changes, in a line. */
  summary: (row: ReviewRow) => string | null;
  /** What the selected entry shows under its title. */
  children: ReactNode;
}

export function ReviewEntries({ rows, since, selected, onSelect, ticked, wording, onTick, summary, children }: ReviewEntriesProps) {
  const { t } = useI18n();
  const titles = new Map<string, number>();
  for (const row of rows) titles.set(row.name, (titles.get(row.name) ?? 0) + 1);
  return (
    <ul className="review-entries" aria-label={t("compare.rail")} data-testid="compare-rail">
      {rows.map((row) => {
        const isSelected = row.id === selected;
        const line = isSelected ? null : summary(row);
        // Where only what changed shows, every entry has.
        const mark = since === null || !since.changed.has(row.id) || row.diff === null ? null : !row.diff.since?.read ? t("since.badge.unread") : since.show === "all" ? t("since.badge") : null;
        return (
          <li key={row.id} className="review-entry" data-selected={isSelected ? "true" : undefined} data-entry={row.id} data-testid="compare-entry">
            <div className="review-entry-row">
              {row.unreadable ? (
                <span className="review-entry-hidden">
                  <Icon name="lock" />
                </span>
              ) : (
                <CheckboxField isSelected={ticked.has(row.id)} isDisabled={row.fingerprint === null} onChange={(value) => onTick(row, value)}>
                  <span className="visually-hidden">{t(wording === "looked" ? "compare.lookedEntry" : "compare.reviewedEntry", { title: row.name })}</span>
                </CheckboxField>
              )}
              <button type="button" className="review-entry-pick" aria-current={isSelected ? "true" : undefined} onClick={() => onSelect(row.id)} data-testid="compare-entry-pick">
                <span className="review-entry-title">
                  {row.name}
                  <span className={(titles.get(row.name) ?? 0) > 1 ? "review-entry-type" : "visually-hidden"}> {row.typeName}</span>
                </span>
                {row.badges.length > 0 || mark !== null ? (
                  <span className="review-entry-badges">
                    {mark !== null ? <Badge tone="accent">{mark}</Badge> : null}
                    {row.badges.map((badge) => (
                      <Badge key={badge.label} tone={badge.tone}>
                        {badge.label}
                      </Badge>
                    ))}
                  </span>
                ) : null}
                {line !== null ? <span className="review-entry-summary">{line}</span> : null}
              </button>
            </div>
            {isSelected ? <div className="review-entry-body">{children}</div> : null}
          </li>
        );
      })}
    </ul>
  );
}

interface ChangeGroup {
  id: string;
  label: string;
  keys: string[];
}

/** The selected entry's changes by what they are in (a field, a move, who can read it, when it comes off the site), in reading order. */
function groupsOf(diff: EntryDiff, changes: readonly EntryChange[], model: FormModel, i18n: ReturnType<typeof useI18n>): ChangeGroup[] {
  const { t } = i18n;
  const structural = structuralChanges(diff);
  const languages = new Set(diff.parts.filter((p) => p.changes.length > 0).map((p) => p.locale));
  const groups: ChangeGroup[] = [];
  let next = 0;
  for (const change of changes) {
    if (change.kind === "structure") {
      const what = structural[next++];
      const key = what ? changeKey(what.kind) : null;
      groups.push({ id: change.key, label: `${key ? t(key) : (what?.kind ?? "")}${what?.locale ? ` (${i18n.languageName(what.locale)})` : ""}`, keys: [change.key] });
      continue;
    }
    const field = change.kind === "visibility" || change.kind === "publishUntil" ? null : topField(change.path);
    const id = field === null ? change.key : `${change.part}:${field}`;
    const last = groups.find((g) => g.id === id);
    if (last) {
      last.keys.push(change.key);
      continue;
    }
    const locale = diff.parts[change.part]?.locale ?? null;
    const name = field === null ? t(change.kind === "publishUntil" ? "change.publishUntil" : "change.visibility") : fieldNameOf(model, diff.type, field, t);
    groups.push({ id, label: languages.size > 1 && locale !== null ? `${name} (${i18n.languageName(locale)})` : name, keys: [change.key] });
  }
  return groups;
}

/** The selected entry's changes, each to go to; the one the person is on is filled. */
export function ReviewChanges({ diff, changes, current, model, onGo, since }: { diff: EntryDiff; changes: readonly EntryChange[]; current: string | null; model: FormModel; onGo: (key: string) => void; /** The changes new since the earlier review; null where that isn't asked. */ since: ReadonlySet<string> | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  if (changes.length === 0) return <p className="review-note">{t("review.noFieldChanges")}</p>;
  return (
    <ul className="review-changes" aria-label={t("compare.changes")} data-testid="review-changes">
      {groupsOf(diff, changes, model, i18n).map((group) => (
        <li key={group.id}>
          <button type="button" className="review-change" aria-current={current !== null && group.keys.includes(current) ? "true" : undefined} onClick={() => onGo(group.keys[0]!)} data-testid="review-change">
            <span className="review-change-name">{group.label}</span>
            {since !== null && group.keys.some((k) => since.has(k)) ? <Badge tone="accent">{t("since.mark")}</Badge> : null}
            {group.keys.length > 1 ? <span className="review-change-count">{t("review.changeCount", { count: group.keys.length })}</span> : null}
          </button>
        </li>
      ))}
    </ul>
  );
}

/** The selected entry's own address, and the pages that use it behind one line. */
export function ReviewPages({ title, pages, withoutPage, current, onPage }: { title: string; pages: readonly ReviewPage[] | null; withoutPage: number; current: string | null; onPage: (page: ReviewPage) => void }) {
  const { t } = useI18n();
  const usesId = useId();
  const [choice, setChoice] = useState<{ current: string | null; open: boolean } | null>(null);
  if (pages === null) return <p className="review-note">{t("compare.pages.loading")}</p>;
  if (pages.length === 0) return <p className="review-note">{t(withoutPage > 0 ? "compare.pages.withoutPage" : "compare.pages.none", { count: withoutPage })}</p>;
  const own = pages.find((p) => p.key === "own") ?? null;
  const others = pages.filter((p) => p.key !== "own");
  const open = choice?.current === current ? choice.open : own === null || others.some((p) => p.key === current);
  return (
    <div className="review-pages-list">
      {own ? (
        <button type="button" className="review-page" aria-label={t("compare.pages.own", { path: own.label })} aria-current={own.key === current ? "page" : undefined} onClick={() => onPage(own)} data-testid="compare-page">
          <span className="review-page-path">{own.label}</span>
        </button>
      ) : null}
      {others.length > 0 || withoutPage > 0 ? (
        <Fragment>
          <button type="button" className="review-uses-toggle" aria-expanded={open} aria-controls={usesId} onClick={() => setChoice({ current, open: !open })} data-testid="compare-uses-toggle">
            <Icon name={open ? "chevronDown" : "chevronRight"} />
            {t("compare.pages.uses", { count: others.length })}
          </button>
          <div id={usesId} className="review-uses" hidden={!open}>
            {others.length > 0 ? (
              <ul className="review-uses-list" aria-label={t("compare.pages.usedBy", { title })}>
                {others.map((page) => (
                  <li key={page.key}>
                    <button type="button" className="review-page" aria-current={page.key === current ? "page" : undefined} onClick={() => onPage(page)} data-testid="compare-page">
                      <span className="review-page-title">{page.via ?? t("entry.untitled")}</span>
                      <span className="review-page-path">{page.label}</span>
                    </button>
                  </li>
                ))}
              </ul>
            ) : null}
            {withoutPage > 0 ? (
              <p className="review-note" data-testid="compare-without-page">
                {t("compare.pages.withoutPage", { count: withoutPage })}
              </p>
            ) : null}
          </div>
        </Fragment>
      ) : null}
    </div>
  );
}
