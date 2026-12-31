// Take an entry out of a scheduled changeset: where its edits go (EditsGo.tsx), what will happen, read from the changeset as it is, the three steps as they run
// (takeOut.ts), and where they stopped when one fails: what the changeset is now, as it was just read, and nothing about it while it
// can't be read. While it is off its schedule, or may be, the dialog closes only by a button that says so or a link in what it says,
// and the browser asks before the tab closes. Holds no rule.
import { useQueryClient } from "@tanstack/react-query";
import { useBlocker } from "@tanstack/react-router";
import { useEffect, useRef, useState, type MouseEvent, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useApp, type Access } from "../../app.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { mayPass } from "../../editor/publish/sharedMove.js";
import { changesetTitle } from "../../model/review.js";
import { entryName } from "../review/entries.js";
import { EditsGoChoice, NotAsItIsNotice, WiderReadersText, type EditsGo, type WiderReaders } from "./EditsGo.js";
import { labelOf, summaryOf } from "./ChangesetEntries.js";
import { PublishProblems, useFormModel } from "./PublishProblems.js";
import { LapseNotice } from "./ScheduleFields.js";
import { holds, isOffSchedule, TakeOut, type Checked, type Named, type Outcome, type TakeOutStep } from "./takeOut.js";
import { browserZone, formatInZone } from "./zones.js";
import { WhoEdits } from "../../editor/WhoEdits.js";

type View = AuthoringResult<"changesets.get">;
type Ready = Extract<Checked, { kind: "ready" }>;
type Stopped = Extract<Outcome, { kind: "stopped" }>;
type Unknown = Extract<Outcome, { kind: "unknown" }>;

type Stage =
  | { kind: "checking" }
  /** The check itself failed. */
  | { kind: "unread"; error: unknown }
  | Extract<Checked, { kind: "blocked" }>
  | Ready
  | { kind: "running"; ready: Ready; step: TakeOutStep | null; removing: boolean }
  | { kind: "stopped"; ready: Ready; at: Stopped }
  | { kind: "unknown"; ready: Ready; at: Unknown };

const STEPS: readonly TakeOutStep[] = ["unschedule", "remove", "schedule"];

export interface TakeOutDialogProps {
  view: View;
  /** The entry to take out; null: closed. */
  entry: Named | null;
  onClose: () => void;
  /** `contentHash`: the changeset's, with the entry out of it. */
  onDone: (words: string, contentHash: string) => void;
  /** Closed with the changeset off its schedule (as it was read), or after a step with nothing known of it (null). */
  onLeft: (view: View | null) => void;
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
  const access = useAccess();
  const client = useQueryClient();
  const model = useFormModel();
  const [stage, setStage] = useState<Stage>({ kind: "checking" });
  const [edits, setEdits] = useState<EditsGo | null>("keep");
  const [work] = useState(() => new TakeOut(api, view.id, entry.id));
  const live = useRef(true);
  const names = (list: readonly Named[]) => i18n.list(list.map((n) => entryName(n, model, t)));
  const name = entry.title ?? t("entry.untitled");
  const title = changesetTitle(view, i18n);
  const inZone = (at: string) => formatInZone(at, browserZone(), i18n.lang);

  const check = () => {
    setStage({ kind: "checking" });
    work.check().then(
      async (checked) => {
        if (!live.current) return;
        setStage(checked);
        if (checked.kind === "ready" && checked.needs.length + checked.undecided.length > 0) setEdits(null);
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

  const labels = (ready: Ready, fields: readonly string[]) => fields.map((key) => labelOf(model, ready.entry.type, key, builtInLabel(t)));
  const settle = async (ready: Ready, outcome: Outcome) => {
    if (outcome.kind === "done") setStage({ kind: "checking" });
    else if (outcome.kind === "unknown") setStage({ kind: "unknown", ready, at: outcome });
    else setStage({ kind: "stopped", ready, at: outcome });
    await refreshAfterChange(client, view.id);
    if (outcome.kind !== "done" || !live.current) return;
    const when = inZone(ready.at);
    const both = edits === "keep" ? labels(ready, outcome.notAsItIs.fields) : [];
    onDone(
      holds(outcome.view, entry.id)
        ? t("takeOut.scheduledAgain", { when })
        : [t(edits === "keep" ? "takeOut.kept" : "takeOut.done", { title: name, when }), ...(both.length > 0 ? [t("editsGo.both", { fields: i18n.list(both) })] : [])].join(" "),
      outcome.view.contentHash,
    );
    onClose();
  };
  const run = async (ready: Ready, options: { removing?: boolean; despiteLease?: boolean; despiteLapse?: boolean; shownReaders?: WiderReaders | null } = {}) => {
    const removing = options.removing ?? true;
    setStage({ kind: "running", ready, step: null, removing });
    await settle(ready, await work.run({ ...options, edits: edits ?? "keep", onStep: (step) => setStage({ kind: "running", ready, step, removing }) }));
  };
  const readAgain = async (ready: Ready) => {
    setStage({ kind: "running", ready, step: null, removing: true });
    await settle(ready, await work.look());
  };

  const loose = stage.kind === "stopped" && isOffSchedule(stage.at.view);
  const holding = stage.kind === "running" || loose || (stage.kind === "unknown" && stage.at.sent);
  // A link in what the dialog says (to the field that stops it) leads on. Back doesn't: it would leave without a word.
  const followed = useRef<string | null>(null);
  useBlocker({
    shouldBlockFn: ({ current, next }) => current.pathname !== next.pathname && !(followed.current?.endsWith(next.pathname) ?? false),
    enableBeforeUnload: () => holding,
    disabled: !holding,
  });
  const onLink = (event: MouseEvent) => {
    const link = event.target instanceof Element ? event.target.closest<HTMLAnchorElement>("a[href]") : null;
    if (link !== null) followed.current = event.ctrlKey || event.metaKey || event.shiftKey || link.target === "_blank" ? null : new URL(link.href, window.location.href).pathname;
  };

  const close = () => {
    onClose();
    if (stage.kind === "stopped" && loose) onLeft(stage.at.view);
    else if (stage.kind === "unknown" && stage.at.sent) onLeft(null);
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
                    : stage.why === "children"
                      ? t("takeOut.blocked.children", { names: names(stage.entries) })
                      : t("takeOut.blocked.refused")}
          </p>
        </Notice>
        {stage.why === "refused" ? <PublishProblems error={stage.error} changeset={view.id} /> : null}
        <p>{t("takeOut.nothingChanged")}</p>
      </>
    );
  } else if (stage.kind === "unknown") {
    body = (
      <>
        <Notice tone="warning" role="alert" testId="take-out-unknown" title={t("takeOut.unknown.title")}>
          <p>{t(stage.at.sent ? "takeOut.unknown.sent" : "takeOut.unknown.text")}</p>
        </Notice>
        <ProblemNotice error={stage.at.error} />
      </>
    );
    actions = (
      <>
        <Button onPress={close} data-testid="take-out-leave">
          {t("common.close")}
        </Button>
        <Button variant="primary" onPress={() => void readAgain(stage.ready)} data-testid="take-out-read">
          {t("takeOut.readAgain")}
        </Button>
      </>
    );
  } else {
    const ready = stage.kind === "ready" ? stage : stage.ready;
    const changes = summaryOf(ready.entry, model, builtInLabel(t), i18n);
    const words: Record<TakeOutStep, string> = {
      unschedule: t("takeOut.step.unschedule"),
      remove: edits !== "discard" ? t("takeOut.step.keep", { title: name, changes }) : ready.entry.created ? t("takeOut.step.removeCreated", { title: name }) : t("takeOut.step.remove", { title: name, changes }),
      schedule: t("takeOut.step.schedule", { when: inZone(ready.at) }),
    };
    if (stage.kind === "stopped") {
      body = <WhereItStopped model={model} at={stage.at} entry={entry.id} kept={edits !== "discard"} name={name} changeset={view.id} inZone={inZone} />;
      actions = <WaysOn at={stage.at} entry={entry.id} loose={loose} dueAt={ready.at} mayRequestReview={mayRequestReview} onClose={close} onNext={next} onRun={(options) => void run(ready, options)} />;
    } else {
      const running = stage.kind === "running" ? stage : null;
      const asksAgain = needsApproval(access.data, ready);
      body = (
        <>
          {running === null ? (
            <EditsGoChoice
              entry={ready.entry}
              label={t("editsGo.labelNamed", { changes })}
              value={edits}
              onChange={setEdits}
              keepStopped={ready.needs.length > 0 ? t("takeOut.blocked.needs", { names: names(ready.needs) }) : ready.undecided.length > 0 ? t("takeOut.blocked.marker", { fields: i18n.list(labels(ready, ready.undecided)) }) : null}
              discardStopped={ready.entry.created && ready.usedBy.length > 0 ? t("takeOut.blocked.referenced", { names: names(ready.usedBy) }) : null}
            />
          ) : null}
          {running === null && edits === "keep" ? <NotAsItIsNotice leftOut={ready.notAsItIs.leftOut} fields={labels(ready, ready.notAsItIs.fields)} /> : null}
          {running === null ? (
            <>
              {asksAgain ? null : <p className="take-out-rest" data-testid="take-out-rest">{t("takeOut.rest", { when: inZone(ready.at) })}</p>}
              <Notice tone="warning" testId="take-out-approval">
                <p>{t(asksAgain ? "takeOut.approvalNeeded" : ready.view.review.approved ? "takeOut.approvalGoes" : "takeOut.approval")}</p>
              </Notice>
              {ready.usedBy.length > 0 ? <p data-testid="take-out-used">{t("takeOut.usedBy", { names: names(ready.usedBy), title: name })}</p> : null}
            </>
          ) : (
            <>
              <ol className="take-out-steps" data-testid="take-out-steps">
                {STEPS.filter((step) => running?.removing !== false || step !== "remove").map((step) => (
                  <li key={step} {...(running?.step === step ? { "aria-current": "step" as const } : {})}>
                    {words[step]}
                  </li>
                ))}
              </ol>
              <Loading label={t(running.step === null ? "content.action.checking" : `takeOut.running.${running.step}`)} />
            </>
          )}
        </>
      );
      actions = (
        <>
          <Button onPress={close} isDisabled={running !== null}>
            {t("common.cancel")}
          </Button>
          <Button variant={edits === "discard" ? "danger" : "primary"} onPress={() => void run(ready)} isDisabled={running !== null || edits === null} data-testid="take-out-confirm">
            {t(edits === "discard" ? "takeOut.discard" : "takeOut.action")}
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
          <div className="dialog-body" onClickCapture={onLink}>
            {body}
          </div>
          <div className="dialog-actions">{actions}</div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** Whether scheduling the rest is refused until it is approved, as far as the core's answers (access.mine) tell. The hint only: the step decides. */
function needsApproval(access: Access | undefined, { view, entry }: Ready): boolean {
  if (access === undefined) return false;
  if (access.publishApproval !== null) return true;
  const sites = access.sites.filter((s) => (view.sites ?? []).includes(s.site));
  return view.entries.some((e) => {
    if (e.id === entry.id) return false;
    const rows = sites.flatMap((s) => s.types).filter((type) => type.type === e.type);
    return rows.length > 0 && rows.every((row) => row.publishApproval !== null);
  });
}

/** What the changeset is now, and why nothing more was done. */
function WhereItStopped({ model, at, entry, kept, name, changeset, inZone }: { model: ReturnType<typeof useFormModel>; at: Stopped; entry: string; kept: boolean; name: string; changeset: string; inZone: (at: string) => string }) {
  const { t } = useI18n();
  const still = holds(at.view, entry);
  const when = at.view.state === "scheduled" ? at.view.publishAt : null;
  const [title, text] = isOffSchedule(at.view)
    ? ([still ? "takeOut.now.inTitle" : "takeOut.now.outTitle", still ? "takeOut.now.in" : "takeOut.now.out"] as const)
    : when !== null
      ? (["takeOut.now.scheduledTitle", still ? "takeOut.now.scheduledIn" : "takeOut.now.scheduledOut"] as const)
      : (["takeOut.now.otherTitle", "takeOut.now.other"] as const);
  return (
    <>
      <Notice tone="warning" role="alert" testId="take-out-stopped" title={t(title)}>
        <p>{t(text, { title: name, when: when === null ? "" : inZone(when) })}</p>
      </Notice>
      {at.why === "error" ? <PublishProblems error={at.error} changeset={changeset} /> : null}
      {at.why === "changed" ? <p>{t(isOffSchedule(at.view) ? "takeOut.changed" : "takeOut.changedScheduled")}</p> : null}
      {at.why === "leased" ? (
        <>
          <WhoEdits entries={[{ id: entry, title: name }]} layers={kept ? [null, changeset] : [changeset]} />
          <p>{t(kept ? "takeOut.leasedKept" : "takeOut.leased")}</p>
        </>
      ) : null}
      {at.why === "widens" ? <WiderReadersText readers={at.readers} model={model} /> : null}
      {at.why === "lapse" ? <LapseNotice lapse={at.lapse} /> : null}
    </>
  );
}

/** What can be done from where it stopped. The first is what brings it back on a schedule, or to who can. */
function WaysOn({ at, entry, loose, dueAt, mayRequestReview, onClose, onNext, onRun }: { at: Stopped; entry: string; loose: boolean; dueAt: string; mayRequestReview: boolean; onClose: () => void; onNext: (dialog: "requestReview" | "schedule") => void; onRun: (options: { removing?: boolean; despiteLease?: boolean; despiteLapse?: boolean; shownReaders?: WiderReaders | null }) => void }) {
  const { t } = useI18n();
  const away = (
    <Button onPress={onClose} data-testid="take-out-leave">
      {t(loose ? "takeOut.leave" : "common.close")}
    </Button>
  );
  if (at.why === "changed" || (!loose && at.view.state !== "scheduled")) return away;
  const reason = at.why === "error" && isAroniaError(at.error) ? at.error.reason : null;
  const still = holds(at.view, entry);
  // Without the entry's removal nothing in it changed, so it can be scheduled as it was.
  const back = still && loose ? (
    <Button onPress={() => onRun({ removing: false })} data-testid="take-out-back">
      {t("takeOut.scheduleWithIt")}
    </Button>
  ) : null;
  let on: ReactNode;
  if (!loose) {
    // Nothing happened yet: a refusal would be the same again.
    on =
      at.why === "error" && !mayPass(at.error) ? null : (
        <Button variant="primary" onPress={() => onRun({})} data-testid="take-out-go-on">
          {t("common.retry")}
        </Button>
      );
  } else if (Date.parse(dueAt) <= Date.now()) {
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
      <Button variant="primary" onPress={() => onRun({ despiteLease: at.why === "leased" || (at.why === "widens" && at.despiteLease), despiteLapse: at.why === "lapse", shownReaders: at.why === "widens" ? at.readers : null })} data-testid="take-out-go-on">
        {t(still ? "takeOut.goOn" : "takeOut.scheduleAgain")}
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
