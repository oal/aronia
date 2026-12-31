// What a person can do with the changeset under review: one main action in the bar with at most one beside it, the rest in the
// "…" menu, and the dialogs they open. Which one leads is `reviewMain`'s; every call is the core's to refuse, and Approve
// sends the content hash the person opened (changeset/decision.ts). Holds no rule.
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useEffect, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { describeProblem, type ProblemView } from "../../api.js";
import { mayRun, useAccess, useApp, useHasPreview, useWorkingIn, type ChangesetRecord } from "../../app.js";
import { approversText } from "../../components/Approvers.js";
import { BarMenu, type BarMenuItem, type BarMenuPage } from "../../components/BarMenu.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, Notice, TextAreaField } from "../../components/ui.js";
import { changesetPreviewPage } from "../../editor/preview/changesetPage.js";
import { previewSearch } from "../../editor/preview/address.js";
import { useI18n } from "../../i18n/i18n.js";
import { changesetTitle, type ChangesetOffers, type ReviewMain, type ReviewStep } from "../../model/review.js";
import { AbandonDialog, EditDetailsDialog, RequestReviewDialog, ScheduleDialog } from "../changeset/ChangesetActions.js";
import { AddEntryDialog, RemoveEntryDialog, type Held } from "../changeset/ChangesetEntries.js";
import { isOffSchedule } from "../changeset/takeOut.js";
import { TakeOutDialog } from "../changeset/TakeOutDialog.js";
import type { useChangesetDecision } from "../changeset/decision.js";
import { PublishChangesetDialog } from "../changeset/PublishChangeset.js";
import { browserZone, formatInZone, formatShortInZone } from "../changeset/zones.js";

export type Decision = ReturnType<typeof useChangesetDecision>;

/** The dialog open over the review. */
export type ReviewDialog = "publish" | "schedule" | "requestReview" | "approve" | "reject" | "addEntry" | "edit" | "abandon" | null;

export interface ReviewActionsProps {
  view: ChangesetRecord;
  lead: ReviewMain;
  offers: ChangesetOffers;
  canApprove: boolean;
  canReject: boolean;
  decision: Decision;
  /** Approve and Send back wait while the changes are read or a decision is on its way. */
  busy: boolean;
  /** The entries Preview looks for a first page among, or null where there is no preview of this changeset. */
  previewable: readonly string[] | null;
  /** The names of the entries this person hasn't ticked. */
  unticked: readonly string[];
  /** Those without a tick that this person read in their earlier review, as they were then; null where they did none. */
  unchanged: Unchanged | null;
  dialog: ReviewDialog;
  onDialog: (dialog: ReviewDialog) => void;
  removing: Held | null;
  onRemoving: (entry: Held | null) => void;
  /** The entry to take out of the scheduled changeset. */
  takingOut: Held | null;
  onTakingOut: (entry: Held | null) => void;
  /** Goes to what stops it, in the panel. */
  onFix: () => void;
  /** Opens the selected entry in the editor; null for none. */
  onEdit: (() => void) | null;
  /** The second action has no room of its own: it is in the menu. */
  narrow: boolean;
  /** On a phone: how the pages are shown, in the menu. */
  pages: readonly BarMenuPage[];
}

interface Item extends BarMenuItem {
  testId: string;
  act: () => void;
}

export function ReviewActions({ view, lead, offers, canApprove, canReject, decision, busy, previewable, unticked, unchanged, dialog, onDialog, removing, onRemoving, takingOut, onTakingOut, onFix, onEdit, narrow, pages }: ReviewActionsProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const client = useQueryClient();
  const navigate = useNavigate();
  const hasPreview = useHasPreview();
  const { changeset: workingIn, setChangeset } = useWorkingIn();
  const { setDone, setProblem } = decision;
  const said = (words: string, about?: string) => {
    setProblem(null);
    setDone(words, about);
  };
  const close = () => onDialog(null);
  // What the review says after "Take out" was left with the changeset off its schedule, as long as that is so: until someone
  // schedules or publishes it. Where the changeset couldn't be read, until it is.
  const [left, setLeft] = useState<{ says: ProblemView; version: number | null; at: number } | null>(null);
  const { dataUpdatedAt } = useQuery({ queryKey: ["changeset", view.id, "get"], queryFn: () => api.call("changesets.get", { changeset: view.id }), enabled: false });
  const leave = (now: ChangesetRecord | null) => {
    const says: ProblemView = { title: t(now === null ? "takeOut.unknownLeft.title" : "takeOut.left.title"), message: t(now === null ? "takeOut.unknownLeft.text" : "takeOut.left.text"), hint: null, reason: null, code: "", stepUp: null, pages: [] };
    setDone(null);
    setProblem(says);
    setLeft({ says, version: now?.version ?? null, at: dataUpdatedAt });
  };
  useEffect(() => {
    if (left === null) return;
    const off = isOffSchedule(view);
    if (left.version === null ? dataUpdatedAt <= left.at : off || view.version <= left.version) return;
    if (decision.problem !== left.says) setLeft(null);
    else if (off) leave(view);
    else {
      setLeft(null);
      setProblem(null);
    }
  }, [left, view, dataUpdatedAt]);

  const unschedule = useMutation({
    mutationFn: () => api.call("changesets.unschedule", { changeset: view.id, version: view.version }),
    onSuccess: async () => {
      said(t("manage.unscheduled"));
      await refreshAfterChange(client, view.id);
    },
    onError: (error) => {
      setDone(null);
      setProblem(describeProblem(error, i18n));
    },
  });

  // The changeset's first page on the stage.
  const preview = useMutation({
    mutationFn: async () => {
      const page = await changesetPreviewPage(api, view.id, [...(previewable ?? [])], hasPreview);
      if (page === "nothing") throw new Error(t("review.preview.nothing"));
      if (page === "noSite") throw new Error(t("review.preview.noSite"));
      return page;
    },
    onSuccess: (page) => void navigate({ to: "/preview", search: previewSearch({ site: page.site, changeset: view.id, path: page.path, locale: page.locale }) }),
    onError: (error) => setProblem(describeProblem(error, i18n)),
  });

  const steps: Record<ReviewStep, Item> = {
    publish: { id: "publish", testId: "manage-publish", label: t("manage.publish"), icon: "upload", act: () => onDialog("publish") },
    schedule: { id: "schedule", testId: "manage-schedule", label: t("manage.schedule"), icon: "clock", act: () => onDialog("schedule") },
    unschedule: { id: "unschedule", testId: "manage-unschedule", label: t("manage.unschedule"), icon: "clock", disabled: unschedule.isPending, act: () => unschedule.mutate() },
    requestReview: { id: "requestReview", testId: "manage-request-review", label: t("changeset.requestReview"), icon: "review", act: () => onDialog("requestReview") },
    approve: { id: "approve", testId: "compare-approve", label: t("compare.approveToggle"), icon: "check", disabled: busy, act: () => onDialog("approve") },
    reject: { id: "reject", testId: "compare-reject", label: t("review.rejectToggle"), icon: "arrowLeft", disabled: busy, act: () => {
      decision.reject.reset();
      onDialog("reject");
    } },
    addEntry: { id: "addEntry", testId: "add-entry", label: t("csEntries.add"), icon: "plus", act: () => onDialog("addEntry") },
    fix: { id: "fix", testId: "review-fix", label: t("review.fix"), icon: "alert", act: onFix },
  };
  const beside = narrow ? null : lead.beside;
  const shown = new Set<ReviewStep | null>([lead.main, beside]);
  const offered: Record<ReviewStep, boolean> = { publish: offers.publish, schedule: offers.schedule, unschedule: offers.unschedule, requestReview: offers.requestReview, approve: canApprove, reject: canReject, addEntry: offers.addEntry, fix: false };
  const first: Item[] = (["approve", "reject", "publish", "schedule", "unschedule", "requestReview", "addEntry"] as const).filter((step) => offered[step] && !shown.has(step)).map((step) => steps[step]);
  if (onEdit) first.push({ id: "editEntry", testId: "review-edit-page", label: t("review.edit"), icon: "pencil", act: onEdit });
  if (previewable) first.push({ id: "preview", testId: "changeset-preview", label: preview.isPending ? t("review.preview.opening") : t("review.preview.open"), icon: "preview", disabled: preview.isPending, act: () => preview.mutate() });
  if (offers.workIn && workingIn !== view.id) first.push({ id: "workIn", testId: "manage-work-in", label: t("manage.workIn"), icon: "changesets", act: () => void setChangeset(view.id) });
  if (offers.edit) first.push({ id: "edit", testId: "manage-edit", label: t("manage.edit"), icon: "settings", act: () => onDialog("edit") });
  const last: Item[] = offers.abandon ? [{ id: "abandon", testId: "manage-abandon", label: t("manage.abandon"), icon: "trash", danger: true, apart: true, act: () => onDialog("abandon") }] : [];
  const all = [...first, ...last];
  const main = lead.main === null ? null : steps[lead.main];
  const second = beside === null ? null : steps[beside];
  const at = view.state === "scheduled" ? view.publishAt : null;
  const when = at ? t("changesets.publishesAt", { when: formatInZone(at, browserZone(), i18n.lang) }) : null;
  // Who it waits for is said where Approve would be; the panel has the whole of it.
  const approvers = lead.says === "review.bar.waiting" ? (view.review.approvers ?? null) : null;
  const waitsFor = approvers === null || approvers.you ? null : approvers.count === 0 ? t("approvers.waitsForNobody") : approversText(approvers, i18n);
  return (
    <>
      <BarMenu testId="review-more" items={all} pages={pages} onAction={(id) => all.find((item) => item.id === id)?.act()} />
      {lead.says ? (
        <span className="review-says" data-testid="review-says">
          {when !== null && at ? (
            <>
              <span className="bar-long">{when}</span>
              <span className="bar-short" aria-hidden="true">
                {t("changesets.publishesAt", { when: formatShortInZone(at, browserZone(), i18n.lang) })}
              </span>
            </>
          ) : (
            (waitsFor ?? t(lead.says))
          )}
        </span>
      ) : null}
      {second ? (
        <Button className="review-second" onPress={second.act} isDisabled={second.disabled ?? false} data-testid={second.testId}>
          {second.label}
        </Button>
      ) : null}
      {main ? (
        <Button variant="primary" {...(lead.main === "fix" ? { className: "bar-fix" } : {})} icon={main.icon} onPress={main.act} isDisabled={main.disabled ?? false} data-testid={main.testId}>
          {main.label}
        </Button>
      ) : null}
      <DecisionDialog kind={dialog === "approve" || dialog === "reject" ? dialog : null} title={changesetTitle(view, i18n)} decision={decision} busy={busy} unticked={unticked} unchanged={unchanged} onClose={close} />
      <PublishChangesetDialog changeset={view.id} isOpen={dialog === "publish"} onOpenChange={(open) => onDialog(open ? "publish" : null)} onPublished={(result) => {
        decision.setLive(result.entries.flatMap((e) => e.routes.map((r) => ({ entry: e.entry, ...r }))));
        said(t("manage.published"), result.changeset.contentHash);
      }} />
      <EditDetailsDialog view={view} isOpen={dialog === "edit"} onClose={close} />
      <RequestReviewDialog view={view} isOpen={dialog === "requestReview"} onClose={close} onDone={() => said(t("manage.reviewRequested"))} />
      <ScheduleDialog view={view} isOpen={dialog === "schedule"} onClose={close} onDone={(at) => said(t("manage.scheduled", { when: at }))} />
      <AbandonDialog view={view} isOpen={dialog === "abandon"} onClose={close} />
      <AddEntryDialog view={view} isOpen={dialog === "addEntry"} onClose={close} />
      <RemoveEntryDialog view={view} entry={removing} onClose={() => onRemoving(null)} onRemoveInstead={onRemoving} />
      <TakeOutDialog
        view={view}
        entry={takingOut}
        onClose={() => onTakingOut(null)}
        onDone={said}
        onLeft={leave}
        onNext={onDialog}
        mayRequestReview={mayRun(access.data, "changesets.requestReview")}
      />
    </>
  );
}

/** How many entries without a tick the Approve dialog names of each kind. */
const NAMED = 5;

/** The entries without a tick that are as they were when this person last decided, and what they decided. */
export interface Unchanged {
  kind: string;
  names: readonly string[];
}

function Unticked({ names, lead, testId }: { names: readonly string[]; lead: string; testId: string }) {
  const { t } = useI18n();
  if (names.length === 0) return null;
  return (
    <div className="review-unticked" data-testid={testId}>
      <p>{lead}</p>
      <ul>
        {names.slice(0, NAMED).map((name, i) => (
          <li key={i}>{name}</li>
        ))}
        {names.length > NAMED ? <li>{t("review.untickedMore", { count: names.length - NAMED })}</li> : null}
      </ul>
    </div>
  );
}

/** Approve, with a comment if the person likes, or Send back with one that says what needs to change. */
export function DecisionDialog({ kind, title, decision, busy, unticked, unchanged = null, onClose }: { kind: "approve" | "reject" | null; title: string; decision: Decision; busy: boolean; unticked: readonly string[]; unchanged?: Unchanged | null; onClose: () => void }) {
  const { t } = useI18n();
  const form = (submit: () => void, heading: string, body: ReactNode, confirm: ReactNode) => (
    <form
      className="dialog-form"
      onSubmit={(e) => {
        e.preventDefault();
        submit();
      }}
    >
      <Heading slot="title" className="dialog-title">
        {heading}
      </Heading>
      <div className="dialog-body">{body}</div>
      <div className="dialog-actions">
        <Button onPress={onClose}>{t("common.cancel")}</Button>
        {confirm}
      </div>
    </form>
  );
  return (
    <ModalOverlay className="modal-overlay" isOpen={kind !== null} isDismissable onOpenChange={(open) => (open ? undefined : onClose())}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid={`compare-${kind ?? "none"}-dialog`}>
          {kind === "approve"
            ? form(
                () => {
                  decision.approveReviewed();
                  onClose();
                },
                t("compare.approveTitle", { title }),
                <>
                  {decision.changedSince ? (
                    <Notice tone="warning" role="alert" title={t("review.changedSince.title")}>
                      <p>{t("review.changedSince.text")}</p>
                      <p>{t("review.changedSince.off")}</p>
                      <div className="buttons">
                        <Button size="sm" onPress={onClose} data-testid="approve-look">
                          {t("review.changedSince.look")}
                        </Button>
                        <Button size="sm" onPress={decision.confirmReviewed} data-testid="approve-reviewed">
                          {t("review.changedSince.confirm")}
                        </Button>
                      </div>
                    </Notice>
                  ) : decision.reviewedHash === null ? (
                    <Loading label={t("review.approveReading")} />
                  ) : (
                    <p>{t("compare.approveText")}</p>
                  )}
                  <Unticked names={unticked} lead={t("review.unticked", { count: unticked.length })} testId="approve-unticked" />
                  {unchanged ? <Unticked names={unchanged.names} lead={t(unchanged.kind === "approved" ? "review.unchanged.approved" : "review.unchanged.rejected", { count: unchanged.names.length })} testId="approve-unchanged" /> : null}
                  <TextAreaField label={t("review.comment")} value={decision.comment} onChange={decision.setComment} maxLength={2000} rows={3} />
                </>,
                <Button type="submit" variant="primary" icon="check" isDisabled={busy || decision.changedSince || decision.reviewedHash === null} data-testid="compare-approve-submit">
                  {decision.approve.isPending ? t("review.approving") : t("review.approve")}
                </Button>,
              )
            : kind === "reject"
              ? form(
                  () => decision.reject.mutate(undefined, { onSuccess: onClose }),
                  t("compare.rejectTitle", { title }),
                  <>
                    <TextAreaField autoFocus label={t("review.rejectComment")} value={decision.rejectComment} onChange={decision.setRejectComment} isRequired maxLength={2000} rows={3} />
                    {decision.reject.error ? <ProblemNotice error={decision.reject.error} /> : null}
                  </>,
                  <Button type="submit" variant="danger" isDisabled={busy || decision.rejectComment.trim().length === 0} data-testid="compare-reject-submit">
                    {decision.reject.isPending ? t("review.rejecting") : t("review.reject")}
                  </Button>,
                )
              : null}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
