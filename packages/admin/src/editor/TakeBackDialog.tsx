// Taking back what the person asked approval of (docs/spec/13-admin.md#where-edits-go): what goes, what else the person
// ticks, what won't be as it was, and where it stopped when a step fails or something changed meanwhile (takeBack.ts has
// the steps). It belongs to the entry's page, which follows the entry to the shared draft while this is still open. Holds no rule.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { mayRun, useAccess, useApp } from "../app.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { refreshAfterChange } from "../components/refresh.js";
import { Button, CheckboxField, Notice, useStateLabel } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { FormModel } from "../model/form.js";
import { labelOf } from "../pages/changeset/ChangesetEntries.js";
import { NotAsItIsNotice, WiderReadersText } from "../pages/changeset/EditsGo.js";
import { isOffSchedule, type Named, type View } from "../pages/changeset/takeOut.js";
import { entryName } from "../pages/review/entries.js";
import { TakeBack, type Change, type Going, type Look } from "./takeBack.js";

/** What is asked to be taken back, and the open form it is written in. */
export interface TakingBack {
  changeset: string;
  entry: string;
  title: string;
  /** It was never on the site. */
  neverLive: boolean;
  /** Writes what the open form holds, and whether all of it is saved. */
  saved: () => Promise<boolean>;
  /** The form takes no more text: the entry goes to another draft. */
  handOver: () => void;
}

type Stage =
  | { kind: "checking" }
  | { kind: "unsaved" }
  | { kind: "unread"; error: unknown }
  /** `changes`: what isn't as it was shown before. `next`: ticked since, and being checked. */
  | { kind: "ready"; look: Look; changes: readonly Change[] | null; next?: ReadonlySet<string> }
  | { kind: "running"; look: Look }
  | { kind: "closed"; view: View }
  /** `look` null: the changeset couldn't be read since. */
  | { kind: "stopped"; look: Look | null; before: Look; error: unknown };

export function TakeBackDialog({ changeset, entry, title, neverLive, saved, model, onOut, onClose }: Omit<TakingBack, "handOver"> & {
  model: FormModel;
  /** The entry is in the shared draft: the page follows it. */
  onOut: () => Promise<void>;
  /** `says`: what the page should say of what was done; null when nothing was. */
  onClose: (says: string | null) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess().data;
  const client = useQueryClient();
  const stateLabel = useStateLabel();
  const [work] = useState(() => new TakeBack(api, changeset, entry, { isMedia: (type) => (model.types.get(type)?.assetKind ?? null) !== null, mayAbandon: mayRun(access, "changesets.abandon"), neverLive }));
  const [stage, setStage] = useState<Stage>({ kind: "checking" });
  // The answer to the newest question is the one that counts.
  const asked = useRef(0);
  const live = useRef(true);
  const names = (list: readonly Named[]) => i18n.list(list.map((n) => entryName(n, model, t)));

  const check = async (ticked: ReadonlySet<string> | null) => {
    const mine = ++asked.current;
    const say = (next: Stage) => (live.current && mine === asked.current ? setStage(next) : undefined);
    if (ticked === null) say({ kind: "checking" });
    try {
      // What is typed goes along, and is no change of someone else's.
      if (!work.out && !(await saved())) return say({ kind: "unsaved" });
      const look = await work.look(ticked);
      say("kind" in look ? look : { kind: "ready", look, changes: null });
      if ("kind" in look) await refreshAfterChange(client, changeset);
    } catch (error) {
      say({ kind: "unread", error });
    }
  };
  useEffect(() => {
    live.current = true;
    void check(null);
    return () => {
      live.current = false;
    };
  }, []);

  const tick = (on: Look, ticked: ReadonlySet<string>) => {
    setStage({ kind: "ready", look: on, changes: null, next: ticked });
    void check(ticked);
  };

  /** What has moved, for the page to say. */
  const partly = (left: readonly Named[]) => (work.moved.length === 0 ? null : [t("takeBack.moved", { names: names(work.moved) }), ...(left.length > 0 ? [t("takeBack.left", { names: names(left) })] : [])].join(" "));
  const run = async (look: Look) => {
    if (stage.kind === "running") return;
    ++asked.current;
    setStage({ kind: "running", look });
    if (!work.out && !(await saved().catch(() => false))) return setStage({ kind: "unsaved" });
    const outcome = await work.run(look, onOut);
    if (!live.current) return;
    if (outcome.kind === "done") {
      await refreshAfterChange(client, changeset);
      return onClose([t("takeBack.done", { title }), ...(outcome.empty ? [t("takeBack.emptyStays")] : [])].join(" "));
    }
    setStage(outcome.kind === "changed" ? { kind: "ready", look: outcome.look, changes: outcome.changes } : outcome.kind === "stopped" ? { ...outcome, before: look } : outcome);
    await refreshAfterChange(client, changeset);
  };

  const busy = stage.kind === "running";
  const look = stage.kind === "ready" || stage.kind === "running" ? stage.look : stage.kind === "stopped" ? stage.look : null;
  const left: readonly Named[] = look?.going.map((g) => g.held) ?? (stage.kind === "stopped" ? stage.before.going.map((g) => g.held).filter((h) => !work.moved.some((m) => m.id === h.id)) : []);
  const close = () => onClose(partly(left));
  const blocked = look === null || (stage.kind === "ready" && stage.next !== undefined) || look.missing.length > 0 || look.refused !== null || look.going.some((g) => g.undecided.length > 0);

  let body: ReactNode;
  if (stage.kind === "checking") body = <Loading label={t("content.action.checking")} />;
  else if (stage.kind === "unsaved")
    body = (
      <Notice tone="warning" role="alert" testId="take-back-unsaved">
        <p>{t("publish.unsaved")}</p>
      </Notice>
    );
  else if (stage.kind === "unread") body = <ProblemNotice error={stage.error} />;
  else if (stage.kind === "closed")
    body = (
      <Notice tone="warning" role="alert" testId="take-back-closed">
        <p>{isOffSchedule(stage.view) ? t("takeBack.closed.gone", { title }) : t("takeBack.closed", { state: stateLabel(stage.view.state) })}</p>
        {work.moved.length > 0 ? <p>{t("takeBack.moved", { names: names(work.moved) })}</p> : null}
      </Notice>
    );
  else
    body = (
      <>
        {stage.kind === "stopped" ? (
          <>
            <Notice tone="warning" role="alert" testId="take-back-stopped" title={t("takeBack.stopped")}>
              {stage.look === null ? <p>{t("takeBack.unknown")}</p> : work.moved.length === 0 ? <p>{t("takeBack.stoppedNothing")}</p> : null}
              {work.moved.length > 0 ? <p>{t("takeBack.moved", { names: names(work.moved) })}</p> : null}
              {work.moved.length > 0 && left.length > 0 && stage.look !== null ? <p>{t("takeBack.left", { names: names(left) })}</p> : null}
              {stage.look?.view.entries.length === 0 ? <p>{t("takeBack.emptyLeft")}</p> : null}
            </Notice>
            {stage.look?.refused ? null : <ProblemNotice error={stage.error} />}
          </>
        ) : stage.kind === "ready" && stage.changes !== null ? (
          <Notice tone="warning" role="alert" testId="take-back-changed" title={t("takeBack.changedTitle")}>
            {stage.changes.map((change) => (
              <p key={change.what}>{"entries" in change ? t(`takeBack.change.${change.what}`, { names: names(change.entries) }) : t(`takeBack.change.${change.what}`)}</p>
            ))}
            {work.moved.length > 0 ? <p>{t("takeBack.moved", { names: names(work.moved) })}</p> : null}
            <p>{t(work.moved.length > 0 ? "takeBack.changedRest" : "takeBack.changedNothing")}</p>
          </Notice>
        ) : (
          <p>{work.moved.length > 0 ? t("takeBack.moved", { names: names(work.moved) }) : t("takeBack.text")}</p>
        )}
        {look !== null ? <WhatGoes look={look} entry={entry} model={model} busy={busy} names={names} ticked={(stage.kind === "ready" ? stage.next : undefined) ?? look.ticked} onTick={(ticked) => tick(look, ticked)} /> : null}
      </>
    );
  const again = stage.kind === "unsaved" || stage.kind === "unread";
  return (
    <ModalOverlay className="modal-overlay" isOpen onOpenChange={(open) => (open || busy ? undefined : close())} isDismissable={!busy} isKeyboardDismissDisabled={busy}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="take-back">
          <Heading slot="title" className="dialog-title">
            {t("takeBack.title", { title })}
          </Heading>
          <div className="dialog-body">{body}</div>
          <div className="dialog-actions">
            <Button onPress={close} isDisabled={busy}>
              {t(stage.kind === "closed" || work.moved.length > 0 ? "common.close" : "common.cancel")}
            </Button>
            {stage.kind === "closed" ? null : again ? (
              <Button variant="primary" onPress={() => void check(null)} data-testid="take-back-retry">
                {t("common.retry")}
              </Button>
            ) : stage.kind === "stopped" ? (
              <Button variant="primary" onPress={() => void run(stage.look ?? stage.before)} data-testid="take-back-confirm">
                {t("common.retry")}
              </Button>
            ) : (
              <Button variant="primary" onPress={() => (look !== null ? void run(look) : undefined)} isDisabled={busy || blocked} data-testid="take-back-confirm">
                {t(busy ? "takeBack.taking" : work.moved.length > 0 ? "takeBack.rest" : "takeBack.confirm")}
              </Button>
            )}
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** The other entries of the request to tick, and what there is to say of those that go. */
function WhatGoes({ look, ticked, entry, model, busy, names, onTick }: { look: Look; ticked: ReadonlySet<string>; entry: string; model: FormModel; busy: boolean; names: (list: readonly Named[]) => string; onTick: (ticked: ReadonlySet<string>) => void }) {
  const { t } = useI18n();
  const others = look.view.entries.filter((e) => e.id !== entry && !e.unreadable);
  const said = look.going.filter((g) => g.notAsItIs.leftOut.length + g.notAsItIs.fields.length + g.leased.length + g.undecided.length > 0 || g.readers !== null);
  const labels = ({ held }: Going, fields: readonly string[]) => fields.map((key) => labelOf(model, held.type, key, builtInLabel(t)));
  return (
    <>
      {others.length > 0 ? (
        <fieldset className="take-back-others" data-testid="take-back-others">
          <legend>{t("takeBack.others")}</legend>
          {others.map((e) => (
            <CheckboxField key={e.id} isSelected={ticked.has(e.id)} isDisabled={busy} onChange={(on) => onTick(new Set(on ? [...ticked, e.id] : [...ticked].filter((id) => id !== e.id)))}>
              {entryName(e, model, t)}
            </CheckboxField>
          ))}
        </fieldset>
      ) : null}
      {look.missing.length > 0 ? (
        <Notice tone="warning" testId="take-back-needs">
          <p>{t("takeBack.needs", { names: names(look.missing) })}</p>
        </Notice>
      ) : null}
      {look.stillUse.length > 0 ? (
        <Notice tone="warning" testId="take-back-still-use">
          <p>{t("takeBack.stillUse", { names: names(look.stillUse) })}</p>
        </Notice>
      ) : null}
      {said.map((g) => (
        <div key={g.held.id} className="take-back-said">
          {look.going.length > 1 ? <p>{t("takeBack.about", { title: names([g.held]) })}</p> : null}
          <NotAsItIsNotice leftOut={g.notAsItIs.leftOut} fields={g.undecided.length > 0 ? [] : labels(g, g.notAsItIs.fields)} />
          {g.readers !== null ? (
            <Notice tone="warning" testId="take-back-widens">
              <WiderReadersText readers={g.readers} model={model} />
            </Notice>
          ) : null}
          {g.leased.length > 0 ? (
            <Notice tone="warning" testId="take-back-leased">
              <p>{t("takeBack.leased", { title: names([g.held]) })}</p>
            </Notice>
          ) : null}
          {g.undecided.length > 0 ? (
            <Notice tone="warning" testId="take-back-undecided">
              <p>{t("takeBack.undecided", { title: names([g.held]), fields: labels(g, g.undecided).join(", ") })}</p>
            </Notice>
          ) : null}
        </div>
      ))}
      {look.refused !== null ? <ProblemNotice error={look.refused.error} /> : null}
    </>
  );
}
