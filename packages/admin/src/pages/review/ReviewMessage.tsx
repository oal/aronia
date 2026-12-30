// What goes with a request for approval, or with a changeset that was sent back: who, when and their words. In the panel's head,
// and on a phone over the page, where the panel is a press away, with the way to answer. Presentational.
import type { ReactNode } from "react";
import { useAdminClient, type ChangesetRecord } from "../../app.js";
import { RelativeTime } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { actorWithClient, returnedOf } from "../../model/review.js";

export function ReviewMessage({ view, children }: { view: Pick<ChangesetRecord, "state" | "review">; children?: ReactNode }) {
  const i18n = useI18n();
  const adminClient = useAdminClient();
  const returned = returnedOf(view);
  const said = returned ?? (view.state === "in_review" ? view.review.requested : null);
  if (!said) return null;
  return (
    <div className="review-message" data-testid="review-message">
      <p className="review-message-by">{i18n.rich(returned ? "approval.returned" : "approval.askedBy", { who: actorWithClient(said.by, i18n, adminClient), when: <RelativeTime value={said.at} /> })}</p>
      {said.comment ? (
        <blockquote className="review-message-words" tabIndex={0} aria-label={i18n.t("review.message")}>
          {said.comment}
        </blockquote>
      ) : null}
      {children}
    </div>
  );
}
