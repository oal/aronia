// One submission, read in full (docs/spec/13-admin.md#forms): its first answer as the heading with the short time
// under it, the actions, then every answer with the labels they had, and the facts small under them. Answers are text
// from strangers: they are drawn as text, never as HTML, and an address in them is never made into a link. No answer
// goes into the address, storage or a log.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { useApp } from "../../app.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { answerLines, shortTime, type SubmissionView } from "../../model/forms.js";
import { actorName } from "../../model/review.js";
import { FORMS_KEY, isGoneSubmission, submissionKey, updateSubmissionLists } from "./queries.js";

/** What each failure reason says, and what to do about it. */
const EMAIL_FAILURES: { readonly [reason: string]: PlainKey } = {
  noEmailSender: "forms.email.failed.noEmailSender",
  sendFailed: "forms.email.failed.sendFailed",
  sendTimedOut: "forms.email.failed.sendTimedOut",
};

export interface SubmissionDetailProps {
  formId: string;
  submissionId: string;
  prev: string | null;
  next: string | null;
  /** More submissions can be read from the next page when `next` is null. */
  hasMoreNext?: boolean;
  loadingNext?: boolean;
  onOpen: (id: string) => void;
  onNext: () => void;
  onClose: () => void;
  onHandle: (view: SubmissionView, handled: boolean) => void;
  onDelete: (view: SubmissionView) => void;
  onNotSpam?: (view: SubmissionView) => void;
  busy?: boolean;
  /** A failed write on this submission, shown here (also inside a phone's modal). */
  problem?: unknown;
}

export function SubmissionDetail({
  formId,
  submissionId,
  prev,
  next,
  hasMoreNext = false,
  loadingNext = false,
  onOpen,
  onNext,
  onClose,
  onHandle,
  onDelete,
  onNotSpam,
  busy = false,
  problem = null,
}: SubmissionDetailProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const heading = useRef<HTMLHeadingElement>(null);
  const query = useQuery({
    queryKey: submissionKey(formId, submissionId),
    queryFn: () => api.call("forms.getSubmission", { form: formId, submission: submissionId }),
    retry: false,
  });
  useEffect(() => {
    heading.current?.focus();
  }, [submissionId]);
  // Next and previous by the keyboard too, as the buttons do it, unless something else is being typed in or handled.
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return;
      if (document.querySelector('[data-testid="delete-submission-dialog"]')) return;
      const target = event.target instanceof HTMLElement ? event.target : null;
      if (target?.closest("input, textarea, select, [contenteditable='true']")) return;
      if (event.key === "ArrowLeft" && prev !== null && !loadingNext) {
        event.preventDefault();
        onOpen(prev);
      } else if (event.key === "ArrowRight" && !loadingNext) {
        if (next !== null) {
          event.preventDefault();
          onOpen(next);
        } else if (hasMoreNext) {
          event.preventDefault();
          onNext();
        }
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [prev, next, hasMoreNext, loadingNext, onOpen, onNext]);
  // Gone meanwhile: the lists and counts are refreshed, and the page says so rather than showing an error.
  useEffect(() => {
    if (!query.isError || !isGoneSubmission(query.error)) return;
    updateSubmissionLists(client, formId, submissionId, null);
    void client.invalidateQueries({ queryKey: FORMS_KEY });
    void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
  }, [client, formId, submissionId, query.isError, query.error]);
  const data = query.data;
  const gone = query.isError && isGoneSubmission(query.error);
  const refetchError = data !== undefined && query.isError && !gone ? query.error : null;
  const title = data ? (data.summary[0]?.text || t("forms.noText")) : t("forms.detail.title");
  const canNext = next !== null || hasMoreNext;
  const goNext = () => {
    if (loadingNext) return;
    if (next !== null) onOpen(next);
    else if (hasMoreNext) onNext();
  };
  const failed = problem !== null && problem !== undefined;
  return (
    <section className="panel forms-detail" aria-labelledby="forms-submission-title" data-testid="submission-detail">
      <header className="panel-header forms-detail-head">
        <div className="forms-detail-heading">
          <h2 ref={heading} id="forms-submission-title" className="panel-title" tabIndex={-1}>
            {title}
          </h2>
          {data ? (
            <p className="forms-detail-time" data-testid="submission-time">
              {shortTime(data.receivedAt, i18n)}
            </p>
          ) : null}
        </div>
        <div className="panel-action">
          <Button size="sm" variant="quiet" icon="close" aria-label={t("forms.detail.close")} onPress={onClose} data-testid="submission-close" />
        </div>
      </header>
      <div className="panel-body forms-detail-body">
        {data === undefined ? (
          query.isPending ? (
            <Loading label={t("common.loading")} />
          ) : gone ? (
            <Notice tone="warning" title={t("forms.detail.goneTitle")} testId="submission-gone" role="status">
              <p>{t("forms.detail.goneText")}</p>
            </Notice>
          ) : query.isError ? (
            <ProblemNotice error={query.error} />
          ) : null
        ) : (
          <>
            {gone ? (
              <Notice tone="warning" title={t("forms.detail.goneTitle")} testId="submission-gone" role="status">
                <p>{t("forms.detail.goneText")}</p>
              </Notice>
            ) : null}
            {refetchError !== null ? <ProblemNotice error={refetchError} /> : null}
            {data.emailFailure !== null ? (
              <Notice tone="warning" title={t("forms.email.failed.title")} testId="submission-email-failure" reason={data.emailFailure.reason}>
                <p>{t(EMAIL_FAILURES[data.emailFailure.reason] ?? "forms.email.failed.unknown")}</p>
                {data.emailFailure.recipients !== null ? <p>{t("forms.email.failed.recipients", { count: data.emailFailure.recipients })}</p> : null}
              </Notice>
            ) : null}
            <div className="forms-detail-actions" data-testid="submission-actions">
              <Button
                size="sm"
                variant="quiet"
                icon="arrowLeft"
                onPress={() => {
                  if (prev !== null) onOpen(prev);
                }}
                isDisabled={prev === null || busy || loadingNext}
                aria-keyshortcuts="ArrowLeft"
                data-testid="submission-previous"
              >
                {t("forms.detail.previous")}
              </Button>
              <Button
                size="sm"
                variant="quiet"
                icon="arrowRight"
                onPress={goNext}
                isPending={loadingNext}
                isDisabled={!canNext || busy || loadingNext}
                aria-keyshortcuts="ArrowRight"
                data-testid="submission-next"
              >
                {t("forms.detail.next")}
              </Button>
              <span className="forms-detail-actions-end">
                {gone ? null : (
                  <>
                    {data.handled ? (
                      <Button size="sm" onPress={() => onHandle(data, false)} isDisabled={busy} data-testid="submission-unhandle">
                        {t("forms.row.unhandle")}
                      </Button>
                    ) : (
                      <Button size="sm" variant="primary" onPress={() => onHandle(data, true)} isDisabled={busy} data-testid="submission-handle">
                        {t("forms.row.handle")}
                      </Button>
                    )}
                    {data.spam && onNotSpam ? (
                      <Button size="sm" onPress={() => onNotSpam(data)} isDisabled={busy} data-testid="submission-not-spam">
                        {t("forms.row.notSpam")}
                      </Button>
                    ) : null}
                    <Button size="sm" variant="danger" onPress={() => onDelete(data)} isDisabled={busy} data-testid="submission-delete">
                      {t("forms.row.delete")}
                    </Button>
                  </>
                )}
              </span>
            </div>
            {loadingNext ? (
              <div data-testid="submission-next-loading">
                <Loading label={t("forms.detail.loadingNext")} />
              </div>
            ) : null}
            {failed ? <ProblemNotice error={problem} /> : null}
            <h3 className="forms-detail-section">{t("forms.detail.answers")}</h3>
            {data.answers.length === 0 ? (
              <p className="muted">{t("forms.detail.noAnswers")}</p>
            ) : (
              <dl className="forms-answers" lang={data.locale} data-testid="submission-answers">
                {data.answers.map((answer) => (
                  <div key={answer.key} className="forms-answer" data-answer-key={answer.key}>
                    <dt className="forms-answer-label">{answer.label || answer.name || answer.key}</dt>
                    <dd className="forms-answer-value">
                      {(answer.agreedText !== null ? [t("forms.answer.yes")] : answerLines(answer)).map((line, i) => (
                        <p key={i} className="forms-answer-text" dir="auto">
                          {line}
                        </p>
                      ))}
                    </dd>
                  </div>
                ))}
              </dl>
            )}
            <dl className="forms-facts forms-facts-small" data-testid="submission-facts">
              <div>
                <dt>{t("forms.detail.state")}</dt>
                <dd>
                  {data.spam ? <Badge tone="danger">{t("forms.state.spam")}</Badge> : null}{" "}
                  {data.handled ? <Badge tone="success">{t("forms.state.handled")}</Badge> : <Badge tone="warning">{t("forms.state.unhandled")}</Badge>}
                </dd>
              </div>
              <div>
                <dt>{t("forms.detail.received")}</dt>
                <dd>{i18n.dateTime(data.receivedAt)}</dd>
              </div>
              <div>
                <dt>{t("forms.detail.language")}</dt>
                <dd>{i18n.languageName(data.locale)}</dd>
              </div>
              <div>
                <dt>{t("forms.detail.deletes")}</dt>
                <dd data-testid="submission-delete-at">
                  {i18n.dateTime(data.deleteAt)} <span className="cell-detail">{i18n.relative(data.deleteAt)}</span>
                </dd>
              </div>
              {data.handled && data.handledAt ? (
                <div>
                  <dt>{t("forms.detail.handledBy")}</dt>
                  <dd data-testid="submission-fact-handled-by">
                    {data.handledBy ? (
                      t("forms.handledBy", { name: actorName(data.handledBy, i18n), when: i18n.dateTime(data.handledAt) })
                    ) : (
                      t("forms.handledByUnknown", { when: i18n.dateTime(data.handledAt) })
                    )}
                  </dd>
                </div>
              ) : null}
            </dl>
          </>
        )}
      </div>
    </section>
  );
}
