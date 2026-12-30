// Takes the draft's newer changes into the request that is scheduled (changesets.updateScheduled, docs/spec/13-admin.md#where-edits-go):
// what goes in, what it replaces, the languages it leaves out unless they are ticked, and what happens where somebody has to approve
// it again. All of it is the dry run's answer. Holds no rule.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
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
import { LapseNotice } from "../pages/changeset/ScheduleFields.js";
import { browserZone, formatInZone } from "../pages/changeset/zones.js";
import type { Released } from "./PublishEntry.js";
import { lapseOf } from "./publish/sharedMove.js";

type Update = AuthoringResult<"changesets.updateScheduled">;

/** A part's name in the operation: a language, or what all of them share. */
const partOf = (locale: string | null) => locale ?? "invariant";
const takenIn = (update: Update) => update.taken ?? [];

type Stage =
  | { kind: "checking" }
  | { kind: "unsaved" }
  | { kind: "refused"; error: unknown }
  /** `left`: the parts with newer changes that aren't taken in unless they are asked for. */
  | { kind: "ready"; update: Update; token: string | null; left: readonly string[]; asked: readonly string[] | null };

export function UpdateScheduledDialog({
  request,
  entry,
  title,
  locales,
  type,
  model,
  saved,
  onClose,
  onUpdated,
}: {
  request: { id: string; title: string };
  entry: string;
  title: string;
  /** The entry's languages; none where it has none. */
  locales: readonly string[];
  type: TypeDef;
  model: FormModel;
  /** Writes what the open form holds, and whether all of it is saved. */
  saved: () => Promise<boolean>;
  onClose: () => void;
  /** It is taken in: scheduled again, or waiting for approval. */
  onUpdated: (released: Released) => void | Promise<void>;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const [stage, setStage] = useState<Stage>({ kind: "checking" });
  const [also, setAlso] = useState<ReadonlySet<string>>(new Set());
  const [busy, setBusy] = useState(false);
  const [changed, setChanged] = useState(false);
  const run = useRef(0);
  const inputFor = (asked: readonly string[] | null) => ({ changeset: request.id, entries: [entry], ...(asked ? { locales: [...asked] } : {}) });
  const look = (asked: readonly string[] | null) => captureDryRun((options) => api.call("changesets.updateScheduled", inputFor(asked), options));

  const check = async (wanted: ReadonlySet<string>) => {
    const mine = ++run.current;
    const say = (next: Stage) => (mine === run.current ? setStage(next) : undefined);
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
      say({ kind: "refused", error });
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
    setBusy(true);
    setChanged(false);
    try {
      const { changeset, publishAt } = await api.call("changesets.updateScheduled", inputFor(stage.asked), confirmed(stage.token));
      const made = { id: changeset.id, title: request.title };
      onClose();
      await onUpdated(changeset.state === "scheduled" ? { kind: "scheduled", entries: [entry], changeset: made, when: formatInZone(publishAt, browserZone(), i18n.lang) } : { kind: "asked", entries: [entry], changeset: made });
      await refreshAfterChange(client, changeset.id);
    } catch (error) {
      if (dryRunOutdated(error)) {
        setChanged(true);
        await check(also);
      } else setStage({ kind: "refused", error });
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
  const when = ready === null ? "" : formatInZone(ready.update.publishAt, browserZone(), i18n.lang);
  return (
    <ModalOverlay className="modal-overlay" isOpen onOpenChange={(open) => (open || busy ? undefined : onClose())} isDismissable={!busy} isKeyboardDismissDisabled={busy}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="update-scheduled-dialog">
          <div className="publish-dialog">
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
              {stage.kind === "refused" ? isAroniaError(stage.error) ? <PublishProblems error={stage.error} changeset={null} entry={entry} /> : <ProblemNotice error={stage.error} /> : null}
              {ready === null ? null : (
                <>
                  {nothing ? (
                    <p data-testid="update-nothing">{t("update.nothing")}</p>
                  ) : (
                    <>
                      <p>{t("update.text", { title, when })}</p>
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
              <Button onPress={onClose} isDisabled={busy}>
                {t(nothing ? "common.close" : "common.cancel")}
              </Button>
              {stage.kind === "unsaved" || stage.kind === "refused" ? (
                <Button variant="primary" onPress={() => (setStage({ kind: "checking" }), void check(also))}>
                  {t("common.retry")}
                </Button>
              ) : nothing ? null : (
                <Button variant="primary" onPress={() => void update()} isDisabled={ready === null || busy} data-testid="update-confirm">
                  {t(busy ? "update.updating" : ready?.update.approvalRequired ? "update.confirm.ask" : "update.confirm")}
                </Button>
              )}
            </div>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
