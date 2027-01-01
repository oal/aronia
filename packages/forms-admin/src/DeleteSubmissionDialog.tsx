// Deleting a submission: its dry run first, which says how many it would delete and issues the confirm token, then the
// dialog asking, then the real call with that token. If somebody changed it meanwhile the dry run runs again; if it is
// already gone the page says so and refreshes, rather than showing an error.
import { useEffect, useState } from "react";
import { Button, confirmed, Dialog, dryRun, dryRunOutdated, Loading, Notice, ProblemNotice, useAuthoring, type AuthoringResult, type DryRun } from "@aronia-cms/admin-extensions";
import { useFormsText } from "./messages.js";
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
  const t = useFormsText();
  const api = useAuthoring();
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

  if (submission === null) return null;
  const count = dry?.result.changed ?? 0;
  return (
    <Dialog
      title={t("forms.delete.title")}
      role="alertdialog"
      testId="delete-submission-dialog"
      onClose={onClose}
      isDismissable={!busy}
      actions={
        <>
          <Button onPress={onClose} isDisabled={busy}>
            {t("forms.common.cancel")}
          </Button>
          <Button variant="danger" onPress={() => void confirm()} isDisabled={busy || dry === null} testId="delete-submission-confirm">
            {t("forms.delete.confirm")}
          </Button>
        </>
      }
    >
      {dry === null && error === null ? <Loading label={t("forms.delete.checking")} /> : null}
      {dry !== null ? <p>{t("forms.delete.text", { count })}</p> : null}
      {stale ? (
        <Notice tone="warning" testId="delete-submission-stale">
          <p>{t("forms.delete.stale")}</p>
        </Notice>
      ) : null}
      {error ? <ProblemNotice error={error} /> : null}
    </Dialog>
  );
}
