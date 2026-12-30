// One submission, read in full (docs/spec/13-admin.md#forms): its answers with the labels they had, when it came and
// will be deleted, and whether it is handled or spam. Answers are text from strangers: they are drawn as text, never
// as HTML, and an address in them is never made into a link. No answer goes into the address, storage or a log.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { useApp } from "../../app.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { answerLines, type SubmissionView } from "../../model/forms.js";
import { actorName } from "../../model/review.js";
import { FORMS_KEY, isGoneSubmission, submissionKey, updateSubmissionLists } from "./queries.js";

export interface SubmissionDetailProps {
  formId: string;
  submissionId: string;
  onClose: () => void;
  onHandle: (view: SubmissionView, handled: boolean) => void;
  onDelete: (view: SubmissionView) => void;
  onNotSpam?: (view: SubmissionView) => void;
  busy?: boolean;
}

export function SubmissionDetail({ formId, submissionId, onClose, onHandle, onDelete, onNotSpam, busy = false }: SubmissionDetailProps) {
  const { t, dateTime, relative, languageName } = useI18n();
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
  // Gone meanwhile: the lists and counts are refreshed, and the page says so rather than showing an error.
  useEffect(() => {
    if (!query.isError || !isGoneSubmission(query.error)) return;
    updateSubmissionLists(client, formId, submissionId, null);
    void client.invalidateQueries({ queryKey: FORMS_KEY });
    void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
  }, [client, formId, submissionId, query.isError, query.error]);
  const data = query.data;
  const gone = query.isError && isGoneSubmission(query.error);
  return (
    <section className="panel forms-detail" aria-labelledby="forms-submission-title" data-testid="submission-detail">
      <header className="panel-header">
        <h2 ref={heading} id="forms-submission-title" className="panel-title" tabIndex={-1}>
          {data ? t("forms.detail.from", { when: dateTime(data.receivedAt) }) : t("forms.detail.title")}
        </h2>
        <div className="panel-action">
          <Button size="sm" variant="quiet" icon="close" aria-label={t("forms.detail.close")} onPress={onClose} data-testid="submission-close" />
        </div>
      </header>
      <div className="panel-body forms-detail-body">
        {query.isPending ? (
          <Loading label={t("common.loading")} />
        ) : gone ? (
          <Notice tone="warning" title={t("forms.detail.goneTitle")} testId="submission-gone" role="status">
            <p>{t("forms.detail.goneText")}</p>
          </Notice>
        ) : query.isError ? (
          <ProblemNotice error={query.error} />
        ) : data ? (
          <SubmissionBody data={data} busy={busy} onHandle={onHandle} onDelete={onDelete} onNotSpam={onNotSpam} languageName={languageName} relative={relative} dateTime={dateTime} />
        ) : null}
      </div>
    </section>
  );
}

function SubmissionBody({
  data,
  busy,
  onHandle,
  onDelete,
  onNotSpam,
  languageName,
  relative,
  dateTime,
}: {
  data: SubmissionView;
  busy: boolean;
  onHandle: (view: SubmissionView, handled: boolean) => void;
  onDelete: (view: SubmissionView) => void;
  onNotSpam?: ((view: SubmissionView) => void) | undefined;
  languageName: (code: string) => string;
  relative: (value: string) => string;
  dateTime: (value: string | null | undefined) => string;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  return (
    <>
      <div className="forms-detail-actions" data-testid="submission-actions">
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
      </div>
      <dl className="forms-facts">
        <div>
          <dt>{t("forms.detail.state")}</dt>
          <dd>
            {data.spam ? <Badge tone="danger">{t("forms.state.spam")}</Badge> : null}{" "}
            {data.handled ? <Badge tone="success">{t("forms.state.handled")}</Badge> : <Badge tone="warning">{t("forms.state.unhandled")}</Badge>}
            {data.handled && data.handledBy ? (
              <span className="cell-detail" data-testid="submission-handled-by">
                {t("forms.handledBy", { name: actorName(data.handledBy, i18n), when: dateTime(data.handledAt) })}
              </span>
            ) : null}
          </dd>
        </div>
        <div>
          <dt>{t("forms.detail.received")}</dt>
          <dd>
            {dateTime(data.receivedAt)} <span className="cell-detail">{relative(data.receivedAt)}</span>
          </dd>
        </div>
        <div>
          <dt>{t("forms.detail.language")}</dt>
          <dd>{languageName(data.locale)}</dd>
        </div>
        <div>
          <dt>{t("forms.detail.deletes")}</dt>
          <dd data-testid="submission-delete-at">
            {dateTime(data.deleteAt)} <span className="cell-detail">{relative(data.deleteAt)}</span>
          </dd>
        </div>
      </dl>
      <h3 className="forms-detail-section">{t("forms.detail.answers")}</h3>
      {data.answers.length === 0 ? (
        <p className="muted">{t("forms.detail.noAnswers")}</p>
      ) : (
        <dl className="forms-answers" lang={data.locale}>
          {data.answers.map((answer) => (
            <div key={answer.key} className="forms-answer" data-answer-key={answer.key}>
              <dt className="forms-answer-label">{answer.label || answer.name || answer.key}</dt>
              <dd className="forms-answer-value">
                {answerLines(answer).map((line, i) => (
                  <p key={i} className="forms-answer-text" dir="auto">
                    {line}
                  </p>
                ))}
              </dd>
            </div>
          ))}
        </dl>
      )}
      <h3 className="forms-detail-section">{t("forms.detail.afterSending")}</h3>
      <dl className="forms-facts">
        <div>
          <dt>{t("forms.detail.successMessage")}</dt>
          <dd className="forms-answer-text" dir="auto">
            {data.successMessage || "—"}
          </dd>
        </div>
        {data.successPage ? (
          <div>
            <dt>{t("forms.detail.successPage")}</dt>
            <dd>
              <code className="forms-page-path">{data.successPage}</code>
            </dd>
          </div>
        ) : null}
      </dl>
    </>
  );
}
