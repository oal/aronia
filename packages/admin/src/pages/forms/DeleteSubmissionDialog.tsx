// Deleting a submission: its dry run first, which says how many it would delete and issues the confirm token, then the
// dialog asking, then the real call with that token. If somebody changed it meanwhile the dry run runs again; if it is
// already gone the page says so and refreshes, rather than showing an error.
import { useEffect, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import { confirmed, dryRun, dryRunOutdated, type DryRun } from "../../confirmation.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { isGoneSubmission } from "./queries.js";

export function DeleteSubmissionDialog({
  formId,
  submission,
  onClose,
  onDeleted,
  onGone,
  deleteSubmission,
}: {
  formId: string;
  /** The submission to delete; null keeps the dialog closed. */
  submission: string | null;
  onClose: () => void;
  onDeleted: (id: string, result: AuthoringResult<"forms.deleteSubmissions">) => void;
  onGone: (id: string) => void;
  /** The real delete, so the inbox can hold the cache still around it. */
  deleteSubmission?: (submission: string, confirmToken: string | undefined) => Promise<AuthoringResult<"forms.deleteSubmissions">>;
}) {
  const { t } = useI18n();
  const { api } = useApp();
  const [dry, setDry] = useState<DryRun<AuthoringResult<"forms.deleteSubmissions">> | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [stale, setStale] = useState(false);
  const input = (id: string) => ({ form: formId, submissions: [id] });

  useEffect(() => {
    if (submission === null) return;
    let live = true;
    setDry(null);
    setError(null);
    setBusy(false);
    setStale(false);
    dryRun(api, "forms.deleteSubmissions", input(submission))
      .then((result) => {
        if (live) setDry(result);
      })
      .catch((err: unknown) => {
        if (!live) return;
        if (isGoneSubmission(err)) onGone(submission);
        else setError(err);
      });
    return () => {
      live = false;
    };
    // A new submission to delete asks its own dry run.
  }, [formId, submission]);

  const confirm = async () => {
    if (submission === null) return;
    setBusy(true);
    setError(null);
    setStale(false);
    try {
      const run = deleteSubmission ?? ((id: string, token: string | undefined) => api.call("forms.deleteSubmissions", input(id), confirmed(token)));
      const result = await run(submission, dry?.token ?? undefined);
      onDeleted(submission, result);
    } catch (err) {
      if (isGoneSubmission(err)) {
        onGone(submission);
        return;
      }
      if (dryRunOutdated(err)) {
        try {
          setDry(await dryRun(api, "forms.deleteSubmissions", input(submission)));
          setStale(true);
        } catch (again) {
          if (isGoneSubmission(again)) onGone(submission);
          else setError(again);
        }
        return;
      }
      setError(err);
    } finally {
      setBusy(false);
    }
  };

  const count = dry?.result.changed ?? 0;
  return (
    <ModalOverlay className="modal-overlay" isOpen={submission !== null} onOpenChange={(open) => (open ? undefined : onClose())} isDismissable={!busy}>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="delete-submission-dialog">
          {({ close }) => (
            <>
              <Heading slot="title" className="dialog-title">
                {t("forms.delete.title")}
              </Heading>
              <div className="dialog-body">
                {dry === null && error === null ? <Loading label={t("forms.delete.checking")} /> : null}
                {dry !== null ? <p>{t("forms.delete.text", { count })}</p> : null}
                {stale ? (
                  <Notice tone="warning" testId="delete-submission-stale">
                    <p>{t("forms.delete.stale")}</p>
                  </Notice>
                ) : null}
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={close} isDisabled={busy}>
                  {t("common.cancel")}
                </Button>
                <Button variant="danger" onPress={() => void confirm()} isDisabled={busy || dry === null} data-testid="delete-submission-confirm">
                  {t("forms.delete.confirm")}
                </Button>
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
