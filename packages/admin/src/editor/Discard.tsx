// Discard (docs/spec/13-admin.md#saving): throws away the entry's draft in the form's layer, one locale's variant or
// every part, with drafts.discard. A dry run first shows what goes (each part's changed fields and conflicts), and
// the real call carries the confirm token when the operation asked for one. The core keeps each part's draft as a
// checkpoint first, so the history can bring it back; the dialog says so.
import { useEffect, useState } from "react";
import { Dialog, Heading, Label, Modal, ModalOverlay, Radio, RadioGroup, Text } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAdminClient, useApp } from "../app.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { captureDryRun, confirmed } from "../confirmation.js";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, type FormModel, type TypeDef } from "../model/form.js";
import type { FormClaims } from "./claims.js";
import { WholeHeld } from "./ClaimNote.js";
import { namesOf } from "./lease.js";
import type { EditorSession, EditorTarget } from "./session.js";
import { builtInLabel } from "../components/fieldLabels.js";

type Scope = "locale" | "all";
type Dry = AuthoringResult<"drafts.discard">;

export function DiscardDialog({
  isOpen,
  onOpenChange,
  target,
  session,
  model,
  type,
  withWhole,
  onDiscarded,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  target: EditorTarget;
  session: EditorSession;
  model: FormModel;
  type: TypeDef;
  /** Takes the lease on all of the form for the write: it discards what others may be writing in. */
  withWhole: FormClaims["withWhole"];
  onDiscarded: (scope: Scope) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const localized = type.localized && target.locale !== null;
  const [scope, setScope] = useState<Scope>(localized ? "locale" : "all");
  const [dry, setDry] = useState<{ result: Dry | null; token: string | null } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  // Who has fields of it, which keeps it from being discarded.
  const [held, setHeld] = useState<string | null>(null);
  const adminClient = useAdminClient();
  const input = {
    entry: target.entry,
    ...(target.changeset ? { changeset: target.changeset } : { target: "shared" }),
    ...(scope === "locale" && target.locale ? { locale: target.locale } : {}),
  };
  useEffect(() => {
    if (!isOpen) return;
    let live = true;
    setDry(null);
    setError(null);
    setHeld(null);
    // What was typed is written first, so the dry run (and the checkpoint the real call keeps) has it.
    void session
      .flush()
      .then(() => captureDryRun((options) => api.call("drafts.discard", input, options)))
      .then(({ result, token }) => {
        if (live) setDry({ result, token });
      })
      .catch((err: unknown) => {
        if (!live) return;
        if (isAroniaError(err, "not_found") && err.reason === "draft") setDry({ result: null, token: null });
        else setError(err);
      });
    return () => {
      live = false;
    };
    // Read again when the dialog opens and when the scope changes.
  }, [isOpen, scope]);
  const label = (key: string) => {
    const def = type.fields.find((f) => f.key === key);
    return def ? fieldLabel(model, { type: type.key }, def, builtInLabel(t)) : key;
  };
  const unsaved = session.heldAt().length + session.conflictList().length;
  const discard = (close: () => void, takeOver = false) => {
    setBusy(true);
    setError(null);
    setHeld(null);
    withWhole(() => api.call("drafts.discard", input, confirmed(dry?.token)), takeOver)
      .then((result) => {
        if (!result.done) return setHeld(namesOf(result.others, i18n, adminClient));
        close();
        onDiscarded(scope);
      })
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  const parts = dry?.result?.parts ?? [];
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="discard-dialog">
          {({ close }) => (
            <>
              <Heading slot="title" className="dialog-title">
                {target.changeset ? t("discard.titleChangeset") : t("discard.title")}
              </Heading>
              <div className="dialog-body">
                {localized ? (
                  <RadioGroup className="radio-group" value={scope} onChange={(v) => setScope(v === "all" ? "all" : "locale")}>
                    <Label className="field-label">{t("discard.what")}</Label>
                    <Radio value="locale" className="radio-card">
                      <span className="radio-dot" aria-hidden="true" />
                      <span className="radio-text">
                        <span className="radio-label">{t("discard.locale", { language: i18n.languageName(target.locale ?? "") })}</span>
                        <Text slot="description" className="radio-description">
                          {t("discard.localeText")}
                        </Text>
                      </span>
                    </Radio>
                    <Radio value="all" className="radio-card">
                      <span className="radio-dot" aria-hidden="true" />
                      <span className="radio-text">
                        <span className="radio-label">{t("discard.all")}</span>
                        <Text slot="description" className="radio-description">
                          {t("discard.allText")}
                        </Text>
                      </span>
                    </Radio>
                  </RadioGroup>
                ) : null}
                {dry === null && !error ? <Loading label={t("discard.checking")} /> : null}
                {dry !== null && dry.result === null ? <p data-testid="discard-nothing">{t("discard.nothing")}</p> : null}
                {parts.length > 0 ? (
                  <>
                    <p>{t("discard.lost")}</p>
                    <ul className="discard-parts" data-testid="discard-parts">
                      {parts.map((p) => (
                        <li key={p.locale ?? "invariant"}>
                          <strong>{p.locale ? i18n.languageName(p.locale) : t("history.sharedFields")}</strong>
                          {": "}
                          {p.changedFields.length > 0 ? i18n.list(p.changedFields.map(label)) : t("discard.noFields")}
                          {p.conflicts > 0 ? <span className="muted"> · {t("discard.conflicts", { count: p.conflicts })}</span> : null}
                        </li>
                      ))}
                    </ul>
                    <p className="muted">{t("discard.kept")}</p>
                  </>
                ) : null}
                {unsaved > 0 ? <p className="discard-unsaved">{t("discard.unsaved", { count: unsaved })}</p> : null}
                {held !== null ? <WholeHeld text={t("claim.whole", { names: held })} onTakeOver={() => discard(close, true)} /> : null}
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={close}>{t("common.cancel")}</Button>
                <Button variant="danger" isDisabled={busy || !dry?.result} onPress={() => discard(close)}>
                  {t("discard.confirm")}
                </Button>
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
