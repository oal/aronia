// A changeset under review in the frame's panel (PanelSlot): what it is and whose, what stops it, its entries with their
// changes to go through, and its history. Its foot stays in reach: Reviewed, next entry, and whether the wording of the
// changes shows here. Presentational.
import { Link } from "@tanstack/react-router";
import { useId, type ReactNode, type Ref } from "react";
import { Switch } from "react-aria-components";
import { useAdminClient, type ChangesetRecord } from "../../app.js";
import { ChangesetSites } from "../../components/ChangesetSites.js";
import { Icon } from "../../components/icons.js";
import { ReviewMessage } from "./ReviewMessage.js";
import { Badge, Button, HashDetails, RelativeTime, StateBadge, useKindLabel } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { actorName, authorsText, changesetTitle } from "../../model/review.js";
import type { Comparison } from "../compare/published.js";
import type { TickWording } from "./ReviewEntries.js";
import { browserZone, formatInZone } from "../changeset/zones.js";

export const REVIEW_TITLE_ID = "review-title";

export interface ReviewPanelProps {
  ref?: Ref<HTMLDivElement>;
  view: ChangesetRecord;
  /** What it published, for a published changeset. */
  published: Comparison | null;
  contentHash: string;
  /** Why it can't be published or approved here, in sentences. */
  notes: readonly string[];
  /** The entries read so far, while the changes are still being read. */
  progress: { loaded: number; total: number } | null;
  problems: ReactNode;
  entries: ReactNode;
  /** What changed since the last review, over the entries. */
  since: ReactNode;
  history: ReactNode;
  /** The entries to tick: all but those this person can't read. */
  count: number;
  /** It has no entries at all. */
  empty: boolean;
  ticked: number;
  wording: TickWording;
  /** Null at an entry this person can't read: they can't have reviewed it. */
  onNext: (() => void) | null;
  onAdd: (() => void) | null;
  /** Null where the stage shows the wording already. */
  showsWording: boolean | null;
  onShowWording: (shows: boolean) => void;
}

export function ReviewPanel({ ref, view, published, contentHash, notes, progress, problems, entries, since, history, count, empty, ticked, wording, onNext, onAdd, showsWording, onShowWording }: ReviewPanelProps) {
  const i18n = useI18n();
  const adminClient = useAdminClient();
  const { t } = i18n;
  const kindLabel = useKindLabel();
  const reasonId = useId();
  const looked = wording === "looked";
  const all = count > 0 && ticked === count;
  const by = published?.publishedBy ?? null;
  const at = published?.publishedAt ?? view.publishedAt ?? null;
  return (
    <div className="review-panel" ref={ref} data-testid="review-panel">
      <Link to="/changesets" className="review-back" data-testid="review-back">
        <Icon name="arrowLeft" />
        {t("nav.changesets")}
      </Link>
      <header className="review-head">
        <h2 id={REVIEW_TITLE_ID} tabIndex={-1} className="review-title">
          {changesetTitle(view, i18n)}
        </h2>
        <div className="review-badges">
          <StateBadge state={view.state} testId="state" />
          {view.kind !== "named" ? <span className="chip">{kindLabel(view.kind)}</span> : null}
          <ChangesetSites sites={view.sites} />
          {view.review.approved && view.state !== "approved" ? (
            <Badge tone="success" className="badge-approved">
              <Icon name="check" />
              {t("review.badge.approved")}
            </Badge>
          ) : null}
          {view.review.approvalStale ? (
            <Badge tone="danger" className="badge-stale">
              {t("review.badge.stale")}
            </Badge>
          ) : null}
        </div>
        <p className="review-by">
          {authorsText({ owner: view.owner, authors: view.review.authors ?? null }, i18n, adminClient)}, <RelativeTime value={view.updatedAt} />
        </p>
        {view.description ? <p className="review-description">{view.description}</p> : null}
        <ReviewMessage view={view} />
        {view.state === "scheduled" && view.publishAt ? (
          <p className="review-when" data-testid="publish-at">
            {t("manage.publishesAt", { when: formatInZone(view.publishAt, browserZone(), i18n.lang) })}
          </p>
        ) : null}
        {view.state === "failed" ? <p>{t(view.failure?.reason === "providerSignInRequired" ? "manage.failed.signIn" : "manage.failed")}</p> : null}
        {view.state === "published" && at ? (
          <p className="review-when" data-testid="compare-published">
            {by ? t("compare.published.meta", { when: i18n.dateTime(at), who: actorName(by, i18n) }) : t("compare.published.metaWhen", { when: i18n.dateTime(at) })}
          </p>
        ) : null}
        {notes.map((note) => (
          <p key={note}>{note}</p>
        ))}
      </header>
      {problems}
      <section className="review-section" aria-labelledby="review-entries">
        <div className="review-section-head">
          <h3 id="review-entries" className="review-section-title">
            {t("csEntries.title")}
          </h3>
          {count > 0 ? (
            <p className="review-progress" data-testid="compare-progress">
              {t(looked ? "compare.looked.progress" : "compare.progress", { done: ticked, count })}
            </p>
          ) : null}
        </div>
        {since}
        {progress !== null ? (
          <p className="review-note" role="status" data-testid="diff-progress">
            {t("review.progress", progress)}
          </p>
        ) : null}
        {empty ? <p className="review-note">{t(view.state === "published" ? "compare.published.listEmpty" : "csEntries.empty")}</p> : entries}
        {onAdd ? (
          <Button size="sm" variant="quiet" icon="plus" className="review-add" onPress={onAdd} data-testid="review-add-entry">
            {t("csEntries.add")}
          </Button>
        ) : null}
      </section>
      {history}
      <HashDetails hash={contentHash} testId="content-hash" />
      {count > 0 && (onNext !== null || showsWording !== null) ? (
        <div className="review-foot">
          {onNext !== null ? (
            <Button icon="check" className="review-next" onPress={() => (all ? undefined : onNext())} {...(all ? { "aria-disabled": true as const, "aria-describedby": reasonId } : {})} data-testid="compare-next-reviewed">
              {t(looked ? "compare.next.looked" : "compare.next")}
            </Button>
          ) : null}
          {all && onNext !== null ? (
            <span id={reasonId} className="visually-hidden" data-testid="compare-all-reviewed">
              {t(looked ? "compare.allChecked" : "compare.allReviewed")}
            </span>
          ) : null}
          {showsWording !== null ? (
            <Switch className="review-switch" isSelected={showsWording} onChange={onShowWording} data-testid="review-wording-switch">
              <span className="review-switch-track" aria-hidden="true" />
              {t("review.wording")}
            </Switch>
          ) : null}
        </div>
      ) : null}
    </div>
  );
}
