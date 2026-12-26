// A changeset's management on its page (docs/spec/13-admin.md#changesets): work in it, edit its title and description,
// request review, schedule and unschedule, publish, abandon. What is offered follows the state and access.mine
// (changesetOffers); every call is the core's to refuse, and a refusal shows as it comes. Scheduling and abandoning go
// through a dry run first and the real call carries its confirm token when the dry run gave one.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useEffect, useId, useMemo, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { dryRunOutdated } from "../../api.js";
import { mayRun, useAccess, useApp, useWorkingIn } from "../../app.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, Notice, TextAreaField, TextInputField } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { changesetOffers, changesetTitle } from "../../model/review.js";
import { PublishChangesetDialog } from "./PublishChangeset.js";
import { PublishProblems } from "./PublishProblems.js";
import { browserZone, formatInZone, timeZones, wallClockInputs, zonedInstant, zoneLabel } from "./zones.js";

type View = AuthoringResult<"changesets.get">;

type Open = "edit" | "review" | "schedule" | "publish" | "abandon" | null;

/** The page's management panel: what can be done with the changeset now. */
export function ChangesetManage({ view }: { view: View }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const client = useQueryClient();
  const { changeset: workingIn, setChangeset } = useWorkingIn();
  const [open, setOpen] = useState<Open>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [done, setDone] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const offers = changesetOffers(view.state, (op) => mayRun(access.data, op), view.mayRename);
  const working = workingIn === view.id;
  const zone = browserZone();
  const blocked = usePublishBlocked(view, offers.publish);
  const blockedId = useId();

  const unschedule = () => {
    setBusy(true);
    setProblem(null);
    setDone(null);
    api
      .call("changesets.unschedule", { changeset: view.id, version: view.version })
      .then(async () => {
        setDone(t("manage.unscheduled"));
        await refreshAfterChange(client, view.id);
      })
      .catch((err: unknown) => setProblem(err))
      .finally(() => setBusy(false));
  };

  const nothing = !offers.workIn && !offers.edit && !offers.requestReview && !offers.schedule && !offers.unschedule && !offers.publish && !offers.abandon;
  return (
    <section className="card manage-card" aria-labelledby="manage" data-testid="manage">
      <h2 id="manage" className="section-title">
        {t("manage.title")}
      </h2>
      {view.state === "scheduled" && view.publishAt ? (
        <p className="manage-when" data-testid="publish-at">
          {t("manage.publishesAt", { when: formatInZone(view.publishAt, zone, i18n.lang) })}
        </p>
      ) : null}
      {view.state === "failed" ? <p className="section-text">{t(view.failure?.reason === "providerSignInRequired" ? "manage.failed.signIn" : "manage.failed")}</p> : null}
      {view.state === "published" && view.publishedAt ? <p className="section-text">{t("manage.publishedAt", { when: i18n.dateTime(view.publishedAt) })}</p> : null}
      {nothing ? <p className="muted">{t("manage.nothing")}</p> : null}
      {done ? (
        <Notice tone="success" role="status">
          <p>{done}</p>
        </Notice>
      ) : null}
      {problem ? <PublishProblems error={problem} changeset={view.id} /> : null}
      <div className="manage-actions">
        {offers.publish ? (
          <Button
            variant="primary"
            icon="check"
            onPress={() => setOpen("publish")}
            isDisabled={blocked !== null}
            {...(blocked !== null ? { "aria-describedby": blockedId } : {})}
            data-testid="manage-publish"
          >
            {t("manage.publish")}
          </Button>
        ) : null}
        {offers.requestReview ? (
          <Button onPress={() => setOpen("review")} data-testid="manage-request-review">
            {t("changeset.requestReview")}
          </Button>
        ) : null}
        {offers.schedule ? (
          <Button icon="clock" onPress={() => setOpen("schedule")} data-testid="manage-schedule">
            {t("manage.schedule")}
          </Button>
        ) : null}
        {offers.unschedule ? (
          <Button onPress={unschedule} isDisabled={busy} data-testid="manage-unschedule">
            {t("manage.unschedule")}
          </Button>
        ) : null}
        {offers.workIn && !working ? (
          <Button icon="pencil" onPress={() => void setChangeset(view.id)} data-testid="manage-work-in">
            {t("manage.workIn")}
          </Button>
        ) : null}
      </div>
      {blocked !== null ? (
        <p id={blockedId} className="muted manage-blocked" data-testid="manage-publish-blocked" data-reason={blocked}>
          {blocked === "approvalStale" ? t("manage.publishBlocked.stale") : t("manage.publishBlocked.approval")}
        </p>
      ) : null}
      {offers.workIn && working ? <p className="muted manage-working">{t("manage.workingIn")}</p> : null}
      {offers.edit || offers.abandon ? (
        <div className="manage-more">
          {offers.edit ? (
            <Button variant="quiet" icon="pencil" onPress={() => setOpen("edit")} data-testid="manage-edit">
              {t("manage.edit")}
            </Button>
          ) : null}
          {offers.abandon ? (
            <Button variant="quiet" className="manage-abandon" icon="trash" onPress={() => setOpen("abandon")} data-testid="manage-abandon">
              {t("manage.abandon")}
            </Button>
          ) : null}
        </div>
      ) : null}
      <PublishChangesetDialog changeset={view.id} isOpen={open === "publish"} onOpenChange={(o) => setOpen(o ? "publish" : null)} onPublished={() => setDone(t("manage.published"))} />
      <EditDetailsDialog view={view} isOpen={open === "edit"} onClose={() => setOpen(null)} />
      <RequestReviewDialog view={view} isOpen={open === "review"} onClose={() => setOpen(null)} onDone={() => setDone(t("manage.reviewRequested"))} />
      <ScheduleDialog view={view} isOpen={open === "schedule"} onClose={() => setOpen(null)} onDone={(when) => setDone(t("manage.scheduled", { when }))} />
      <AbandonDialog view={view} isOpen={open === "abandon"} onClose={() => setOpen(null)} />
    </section>
  );
}

/**
 * Why publishing is sure to be refused now, from the core's own dry run: asked only of a changeset in review that isn't
 * approved as it is (an approval it needs, or one an edit dropped). Null otherwise, and for any other answer (the
 * publish dialog shows those).
 */
function usePublishBlocked(view: View, offered: boolean): "approvalRequired" | "approvalStale" | null {
  const { api } = useApp();
  const asks = offered && view.state === "in_review" && !view.review.approved;
  const check = useQuery({
    queryKey: ["changeset-publish-check", view.id, view.contentHash],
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
  return asks ? (check.data ?? null) : null;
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

/** A default time for a new schedule: the next whole hour after an hour from now. */
function defaultInstant(now: number): number {
  const hour = 3_600_000;
  return Math.ceil((now + hour) / hour) * hour;
}

export function ScheduleDialog({ view, isOpen, onClose, onDone }: { view: View; isOpen: boolean; onClose: () => void; onDone: (when: string) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const own = useMemo(() => browserZone(), []);
  const zones = useMemo(() => timeZones(own), [own]);
  const [zone, setZone] = useState(own);
  const [date, setDate] = useState("");
  const [time, setTime] = useState("");
  const [dry, setDry] = useState<{ at: string; token: string | null; rolesLapse: "signIn" | "removed" | null } | null>(null);
  const [checking, setChecking] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [round, setRound] = useState(0);
  const [rechecked, setRechecked] = useState(false);
  const ids = { date: useId(), time: useId(), zone: useId() };
  useEffect(() => {
    if (!isOpen) return;
    setRechecked(false);
    const start = view.publishAt ? Date.parse(view.publishAt) : defaultInstant(Date.now());
    const inputs = wallClockInputs(start, own);
    setZone(own);
    setDate(inputs.date);
    setTime(inputs.time);
    setDry(null);
    setError(null);
  }, [isOpen]);
  const instant = zonedInstant(date, time, zone);
  const iso = instant ? instant.toISOString() : null;
  // Each zone by its place and its offset on the chosen day (the IANA name stays the value), sorted by place.
  const at = instant ? instant.getTime() : Date.now();
  const day = Math.floor(at / 86_400_000);
  const zoneOptions = useMemo(
    () => zones.map((z) => ({ id: z, label: zoneLabel(z, i18n.lang, day * 86_400_000 + 43_200_000) })).sort((a, b) => a.label.localeCompare(b.label, i18n.lang)),
    [zones, i18n.lang, day],
  );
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
              <div className="schedule-fields">
                <div className="field">
                  <label className="field-label" htmlFor={ids.date}>
                    {t("schedule.date")}
                  </label>
                  <input id={ids.date} className="input" type="date" value={date} onChange={(e) => setDate(e.target.value)} required data-testid="schedule-date" />
                </div>
                <div className="field">
                  <label className="field-label" htmlFor={ids.time}>
                    {t("schedule.time")}
                  </label>
                  <input id={ids.time} className="input" type="time" value={time} onChange={(e) => setTime(e.target.value)} required data-testid="schedule-time" />
                </div>
                <div className="field schedule-zone">
                  <label className="field-label" htmlFor={ids.zone}>
                    {t("schedule.zone")}
                  </label>
                  <select id={ids.zone} className="input native-select" value={zone} onChange={(e) => setZone(e.target.value)} data-testid="schedule-zone">
                    {zoneOptions.map((z) => (
                      <option key={z.id} value={z.id}>
                        {z.id === own ? t("schedule.zoneOwn", { zone: z.label }) : z.label}
                      </option>
                    ))}
                  </select>
                </div>
              </div>
              {instant ? (
                <dl className="schedule-when" data-testid="schedule-when">
                  <dt>{t("schedule.inZone", { zone: zoneLabel(zone, i18n.lang, at) })}</dt>
                  <dd>{formatInZone(instant, zone, i18n.lang)}</dd>
                  {zone !== own ? (
                    <>
                      <dt>{t("schedule.inYours", { zone: zoneLabel(own, i18n.lang, at) })}</dt>
                      <dd data-testid="schedule-when-own">{formatInZone(instant, own, i18n.lang)}</dd>
                    </>
                  ) : null}
                </dl>
              ) : (
                <p className="muted">{t("schedule.pick")}</p>
              )}
              {checking ? <Loading label={t("schedule.checking")} /> : null}
              {rechecked && !checking && dry !== null ? (
                <Notice tone="info" role="status" testId="schedule-rechecked">
                  <p>{t("publish.rechecked")}</p>
                </Notice>
              ) : null}
              {dry?.rolesLapse ? (
                <Notice tone="warning" role="status" testId="schedule-roles-lapse">
                  <p>{t(dry.rolesLapse === "removed" ? "schedule.rolesRemoved" : "schedule.rolesLapse")}</p>
                </Notice>
              ) : null}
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

/** Whether a schedule's warnings say that the person's right to publish won't count when it is due, and whether signing in helps. */
function lapseOf(warnings: readonly { readonly code: string }[]): "signIn" | "removed" | null {
  if (warnings.some((w) => w.code === "providerRemoved")) return "removed";
  return warnings.some((w) => w.code === "providerRolesLapse") ? "signIn" : null;
}
