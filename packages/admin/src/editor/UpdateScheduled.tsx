// Takes the draft's newer changes into the request that is scheduled (changesets.updateScheduled, docs/spec/13-admin.md#where-edits-go):
// what goes in, what it replaces, the languages it leaves out unless they are ticked, and what happens where somebody has to approve
// it again. All of it is the dry run's answer. What somebody else is still writing is said before it is taken in. Holds no rule.
import { useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useRef, useState, type MouseEvent, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../app.js";
import { captureDryRun, confirmed, dryRunOutdated } from "../confirmation.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { refreshAfterChange } from "../components/refresh.js";
import { Button, CheckboxField, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, type FormModel, type TypeDef } from "../model/form.js";
import { PublishProblems } from "../pages/changeset/PublishProblems.js";
import { changesetTitle } from "../model/review.js";
import { LapseNotice } from "../pages/changeset/ScheduleFields.js";
import { topField } from "../model/diff.js";
import { formatHere } from "../pages/changeset/zones.js";
import type { Released } from "./PublishEntry.js";
import { lapseOf } from "./publish/sharedMove.js";
import type { SentWork } from "./WaitingForApproval.js";
import { WhoEdits } from "./WhoEdits.js";

type Update = AuthoringResult<"changesets.updateScheduled">;

/** A part's name in the operation: a language, or what all of them share. */
const partOf = (locale: string | null) => locale ?? "invariant";
const takenIn = (update: Update) => update.taken ?? [];

type Stage =
  | { kind: "checking" }
  | { kind: "unsaved" }
  | { kind: "refused"; error: unknown }
  /** It isn't scheduled any more: it went live meanwhile, or something else happened to it. */
  | { kind: "over"; isLive: boolean }
  /** `left`: the parts with newer changes that aren't taken in unless they are asked for. */
  | { kind: "ready"; update: Update; token: string | null; left: readonly string[]; asked: readonly string[] | null };

/** Other work of the entry's that is on its way, which may change the same fields. */
export type OtherWork = Pick<SentWork, "id" | "state" | "changeset" | "layer" | "drafts">;

export function UpdateScheduledDialog({
  request,
  entry,
  title,
  locales,
  type,
  model,
  others = [],
  saved,
  onClose,
  onUpdated,
  onFollow,
}: {
  request: { id: string; title: string };
  entry: string;
  title: string;
  /** The entry's languages; none where it has none. */
  locales: readonly string[];
  type: TypeDef;
  model: FormModel;
  /** The entry's other requests: one that goes live first and changes the same field stops this one. */
  others?: readonly OtherWork[];
  /** Writes what the open form holds, and whether all of it is saved. */
  saved: () => Promise<boolean>;
  onClose: () => void;
  /** It is taken in: scheduled again, or waiting for approval. */
  onUpdated: (released: Released) => void | Promise<void>;
  /** A link in the dialog was followed, which closed it: where to. */
  onFollow?: (to: URL) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const [stage, setStage] = useState<Stage>({ kind: "checking" });
  const [also, setAlso] = useState<ReadonlySet<string>>(new Set());
  const [busy, setBusy] = useState(false);
  const [changed, setChanged] = useState(false);
  /** What others hold is shown, and the next press takes it in. */
  const [asksLeased, setAsksLeased] = useState(false);
  const run = useRef(0);
  const inputFor = (asked: readonly string[] | null) => ({ changeset: request.id, entries: [entry], ...(asked ? { locales: [...asked] } : {}) });
  const look = (asked: readonly string[] | null) => captureDryRun((options) => api.call("changesets.updateScheduled", inputFor(asked), options));

  /** What a refusal comes to: that the request is no longer scheduled is said as what became of it. */
  const refusal = async (error: unknown): Promise<Stage> => {
    if (!isAroniaError(error) || error.reason !== "changesetNotOpen") return { kind: "refused", error };
    const now = await api.call("changesets.get", { changeset: request.id }).catch(() => null);
    void refreshAfterChange(client, request.id);
    return { kind: "over", isLive: now?.state === "published" };
  };

  const check = async (wanted: ReadonlySet<string>) => {
    const mine = ++run.current;
    const say = (next: Stage) => (mine === run.current ? setStage(next) : undefined);
    setAsksLeased(false);
    try {
      if (!(await saved())) return say({ kind: "unsaved" });
      const own = await look(null);
      let left: string[] = [];
      if ((own.result.warnings ?? []).some((w) => w.code === "localeLeftOut")) {
        // Which ones isn't said in the answer but for its English text: asking for all of them tells.
        const all = await look(["invariant", ...locales]);
        const has = new Set(takenIn(own.result).map((p) => partOf(p.locale)));
        left = takenIn(all.result).map((p) => partOf(p.locale)).filter((p) => !has.has(p));
      }
      const more = left.filter((p) => wanted.has(p));
      if (more.length === 0) return say({ kind: "ready", update: own.result, token: own.token, left, asked: null });
      const asked = [...takenIn(own.result).map((p) => partOf(p.locale)), ...more];
      const both = await look(asked);
      say({ kind: "ready", update: both.result, token: both.token, left, asked });
    } catch (error) {
      say(await refusal(error));
    }
  };
  useEffect(() => {
    void check(also);
    return () => {
      run.current++;
    };
  }, []);
  const tick = (part: string, on: boolean) => {
    const next = new Set(on ? [...also, part] : [...also].filter((p) => p !== part));
    setAlso(next);
    void check(next);
  };

  const update = async () => {
    if (stage.kind !== "ready" || busy) return;
    if (leased.length > 0 && !asksLeased) return setAsksLeased(true);
    setBusy(true);
    setChanged(false);
    try {
      const { changeset, publishAt } = await api.call("changesets.updateScheduled", inputFor(stage.asked), confirmed(stage.token));
      const made = { id: changeset.id, title: request.title };
      onClose();
      await onUpdated(changeset.state === "scheduled" ? { kind: "scheduled", entries: [entry], changeset: made, when: formatHere(publishAt, i18n.lang) } : { kind: "asked", entries: [entry], changeset: made });
      await refreshAfterChange(client, changeset.id);
    } catch (error) {
      if (dryRunOutdated(error)) {
        setChanged(true);
        await check(also);
      } else setStage(await refusal(error));
    } finally {
      setBusy(false);
    }
  };

  const nameOf = (part: string | null) => (part === null || part === "invariant" ? t("review.part.invariant") : i18n.languageName(part));
  const labels = (keys: readonly string[]) =>
    i18n.list(
      keys.map((key) => {
        const def = type.fields.find((f) => f.key === key);
        return def ? fieldLabel(model, { type: type.key }, def, builtInLabel(t)) : key;
      }),
    );
  const ready = stage.kind === "ready" ? stage : null;
  const nothing = ready !== null && !ready.update.updated;
  const replaced = ready === null ? [] : takenIn(ready.update).filter((p) => p.replaced.length > 0);
  const lapse = lapseOf(ready?.update.warnings ?? []);
  const several = locales.length > 1;
  const when = ready === null ? "" : formatHere(ready.update.publishAt, i18n.lang);
  const leased = (ready?.update.warnings ?? []).filter((w) => w.code === "leasedBy");
  const over = stage.kind === "over";

  const requestLink = (id: string, name: string): ReactNode => (
    <Link to="/changesets/$id" params={{ id }} search={{}} className="text-link">
      {name}
    </Link>
  );
  /** Two texts for one field, where the person can do something about it: in another request, in the draft, or in the request itself. */
  const clash = (error: unknown): ReactNode => {
    if (!isAroniaError(error) || error.reason !== "fieldConflict") return null;
    const at = error.fieldErrors.filter((e) => e.pointer.startsWith("/fields/"));
    const keys = [...new Set(at.map((e) => topField(e.pointer.slice("/fields/".length))))];
    const isOwn = at.every((e) => e.entry === undefined || e.entry === entry);
    const mine = Date.parse(others.find((w) => w.id === request.id)?.changeset?.publishAt ?? "");
    // The soonest that goes live before this one and changes one of those fields.
    const first = !isOwn
      ? undefined
      : others
          .filter((w) => w.id !== request.id && w.state === "scheduled" && !(Date.parse(w.changeset?.publishAt ?? "") > mine))
          .find((w) => at.some((e) => w.drafts.some((d) => d.locale === (e.locale ?? null) && d.fields.includes(topField(e.pointer.slice("/fields/".length))))));
    return (
      <Notice tone="warning" role="alert" title={t("update.clash.title")} testId="update-clash">
        <p>
          {first !== undefined
            ? i18n.rich("update.clash.request", { request: requestLink(first.id, changesetTitle(first.changeset ?? first.layer, i18n)), fields: labels(keys) })
            : i18n.rich("update.clash.here", { request: requestLink(request.id, request.title) })}
        </p>
      </Notice>
    );
  };

  // As in the publish dialog: a link followed goes under the dialog, which would hide where it leads.
  const onLink = (event: MouseEvent) => {
    const link = event.target instanceof Element ? event.target.closest("a") : null;
    if (link === null || busy || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    onClose();
    onFollow?.(new URL(link.href));
  };
  return (
    <ModalOverlay className="modal-overlay" isOpen onOpenChange={(open) => (open || busy ? undefined : onClose())} isDismissable={!busy} isKeyboardDismissDisabled={busy}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="update-scheduled-dialog">
          <div className="publish-dialog" onClick={onLink}>
            <Heading slot="title" className="dialog-title">
              {t("update.title")}
            </Heading>
            <div className="dialog-body">
              {changed ? (
                <Notice tone="warning" role="alert" testId="update-changed">
                  <p>{t("update.changed")}</p>
                </Notice>
              ) : null}
              {stage.kind === "checking" ? <Loading label={t("content.action.checking")} /> : null}
              {stage.kind === "unsaved" ? (
                <Notice tone="warning" role="alert">
                  <p>{t("publish.unsaved")}</p>
                </Notice>
              ) : null}
              {over ? (
                <Notice tone="warning" role="alert" testId="update-over">
                  <p>{stage.isLive ? t("update.live") : i18n.rich("update.notScheduled", { request: requestLink(request.id, request.title) })}</p>
                </Notice>
              ) : null}
              {stage.kind === "refused" ? (clash(stage.error) ?? (isAroniaError(stage.error) ? <PublishProblems error={stage.error} changeset={null} entry={entry} /> : <ProblemNotice error={stage.error} />)) : null}
              {ready === null ? null : asksLeased ? (
                <Notice tone="warning" role="alert" testId="update-leased" title={t("publish.request.leasedTitle")}>
                  <WhoEdits entries={[{ id: entry, title }]} layers={[null, request.id]} />
                  <p>{t("update.leased.text")}</p>
                </Notice>
              ) : (
                <>
                  {nothing ? (
                    <p data-testid="update-nothing">{t("update.nothing")}</p>
                  ) : (
                    <>
                      <p>{ready.update.approvalRequired ? t("update.text.ask", { title }) : t("update.text", { title, when })}</p>
                      <dl className="publish-facts" data-testid="update-taken">
                        {takenIn(ready.update).map((p) => (
                          <div key={partOf(p.locale)} className="update-part">
                            <dt>{several ? nameOf(p.locale) : t("publish.entry.fields")}</dt>
                            <dd>{labels(p.fields)}</dd>
                          </div>
                        ))}
                      </dl>
                      {replaced.length > 0 ? <p data-testid="update-replaced">{t("update.replaces", { fields: labels([...new Set(replaced.flatMap((p) => p.replaced))]) })}</p> : null}
                    </>
                  )}
                  {ready.left.length > 0 ? (
                    <fieldset className="end-languages" data-testid="update-left">
                      <legend className="field-label">{t("update.left")}</legend>
                      <div>
                        {ready.left.map((part) => (
                          <CheckboxField key={part} isSelected={also.has(part)} onChange={(on) => tick(part, on)} isDisabled={busy}>
                            {nameOf(part)}
                          </CheckboxField>
                        ))}
                      </div>
                    </fieldset>
                  ) : null}
                  {ready.update.approvalRequired ? (
                    <Notice tone="warning" testId="update-approval">
                      <p>{t("update.approval", { when })}</p>
                    </Notice>
                  ) : null}
                  {lapse !== null ? <LapseNotice lapse={lapse} /> : null}
                </>
              )}
            </div>
            <div className="dialog-actions">
              {asksLeased ? (
                <Button onPress={() => setAsksLeased(false)} isDisabled={busy}>
                  {t("common.back")}
                </Button>
              ) : (
                <Button onPress={onClose} isDisabled={busy}>
                  {t(nothing || over ? "common.close" : "common.cancel")}
                </Button>
              )}
              {over ? null : stage.kind === "unsaved" || stage.kind === "refused" ? (
                <Button variant="primary" onPress={() => (setStage({ kind: "checking" }), void check(also))}>
                  {t("common.retry")}
                </Button>
              ) : nothing ? null : (
                <Button variant="primary" onPress={() => void update()} isDisabled={ready === null || busy} data-testid="update-confirm">
                  {t(busy ? "update.updating" : asksLeased ? "update.leased.confirm" : ready?.update.approvalRequired ? "update.confirm.ask" : "update.confirm")}
                </Button>
              )}
            </div>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
