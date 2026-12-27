// Save version: a named checkpoint of the draft (`drafts.checkpoint`), after what is typed is written.
import { useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { useApp } from "../app.js";
import { ProblemNotice } from "../components/Problem.js";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { EditorSession } from "./session.js";

export function CheckpointDialog({ isOpen, onOpenChange, session, onDone }: { isOpen: boolean; onOpenChange: (open: boolean) => void; session: EditorSession; onDone: () => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const [note, setNote] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
      <Modal className="modal">
        <Dialog className="dialog">
          {({ close }) => (
            <form
              onSubmit={(e) => {
                e.preventDefault();
                setBusy(true);
                setError(null);
                void session
                  .flush()
                  .then(() =>
                    api.call("drafts.checkpoint", {
                      entry: session.target.entry,
                      locale: session.target.locale,
                      ...(session.target.changeset ? { changeset: session.target.changeset } : { target: "shared" }),
                      ...(note.trim() ? { note: note.trim() } : {}),
                    }),
                  )
                  .then(() => {
                    setNote("");
                    close();
                    onDone();
                  })
                  .catch((err: unknown) => setError(err))
                  .finally(() => setBusy(false));
              }}
            >
              <Heading slot="title" className="dialog-title">
                {t("editor.saveVersion")}
              </Heading>
              <div className="dialog-body">
                <p>{t("editor.checkpoint.text")}</p>
                <div className="field">
                  <label className="field-label" htmlFor="checkpoint-note">
                    {t("editor.checkpoint.note")}
                  </label>
                  <input id="checkpoint-note" className="input" value={note} maxLength={500} onChange={(e) => setNote(e.target.value)} />
                </div>
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={close}>{t("common.cancel")}</Button>
                <Button variant="primary" type="submit" isDisabled={busy}>
                  {t("editor.saveVersion")}
                </Button>
              </div>
            </form>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
