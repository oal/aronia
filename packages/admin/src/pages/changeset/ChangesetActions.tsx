// The dialogs of a changeset's review (docs/spec/13-admin.md#changesets): its title and description, asking for approval,
// scheduling and abandoning, and what the core says of publishing now. Every call is the core's to refuse, and a refusal
// shows as it comes. Scheduling and abandoning go through a dry run first and the real call carries its confirm token when
// the dry run gave one.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useEffect, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { dryRunOutdated } from "../../api.js";
import { useApp, useWorkingIn } from "../../app.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, Notice, TextAreaField, TextInputField } from "../../components/ui.js";
import { lapseOf, type Lapse } from "../../editor/publish/sharedMove.js";
import { useI18n } from "../../i18n/i18n.js";
import { changesetTitle } from "../../model/review.js";
import { PublishProblems } from "./PublishProblems.js";
import { LapseNotice, ScheduleFields, useScheduleTime } from "./ScheduleFields.js";
import { formatInZone } from "./zones.js";

type View = AuthoringResult<"changesets.get">;

/**
 * Whether publishing is sure to be refused for an approval, from the core's own dry run: asked of a changeset that isn't
 * approved as it is. `blocked` is null for any other answer (the publish dialog shows those); `checking` until it is known.
 */
export function usePublishBlocked(view: View, offered: boolean): { blocked: "approvalRequired" | "approvalStale" | null; checking: boolean } {
  const { api } = useApp();
  const asks = offered && view.entries.length > 0 && !view.review.approved;
  const check = useQuery({
    queryKey: ["changeset-publish-check", view.id, view.state, view.contentHash],
    queryFn: async () => {
      try {
        await api.call("changesets.publish", { changeset: view.id, contentHash: view.contentHash }, { dryRun: true });
        return null;
      } catch (err) {
        if (isAroniaError(err) && (err.reason === "approvalRequired" || err.reason === "approvalStale")) return err.reason;
        return null;
      }
    },
    enabled: asks,
    staleTime: 30_000,
    retry: false,
  });
  return { blocked: asks ? (check.data ?? null) : null, checking: asks && check.isPending };
}

export function EditDetailsDialog({ view, isOpen, onClose }: { view: View; isOpen: boolean; onClose: () => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const [title, setTitle] = useState(view.title);
  const [description, setDescription] = useState(view.description ?? "");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    if (!isOpen) return;
    setTitle(view.title);
    setDescription(view.description ?? "");
    setError(null);
    // Read when the dialog opens, not on every refetch while it is open.
  }, [isOpen]);
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(o) => (o ? undefined : onClose())} isDismissable={!busy}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="edit-changeset">
          <form
            onSubmit={(e) => {
              e.preventDefault();
              if (title.trim().length === 0) return;
              setBusy(true);
              setError(null);
              api
                .call("changesets.update", { changeset: view.id, title: title.trim(), description: description.trim(), version: view.version })
                .then(async () => {
                  await refreshAfterChange(client, view.id);
                  onClose();
                })
                .catch((err: unknown) => setError(err))
                .finally(() => setBusy(false));
            }}
          >
            <Heading slot="title" className="dialog-title">
              {t("manage.editTitle")}
            </Heading>
            <div className="dialog-body">
              <TextInputField label={t("working.newName")} value={title} onChange={setTitle} maxLength={200} />
              <TextAreaField label={t("working.newDescription")} value={description} onChange={setDescription} maxLength={2000} />
              {error ? <ProblemNotice error={error} /> : null}
            </div>
            <div className="dialog-actions">
              <Button onPress={onClose}>{t("common.cancel")}</Button>
              <Button variant="primary" type="submit" isDisabled={busy || title.trim().length === 0}>
                {t("manage.save")}
              </Button>
            </div>
          </form>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

export function RequestReviewDialog({ view, isOpen, onClose, onDone }: { view: View; isOpen: boolean; onClose: () => void; onDone?: () => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const [comment, setComment] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    if (isOpen) {
      setComment("");
      setError(null);
    }
  }, [isOpen]);
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(o) => (o ? undefined : onClose())} isDismissable={!busy}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="request-review">
          <form
            onSubmit={(e) => {
              e.preventDefault();
              setBusy(true);
              setError(null);
              api
                .call("changesets.requestReview", { changeset: view.id, version: view.version, ...(comment.trim() ? { comment: comment.trim() } : {}) })
                .then(async () => {
                  await refreshAfterChange(client, view.id);
                  onClose();
                  onDone?.();
                })
                .catch((err: unknown) => setError(err))
                .finally(() => setBusy(false));
            }}
          >
            <Heading slot="title" className="dialog-title">
              {t("manage.reviewTitle", { title: changesetTitle(view, i18n) })}
            </Heading>
            <div className="dialog-body">
              <p>{t("manage.reviewText")}</p>
              <TextAreaField label={t("review.comment")} value={comment} onChange={setComment} maxLength={2000} rows={3} />
              {error ? <PublishProblems error={error} changeset={view.id} /> : null}
            </div>
            <div className="dialog-actions">
              <Button onPress={onClose}>{t("common.cancel")}</Button>
              <Button variant="primary" type="submit" isDisabled={busy} data-testid="request-review-confirm">
                {t("changeset.requestReview")}
              </Button>
            </div>
          </form>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

export function ScheduleDialog({ view, isOpen, onClose, onDone }: { view: View; isOpen: boolean; onClose: () => void; onDone: (when: string) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const when = useScheduleTime();
  const { iso, own } = when;
  const [dry, setDry] = useState<{ at: string; token: string | null; rolesLapse: Lapse | null } | null>(null);
  const [checking, setChecking] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [round, setRound] = useState(0);
  const [rechecked, setRechecked] = useState(false);
  useEffect(() => {
    if (!isOpen) return;
    setRechecked(false);
    when.start(view.publishAt);
    setDry(null);
    setError(null);
  }, [isOpen]);
  // A dry run whenever the time settles: what the core says about publishing then (the time in the past, another
  // scheduled changeset in the way, an approval it needs), and the confirm token for exactly that time.
  useEffect(() => {
    if (!isOpen || iso === null) return;
    let live = true;
    setChecking(true);
    setError(null);
    setDry(null);
    const timer = setTimeout(() => {
      let token: string | null = null;
      api
        .call("changesets.schedule", { changeset: view.id, publishAt: iso, contentHash: view.contentHash }, { dryRun: true, onConfirmToken: (tk) => (token = tk) })
        .then((result) => {
          if (live) setDry({ at: iso, token, rolesLapse: lapseOf(result.warnings ?? []) });
        })
        .catch((err: unknown) => {
          if (live) setError(err);
        })
        .finally(() => {
          if (live) setChecking(false);
        });
    }, 300);
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [isOpen, iso, view.id, view.contentHash, api, round]);
  const schedule = () => {
    if (!dry || dry.at !== iso) return;
    setBusy(true);
    setError(null);
    api
      .call("changesets.schedule", { changeset: view.id, publishAt: dry.at, contentHash: view.contentHash }, dry.token ? { confirmToken: dry.token } : {})
      .then(async () => {
        await refreshAfterChange(client, view.id);
        onClose();
        onDone(formatInZone(dry.at, own, i18n.lang));
      })
      .catch(async (err: unknown) => {
        // Out of date: read the changeset again and check anew (the page's view brings the new content hash).
        if (dryRunOutdated(err)) {
          setRechecked(true);
          await refreshAfterChange(client, view.id);
          setRound((r) => r + 1);
          return;
        }
        setError(err);
      })
      .finally(() => setBusy(false));
  };
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(o) => (o ? undefined : onClose())} isDismissable={!busy}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="schedule-dialog">
          <form
            onSubmit={(e) => {
              e.preventDefault();
              schedule();
            }}
          >
            <Heading slot="title" className="dialog-title">
              {t("schedule.title", { title: changesetTitle(view, i18n) })}
            </Heading>
            <div className="dialog-body">
              <p>{t("schedule.text")}</p>
              <ScheduleFields when={when} />
              {checking ? <Loading label={t("schedule.checking")} /> : null}
              {rechecked && !checking && dry !== null ? (
                <Notice tone="info" role="status" testId="schedule-rechecked">
                  <p>{t("publish.rechecked")}</p>
                </Notice>
              ) : null}
              {dry?.rolesLapse ? <LapseNotice lapse={dry.rolesLapse} /> : null}
              {error ? <PublishProblems error={error} changeset={view.id} /> : null}
            </div>
            <div className="dialog-actions">
              <Button onPress={onClose}>{t("common.cancel")}</Button>
              <Button variant="primary" type="submit" icon="clock" isDisabled={busy || checking || dry === null || dry.at !== iso} data-testid="schedule-confirm">
                {t("schedule.confirm")}
              </Button>
            </div>
          </form>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

export function AbandonDialog({ view, isOpen, onClose }: { view: View; isOpen: boolean; onClose: () => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const navigate = useNavigate();
  const { changeset: workingIn, setChangeset } = useWorkingIn();
  const [dry, setDry] = useState<{ token: string | null } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [round, setRound] = useState(0);
  useEffect(() => {
    if (!isOpen) return;
    let live = true;
    setDry(null);
    setError(null);
    let token: string | null = null;
    api
      .call("changesets.abandon", { changeset: view.id, version: view.version }, { dryRun: true, onConfirmToken: (tk) => (token = tk) })
      .then(() => {
        if (live) setDry({ token });
      })
      .catch((err: unknown) => {
        if (live) setError(err);
      });
    return () => {
      live = false;
    };
  }, [isOpen, view.version, round]);
  const abandon = () => {
    setBusy(true);
    setError(null);
    api
      .call("changesets.abandon", { changeset: view.id, version: view.version }, dry?.token ? { confirmToken: dry.token } : {})
      .then(async () => {
        if (workingIn === view.id) await setChangeset(null);
        await refreshAfterChange(client, view.id);
        onClose();
        void navigate({ to: "/changesets/$id", params: { id: view.id }, search: {} });
      })
      .catch(async (err: unknown) => {
        // Out of date (it changed, or the token expired): read it again and run the dry run anew.
        if (dryRunOutdated(err)) {
          await refreshAfterChange(client, view.id);
          setRound((r) => r + 1);
          return;
        }
        setError(err);
      })
      .finally(() => setBusy(false));
  };
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(o) => (o ? undefined : onClose())} isDismissable={!busy}>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="abandon-dialog">
          <Heading slot="title" className="dialog-title">
            {t("abandon.title", { title: changesetTitle(view, i18n) })}
          </Heading>
          <div className="dialog-body">
            <p>{t("abandon.text", { count: view.entries.length })}</p>
            {dry === null && !error ? <Loading label={t("abandon.checking")} /> : null}
            {error ? <ProblemNotice error={error} /> : null}
          </div>
          <div className="dialog-actions">
            <Button onPress={onClose}>{t("common.cancel")}</Button>
            <Button variant="danger" onPress={abandon} isDisabled={busy || dry === null} data-testid="abandon-confirm">
              {t("abandon.confirm")}
            </Button>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
