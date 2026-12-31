// Publishing a changeset (docs/spec/13-admin.md#changesets): the dialog reads the changeset as it is now, runs
// changesets.publish as a dry run with that content hash, and shows what it would publish (each entry, the locales it
// publishes and the addresses it gets) or why it can't (an approval it needs, a problem with its fields), then publishes
// with the dry run's confirm token and the hash the person saw. The changeset's page and the entry editor (in a
// changeset, the editor's publish is the changeset's) both open it. The admin never makes up a confirmation.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useApp, useWorkingIn } from "../../app.js";
import { approversText } from "../../components/Approvers.js";
import { NotLiveNotice, WithoutTextNotice } from "../../components/NotLiveList.js";
import { confirmed, dryRun, dryRunOutdated } from "../../confirmation.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel } from "../../model/form.js";
import { notLiveIn, withoutTextIn } from "../../model/notLive.js";
import { changesetTitle } from "../../model/review.js";
import { LanguageAddedNotice, PublishProblems, useEntryTitles, useFormModel, type AddedLanguage } from "./PublishProblems.js";

type View = AuthoringResult<"changesets.get">;
type Result = AuthoringResult<"changesets.publish">;

type Step =
  | { kind: "checking" }
  | { kind: "ready"; view: View; dry: Result; token: string | null }
  | { kind: "refused"; view: View | null; error: unknown }
  | { kind: "publishing"; view: View; dry: Result; token: string | null };

export function PublishChangesetDialog({
  changeset,
  isOpen,
  onOpenChange,
  onPublished,
}: {
  changeset: string;
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  /** After it published: the result. */
  onPublished?: (result: Result) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const client = useQueryClient();
  const model = useFormModel();
  const { leave } = useWorkingIn();
  const [step, setStep] = useState<Step>({ kind: "checking" });
  const [error, setError] = useState<unknown>(null);
  const [addedLanguages, setAddedLanguages] = useState<readonly AddedLanguage[]>([]);
  const [requested, setRequested] = useState(false);
  const [rechecked, setRechecked] = useState(false);

  // Reads the changeset as it is now and runs the dry run with its content hash.
  const check = (live: () => boolean) => {
    setStep({ kind: "checking" });
    void (async () => {
      let view: View | null = null;
      try {
        view = await api.call("changesets.get", { changeset });
        const { result: dry, token } = await dryRun(api, "changesets.publish", { changeset, contentHash: view.contentHash });
        if (live()) setStep({ kind: "ready", view, dry, token });
      } catch (err) {
        if (live()) setStep({ kind: "refused", view, error: err });
      }
    })();
  };

  useEffect(() => {
    if (!isOpen) return;
    let live = true;
    setError(null);
    setRequested(false);
    setRechecked(false);
    setAddedLanguages([]);
    check(() => live);
    return () => {
      live = false;
    };
  }, [isOpen, changeset, api]);

  const publish = () => {
    if (step.kind !== "ready") return;
    const { view, dry, token } = step;
    setStep({ kind: "publishing", view, dry, token });
    setError(null);
    api
      .call("changesets.publish", { changeset, contentHash: view.contentHash }, confirmed(token))
      .then(async (result) => {
        // Before the changeset is read again as published, or the page would say that what is typed isn't saved.
        await leave({ ...view, state: "published" });
        await refreshAfterChange(client, changeset);
        onOpenChange(false);
        onPublished?.(result);
      })
      .catch((err: unknown) => {
        // What the dry run showed is out of date: check again and show what publishing would do now.
        if (dryRunOutdated(err)) {
          setRechecked(true);
          check(() => true);
          return;
        }
        setError(err);
        setStep({ kind: "ready", view, dry, token });
      });
  };

  const requestReview = (view: View) => {
    setError(null);
    api
      .call("changesets.requestReview", { changeset, version: view.version })
      .then(async () => {
        setRequested(true);
        await refreshAfterChange(client, changeset);
      })
      .catch((err: unknown) => setError(err));
  };

  const view = step.kind === "checking" ? null : step.view;
  const titles = new Map((view?.entries ?? []).map((e) => [e.id, e]));
  const notLive = notLiveIn(step.kind === "ready" || step.kind === "publishing" ? step.dry.warnings : null);
  const withoutText = withoutTextIn(step.kind === "ready" || step.kind === "publishing" ? step.dry.warnings : null);
  const named = useEntryTitles([...notLive.items, ...withoutText.items].flatMap((item) => [item.entry, item.target]), changeset);
  const nameOf = (entry: string) => ({ title: named.get(entry)?.title ?? t("entry.untitled"), type: named.get(entry)?.type ?? null });
  const approval = step.kind === "refused" && isAroniaError(step.error) && (step.error.reason === "approvalRequired" || step.error.reason === "approvalStale");
  const nothing = (step.kind === "ready" || step.kind === "publishing") && step.dry.warnings.some((w) => w.code === "nothingToPublish");
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable={step.kind !== "publishing"}>
      <Modal className="modal modal-wide">
        <Dialog className="dialog dialog-long" data-testid="publish-changeset">
          {({ close }) => (
            <>
              <Heading slot="title" className="dialog-title">
                {view ? t("publish.changeset.title", { title: changesetTitle(view, i18n) }) : t("publish.changeset.titlePlain")}
              </Heading>
              <div className="dialog-body">
                {addedLanguages.map((added) => (
                  <LanguageAddedNotice key={`${added.target}-${added.locale}`} added={added} />
                ))}
                {step.kind === "checking" ? <Loading label={t("publish.checking")} /> : null}
                {rechecked && step.kind === "ready" ? (
                  <Notice tone="info" role="status" testId="publish-rechecked">
                    <p>{t("publish.rechecked")}</p>
                  </Notice>
                ) : null}
                {step.kind === "ready" || step.kind === "publishing" ? (
                  nothing ? (
                    <p>{t("publish.changeset.nothing")}</p>
                  ) : (
                    <>
                      <p>{t("publish.changeset.text", { count: step.dry.entries.length })}</p>
                      <ul className="publish-list" data-testid="publish-entries">
                        {step.dry.entries.map((e) => {
                          const known = titles.get(e.entry);
                          const locales = e.published.map((p) => (p.locale ? i18n.languageName(p.locale) : null)).filter((l): l is string => l !== null);
                          return (
                            <li key={e.entry} className="publish-item">
                              <span className="publish-item-title">{known?.title ?? t("entry.untitled")}</span>
                              <span className="chip">{typeLabel(model, e.type)}</span>
                              {e.lifecycle === "deleted" ? <span className="badge badge-delete">{t("change.delete")}</span> : null}
                              {e.unpublished.length > 0 && e.published.length === 0 ? <span className="badge badge-unpublish">{t("change.unpublish")}</span> : null}
                              {locales.length > 0 ? <span className="muted">{i18n.list(locales)}</span> : null}
                              {e.routes.length > 0 ? <span className="mono publish-route">{e.routes.map((r) => r.path).join(", ")}</span> : null}
                            </li>
                          );
                        })}
                      </ul>
                      {view?.review.approved ? (
                        <p className="publish-approved" data-testid="publish-approved">
                          {t("publish.changeset.approved")}
                        </p>
                      ) : null}
                    </>
                  )
                ) : null}
                {step.kind === "refused" && approval && isAroniaError(step.error) ? (
                  <Notice tone="warning" role="alert" testId="publish-approval" reason={step.error.reason ?? undefined} title={t(step.error.reason === "approvalStale" ? "reason.approvalStale" : "publish.approval.title")}>
                    {step.error.reason === "approvalStale" ? <p>{t("publish.approval.stale")}</p> : null}
                    {requested ? (
                      <p data-testid="publish-requested">{t("publish.approval.requested")}</p>
                    ) : view?.state === "open" ? (
                      <p>{t("publish.approval.askText")}</p>
                    ) : view?.state === "in_review" ? (
                      <p>{t("publish.approval.waiting")}</p>
                    ) : null}
                    {view?.review?.approvers ? <p data-testid="approvers">{approversText(view.review.approvers, i18n)}</p> : null}
                  </Notice>
                ) : null}
                {step.kind === "refused" && !approval ? (
                  <PublishProblems
                    error={step.error}
                    changeset={changeset}
                    onLanguageAdded={(added) => setAddedLanguages((now) => (now.some((a) => a.target === added.target && a.locale === added.locale) ? now : [...now, added]))}
                    onFixDone={() => check(() => true)}
                  />
                ) : null}
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              {notLive.items.length > 0 ? (
                <div className="publish-missing" role="status">
                  <NotLiveNotice items={notLive.items} more={notLive.more} named={nameOf} model={model} changeset={changeset}>
                    <p className="notice-hint">{t("notLive.addToChangeset")}</p>
                  </NotLiveNotice>
                </div>
              ) : null}
              {withoutText.items.length > 0 ? (
                <div className="publish-missing">
                  <WithoutTextNotice items={withoutText.items} more={withoutText.more} named={nameOf} model={model} changeset={changeset} />
                </div>
              ) : null}
              <div className="dialog-actions">
                <Button onPress={close} isDisabled={step.kind === "publishing"}>
                  {step.kind === "refused" ? t("common.close") : t("common.cancel")}
                </Button>
                {step.kind === "refused" && approval && view?.state === "open" && !requested && mayRun(access.data, "changesets.requestReview") ? (
                  <Button variant="primary" onPress={() => requestReview(view)} data-testid="publish-request-review">
                    {t("changeset.requestReview")}
                  </Button>
                ) : null}
                {step.kind === "ready" || step.kind === "publishing" ? (
                  <Button variant="primary" icon="check" onPress={publish} isDisabled={step.kind === "publishing"} data-testid="publish-confirm">
                    {step.kind === "publishing" ? t("publish.publishing") : t("publish.now")}
                  </Button>
                ) : null}
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
