// The picker's Create new (docs/spec/13-admin.md#field-editors), step two: the entry CreateEntry.tsx made is filled in with
// the same form the editor uses (lease, autosave, held refusals, the leave check), and picked when the dialog closes.
import { useCallback, useEffect, useMemo, useState, useSyncExternalStore } from "react";
import { releaseLeaseOnExit } from "../api.js";
import { useApp, useIsMe } from "../app.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { typeLabel, type TypeDef } from "../model/form.js";
import { titleOf } from "../model/title.js";
import { actorName } from "../model/review.js";
import { FormContext, useForm } from "./context.js";
import { FormSections } from "./Form.js";
import { UnsavedNotice, useLeaveCheck } from "./leave.js";
import { useLease } from "./lease.js";
import type { Picked } from "./Picker.js";
import { FormSaving } from "./saving.js";
import { EditorSession, type Entry, type EditorTarget } from "./session.js";
import { sessionOptions, useFormValue } from "./useFormValue.js";

/**
 * Step two: the new entry's form, as the editor has it: its lease, autosave, refused values held with the core's
 * message, and the same leave check before anything closes it (navigating away, switching where edits go). Done
 * writes what is left and picks it; while something isn't saved, Done stays and the notice says what.
 */
export function CreatedForm({ entry, type, changeset, onDone }: { entry: Entry; type: TypeDef; /** Where it was made. */ changeset: string | null; onDone: (picked: Picked) => void }) {
  const { t } = useI18n();
  const { api, session: auth } = useApp();
  const parent = useForm();
  const model = parent.model;
  const target: EditorTarget = useMemo(() => ({ entry: entry.id, locale: type.localized ? entry.locale : null, changeset }), [entry, type, changeset]);
  const [session] = useState(() => new EditorSession(api, target, entry, { ...sessionOptions(model, type), me: auth.info?.user.id ?? null, lostNote: t("conflict.lostNote") }));
  const [saving] = useState(() => new FormSaving(api, { session, model, type }));
  useSyncExternalStore(saving.subscribe, saving.getVersion, saving.getVersion);
  const release = useCallback((tgt: EditorTarget) => releaseLeaseOnExit(auth, tgt), [auth]);
  const lease = useLease(api, target, release);
  const readOnly = lease.status === "other" || lease.status === "takenOver";
  const [busy, setBusy] = useState(false);
  useEffect(() => session.setReadOnly(readOnly), [session, readOnly]);
  const isMe = useIsMe();
  useEffect(() => void (session.isMe = isMe), [session, isMe]);
  // Closing writes what is left first (Done already has; anything else that closes the form waits for it).
  useEffect(() => () => saving.close(), [saving]);
  const leaving = useLeaveCheck(saving, target);
  const ctx = useFormValue({ session, saving, model, type, target, readOnly, announce: parent.announce });
  const done = useCallback(async () => {
    setBusy(true);
    if (!(await saving.saved())) {
      setBusy(false);
      return;
    }
    onDone({ id: entry.id, type: type.key, title: titleOf(type, session.values) ?? session.sys.title, status: session.sys.status, url: session.sys.address ?? null });
  }, [session, saving, type, entry.id, onDone]);
  return (
    <FormContext.Provider value={ctx}>
      <div className="create-form" data-testid="create-form">
        <p className="muted">{t("picker.create.created", { type: typeLabel(model, type.key) })}</p>
        {readOnly ? (
          <Notice tone="warning" role="alert" testId="create-lease" title={t(lease.status === "other" ? "lease.other.title" : "lease.taken.title", { name: lease.holder ? actorName({ ...lease.holder.actor, name: lease.holder.name ?? null }, { t }) : t("lease.someone") })}>
            <div className="buttons">
              <Button variant="primary" onPress={() => void lease.takeOver()}>
                {t(lease.status === "other" ? "lease.takeOver" : "lease.takeBack")}
              </Button>
            </div>
          </Notice>
        ) : null}
        <UnsavedNotice session={session} model={model} type={type} />
        <div className="create-form-fields" tabIndex={0} role="region" aria-label={t("picker.create.fields", { type: typeLabel(model, type.key) })}>
          <FormSections fields={type.fields} owner={{ type: type.key }} />
        </div>
        {saving.state === "unsaved" || saving.state === "attention" ? (
          <p className="field-local-error" role="alert">
            {t(saving.state === "unsaved" ? "editor.save.unsaved" : "editor.save.attention")}
          </p>
        ) : null}
        <div className="dialog-actions">
          <Button variant="primary" isDisabled={busy} onPress={() => void done()} data-testid="create-done">
            {t("picker.create.done")}
          </Button>
        </div>
      </div>
      {leaving}
    </FormContext.Provider>
  );
}
