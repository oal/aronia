// Take an entry out of a scheduled changeset: what will happen, read from the changeset as it is, the three steps as they run
// (takeOut.ts), and where they stopped when one fails, with what the changeset is now. While the changeset is off its schedule
// the dialog closes only by a button that says so, and the browser asks before the tab closes. Holds no rule.
import { useQueryClient } from "@tanstack/react-query";
import { useBlocker } from "@tanstack/react-router";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { changesetTitle } from "../../model/review.js";
import { summaryOf } from "./ChangesetEntries.js";
import { PublishProblems, useFormModel } from "./PublishProblems.js";
import { LapseNotice } from "./ScheduleFields.js";
import { holds, isOffSchedule, TakeOut, type Checked, type Named, type Outcome, type TakeOutStep } from "./takeOut.js";
import { browserZone, formatInZone } from "./zones.js";

type View = AuthoringResult<"changesets.get">;
type Ready = Extract<Checked, { kind: "ready" }>;
type Stopped = Extract<Outcome, { kind: "stopped" }>;

type Stage =
  | { kind: "checking" }
  /** The check itself failed. */
  | { kind: "unread"; error: unknown }
  | Extract<Checked, { kind: "blocked" }>
  | Ready
  | { kind: "running"; ready: Ready; step: TakeOutStep; removing: boolean }
  | { kind: "stopped"; ready: Ready; at: Stopped };

const STEPS: readonly TakeOutStep[] = ["unschedule", "remove", "schedule"];

export interface TakeOutDialogProps {
  view: View;
  /** The entry to take out; null: closed. */
  entry: Named | null;
  onClose: () => void;
  /** `contentHash`: the changeset's, with the entry out of it. */
  onDone: (words: string, contentHash: string) => void;
  /** Closed with the changeset off its schedule. */
  onLeft: () => void;
  /** Goes on to asking for approval, or to choosing another time, with the changeset off its schedule. */
  onNext: (dialog: "requestReview" | "schedule") => void;
  mayRequestReview: boolean;
}

export function TakeOutDialog(props: TakeOutDialogProps) {
  // Its state is one entry's: another one starts anew.
  return props.entry === null ? null : <OpenTakeOut key={props.entry.id} {...props} entry={props.entry} />;
}

function OpenTakeOut({ view, entry, onClose, onDone, onLeft, onNext, mayRequestReview }: TakeOutDialogProps & { entry: Named }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const model = useFormModel();
  const [stage, setStage] = useState<Stage>({ kind: "checking" });
  const [work] = useState(() => new TakeOut(api, view.id, entry.id));
  const live = useRef(true);
  const names = (list: readonly Named[]) => i18n.list(list.map((n) => n.title ?? t("entry.untitled")));
  const name = entry.title ?? t("entry.untitled");
  const title = changesetTitle(view, i18n);
  const inZone = (at: string) => formatInZone(at, browserZone(), i18n.lang);

  const check = () => {
    setStage({ kind: "checking" });
    work.check().then(
      async (checked) => {
        if (!live.current) return;
        setStage(checked);
        // The page showed something older.
        if (checked.kind === "blocked" && checked.view.version !== view.version) await refreshAfterChange(client, view.id);
      },
      (error: unknown) => {
        if (live.current) setStage({ kind: "unread", error });
      },
    );
  };
  useEffect(() => {
    live.current = true;
    check();
    return () => {
      live.current = false;
    };
  }, []);

  const run = async (ready: Ready, options: { removing?: boolean; despiteLease?: boolean; despiteLapse?: boolean } = {}) => {
    const removing = options.removing ?? true;
    setStage({ kind: "running", ready, step: "unschedule", removing });
    const outcome = await work.run({ ...options, onStep: (step) => setStage({ kind: "running", ready, step, removing }) });
    if (outcome.kind === "done") setStage({ kind: "checking" });
    else setStage({ kind: "stopped", ready, at: outcome });
    await refreshAfterChange(client, view.id);
    if (outcome.kind !== "done" || !live.current) return;
    onDone(holds(outcome.view, entry.id) ? t("takeOut.scheduledAgain", { when: inZone(ready.at) }) : t("takeOut.done", { title: name, when: inZone(ready.at) }), outcome.view.contentHash);
    onClose();
  };

  // Off its schedule, or it couldn't be read, so it may be.
  const loose = stage.kind === "stopped" && (stage.at.view === null || isOffSchedule(stage.at.view));
  const holding = stage.kind === "running" || loose;
  useBlocker({ shouldBlockFn: ({ current, next }) => current.pathname !== next.pathname, enableBeforeUnload: () => holding, disabled: !holding });

  const close = () => {
    onClose();
    if (loose) onLeft();
  };
  const next = (dialog: "requestReview" | "schedule") => {
    onClose();
    onNext(dialog);
  };

  let body: ReactNode;
  let actions: ReactNode = <Button onPress={close}>{t("common.close")}</Button>;
  if (stage.kind === "checking") {
    body = <Loading label={t("content.action.checking")} />;
    actions = <Button onPress={close}>{t("common.cancel")}</Button>;
  } else if (stage.kind === "unread") {
    body = <ProblemNotice error={stage.error} />;
    actions = (
      <>
        <Button onPress={close}>{t("common.cancel")}</Button>
        <Button variant="primary" onPress={check}>
          {t("common.retry")}
        </Button>
      </>
    );
  } else if (stage.kind === "blocked") {
    body = (
      <>
        <Notice tone="warning" role="alert" testId="take-out-blocked">
          <p>
            {stage.why === "state"
              ? t("takeOut.blocked.state")
              : stage.why === "gone"
                ? t("takeOut.blocked.gone")
                : stage.why === "only"
                  ? t("takeOut.blocked.only")
                  : stage.why === "due"
                    ? t("takeOut.blocked.due", { when: inZone(stage.view.publishAt ?? "") })
                    : stage.why === "referenced"
                      ? t("takeOut.blocked.referenced", { names: names(stage.entries) })
                      : stage.why === "children"
                        ? t("takeOut.blocked.children", { names: names(stage.entries) })
                        : t("takeOut.blocked.refused")}
          </p>
        </Notice>
        {stage.why === "refused" ? <PublishProblems error={stage.error} changeset={view.id} /> : null}
        <p>{t("takeOut.nothingChanged")}</p>
      </>
    );
  } else {
    const ready = stage.kind === "ready" ? stage : stage.ready;
    const words: Record<TakeOutStep, string> = {
      unschedule: t("takeOut.step.unschedule"),
      remove: ready.entry.created ? t("takeOut.step.removeCreated", { title: name }) : t("takeOut.step.remove", { title: name, changes: summaryOf(ready.entry, model, builtInLabel(t), i18n) }),
      schedule: t("takeOut.step.schedule", { when: inZone(ready.at) }),
    };
    if (stage.kind === "stopped") {
      body = <WhereItStopped at={stage.at} entry={entry.id} name={name} changeset={view.id} />;
      actions = <WaysOn at={stage.at} entry={entry.id} loose={loose} dueAt={ready.at} mayRequestReview={mayRequestReview} onClose={close} onNext={next} onRun={(options) => void run(ready, options)} />;
    } else {
      const running = stage.kind === "running" ? stage : null;
      body = (
        <>
          <ol className="take-out-steps" data-testid="take-out-steps">
            {STEPS.filter((step) => running?.removing !== false || step !== "remove").map((step) => (
              <li key={step} {...(running?.step === step ? { "aria-current": "step" as const } : {})}>
                {words[step]}
              </li>
            ))}
          </ol>
          {running === null ? (
            <>
              <Notice tone="warning" testId="take-out-approval">
                <p>{t(ready.view.review.approved ? "takeOut.approvalGoes" : "takeOut.approval")}</p>
              </Notice>
              {ready.usedBy.length > 0 ? <p data-testid="take-out-used">{t("takeOut.usedBy", { names: names(ready.usedBy), title: name })}</p> : null}
              <p>{t("takeOut.noUndo")}</p>
            </>
          ) : (
            <Loading label={t(`takeOut.running.${running.step}`)} />
          )}
        </>
      );
      actions = (
        <>
          <Button onPress={close} isDisabled={running !== null}>
            {t("common.cancel")}
          </Button>
          <Button variant="danger" onPress={() => void run(ready)} isDisabled={running !== null} data-testid="take-out-confirm">
            {t("takeOut.action")}
          </Button>
        </>
      );
    }
  }
  return (
    <ModalOverlay className="modal-overlay" isOpen isDismissable={!holding} isKeyboardDismissDisabled={holding} onOpenChange={(open) => (open || holding ? undefined : close())}>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="take-out-dialog">
          <Heading slot="title" className="dialog-title">
            {loose ? t("takeOut.looseTitle", { title }) : t("takeOut.title", { title: name })}
          </Heading>
          <div className="dialog-body">{body}</div>
          <div className="dialog-actions">{actions}</div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** What the changeset is now, and why the step stopped. */
function WhereItStopped({ at, entry, name, changeset }: { at: Stopped; entry: string; name: string; changeset: string }) {
  const { t } = useI18n();
  const now = at.view === null ? t("takeOut.now.unknown") : !isOffSchedule(at.view) ? (at.view.state === "scheduled" ? t("takeOut.now.scheduled") : t("takeOut.now.other")) : holds(at.view, entry) ? t("takeOut.now.in", { title: name }) : t("takeOut.now.out", { title: name });
  return (
    <>
      <Notice tone="warning" role="alert" testId="take-out-stopped" title={t(`takeOut.stopped.${at.step}`)}>
        <p>{now}</p>
      </Notice>
      {at.why === "error" ? <PublishProblems error={at.error} changeset={changeset} /> : null}
      {at.why === "changed" ? <p>{t("takeOut.changed")}</p> : null}
      {at.why === "leased" ? (
        <>
          <p>{t("takeOut.leased", { title: name })}</p>
          <ul>
            {at.messages.map((message) => (
              <li key={message}>{message}</li>
            ))}
          </ul>
        </>
      ) : null}
      {at.why === "lapse" ? <LapseNotice lapse={at.lapse} /> : null}
    </>
  );
}

/** What can be done from where it stopped. The first is what brings it back on a schedule, or to who can. */
function WaysOn({ at, entry, loose, dueAt, mayRequestReview, onClose, onNext, onRun }: { at: Stopped; entry: string; loose: boolean; dueAt: string; mayRequestReview: boolean; onClose: () => void; onNext: (dialog: "requestReview" | "schedule") => void; onRun: (options: { removing?: boolean; despiteLease?: boolean; despiteLapse?: boolean }) => void }) {
  const { t } = useI18n();
  const away = (
    <Button onPress={onClose} data-testid="take-out-leave">
      {t(loose ? "takeOut.leave" : "common.close")}
    </Button>
  );
  if (at.view !== null && !loose) return away;
  const reason = at.why === "error" && isAroniaError(at.error) ? at.error.reason : null;
  const still = at.view !== null && holds(at.view, entry);
  // Without the entry's removal nothing in it changed, so it can be scheduled as it was.
  const back = still && at.why !== "changed" ? (
    <Button onPress={() => onRun({ removing: false })} data-testid="take-out-back">
      {t("takeOut.scheduleWithIt")}
    </Button>
  ) : null;
  let on: ReactNode;
  if (at.why === "changed") on = null;
  else if (Date.parse(dueAt) <= Date.now()) {
    on = (
      <Button variant="primary" icon="clock" onPress={() => onNext("schedule")} data-testid="take-out-time">
        {t("takeOut.pickTime")}
      </Button>
    );
  } else if (reason === "approvalRequired" || reason === "approvalStale") {
    on = mayRequestReview ? (
      <Button variant="primary" icon="review" onPress={() => onNext("requestReview")} data-testid="take-out-ask">
        {t("changeset.requestReview")}
      </Button>
    ) : null;
  } else {
    on = (
      <Button variant="primary" onPress={() => onRun({ despiteLease: at.why === "leased", despiteLapse: at.why === "lapse" })} data-testid="take-out-go-on">
        {t(at.step === "schedule" ? "takeOut.scheduleAgain" : "takeOut.goOn")}
      </Button>
    );
  }
  return (
    <>
      {away}
      {Date.parse(dueAt) > Date.now() ? back : null}
      {on}
    </>
  );
}
