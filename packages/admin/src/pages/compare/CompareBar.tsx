// The compare route's top bar (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): back to the changeset, its title
// and badges, and Approve… and Reject… for a changeset in review, each a dialog over the comparison with the changeset
// page's flow (a comment; the content hash the person opened; step-up on the way). The core decides every call; the bar
// offers only what `access.mine` allows. Holds no rule.
import { Link } from "@tanstack/react-router";
import { useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { Badge, Button, Notice, TextAreaField } from "../../components/ui.js";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import type { useChangesetDecision } from "../changeset/decision.js";

export type Decision = ReturnType<typeof useChangesetDecision>;

export interface CompareBarProps {
  id: string;
  title: string;
  /** The state's badge and the others the changeset page shows (kind, approved, stale). */
  badges: ReactNode;
  decision: Decision;
  canApprove: boolean;
  canReject: boolean;
  /** Approve waits while the diff is read or a decision is under way. */
  busy: boolean;
  /** A line in place of the decision (a published changeset's when and by whom, M24-B2). */
  meta?: string | null;
}

export function CompareBar({ id, title, badges, decision, canApprove, canReject, busy, meta = null }: CompareBarProps) {
  const { t } = useI18n();
  const [dialog, setDialog] = useState<"approve" | "reject" | null>(null);
  const close = () => setDialog(null);
  return (
    <header className="compare-bar" data-testid="compare-bar">
      <Link to="/changesets/$id" params={{ id }} search={{}} activeOptions={{ exact: true }} className="compare-back" data-testid="compare-back">
        <Icon name="arrowLeft" />
        <span className="compare-back-text">{t("compare.back")}</span>
      </Link>
      <div className="compare-heading">
        <h1 id="compare-title" className="compare-title">{title}</h1>
        <div className="compare-badges">
          {badges}
          <span className="compare-kind">{t("compare.short")}</span>
        </div>
      </div>
      <div className="compare-decide">
        {meta ? (
          <p className="compare-meta" data-testid="compare-published">
            {meta}
          </p>
        ) : null}
        {canReject ? (
          <Button onPress={() => setDialog("reject")} isDisabled={busy} data-testid="compare-reject">
            {t("review.rejectToggle")}
          </Button>
        ) : null}
        {canApprove ? (
          <Button variant="primary" icon="check" onPress={() => setDialog("approve")} isDisabled={busy} data-testid="compare-approve">
            {t("compare.approveToggle")}
          </Button>
        ) : null}
      </div>
      <ModalOverlay className="modal-overlay" isOpen={dialog !== null} isDismissable onOpenChange={(open) => (open ? undefined : close())}>
        <Modal className="modal">
          <Dialog className="dialog" data-testid={`compare-${dialog ?? "none"}-dialog`}>
            {dialog === "approve" ? (
              <form
                onSubmit={(e) => {
                  e.preventDefault();
                  decision.approveReviewed();
                  close();
                }}
              >
                <Heading slot="title" className="dialog-title">
                  {t("compare.approveTitle", { title })}
                </Heading>
                <div className="dialog-body">
                  {decision.changedSince ? (
                    <Notice tone="warning" role="alert" title={t("review.changedSince.title")}>
                      <p>{t("review.changedSince.text")}</p>
                      <div className="buttons">
                        <Button onPress={decision.confirmReviewed}>{t("review.changedSince.confirm")}</Button>
                      </div>
                    </Notice>
                  ) : (
                    <p>{t("compare.approveText")}</p>
                  )}
                  <TextAreaField label={t("review.comment")} value={decision.comment} onChange={decision.setComment} maxLength={2000} rows={3} />
                </div>
                <div className="dialog-actions">
                  <Button onPress={close}>{t("common.cancel")}</Button>
                  <Button type="submit" variant="primary" icon="check" isDisabled={busy || decision.changedSince || decision.reviewedHash === null} data-testid="compare-approve-submit">
                    {decision.approve.isPending ? t("review.approving") : t("review.approve")}
                  </Button>
                </div>
              </form>
            ) : dialog === "reject" ? (
              <form
                onSubmit={(e) => {
                  e.preventDefault();
                  decision.reject.mutate(undefined, { onSuccess: close });
                }}
              >
                <Heading slot="title" className="dialog-title">
                  {t("compare.rejectTitle", { title })}
                </Heading>
                <div className="dialog-body">
                  <TextAreaField label={t("review.rejectComment")} value={decision.rejectComment} onChange={decision.setRejectComment} isRequired maxLength={2000} rows={3} />
                </div>
                <div className="dialog-actions">
                  <Button onPress={close}>{t("common.cancel")}</Button>
                  <Button type="submit" variant="danger" isDisabled={busy || decision.rejectComment.trim().length === 0} data-testid="compare-reject-submit">
                    {decision.reject.isPending ? t("review.rejecting") : t("review.reject")}
                  </Button>
                </div>
              </form>
            ) : null}
          </Dialog>
        </Modal>
      </ModalOverlay>
    </header>
  );
}

/** The badges the changeset page shows beside its title: approved in another state, approval gone stale. */
export function ReviewBadges({ approved, stale }: { approved: boolean; stale: boolean }) {
  const { t } = useI18n();
  return (
    <>
      {approved ? (
        <Badge tone="success" className="badge-approved">
          <Icon name="check" />
          {t("review.badge.approved")}
        </Badge>
      ) : null}
      {stale ? (
        <Badge tone="danger" className="badge-stale">
          {t("review.badge.stale")}
        </Badge>
      ) : null}
    </>
  );
}
