// The history of a changeset's review: who wrote in it, and each asking, comment, approval and sending back.
import { useI18n } from "../../i18n/i18n.js";
import { useAdminClient } from "../../app.js";
import { actorName, actorWithClient, authorText, methodLabel, stepLabel, type Review } from "../../model/review.js";

export function ReviewHistory({ review }: { review: Review }) {
  const i18n = useI18n();
  const adminClient = useAdminClient();
  const { t } = i18n;
  const history = review.history ?? [];
  const authors = review.authors ?? [];
  return (
    <section className="review-history" aria-labelledby="history">
      <h2 id="history" className="section-title">
        {t("review.history")}
      </h2>
      {authors.length > 0 ? (
        <p className="section-text">{t("review.writtenBy", { authors: i18n.list(authors.map((a) => authorText(a, actorName(a, i18n), i18n))) })}</p>
      ) : null}
      {history.length === 0 ? (
        <p className="muted">{t("review.noSteps")}</p>
      ) : (
        <ol className="history">
          {history.map((step, i) => {
            const method = methodLabel(step.method, i18n);
            return (
              <li key={i} className={`step step-${step.kind}`}>
                <span className="history-dot" aria-hidden="true" />
                <div className="history-body">
                  <p>
                    <strong>{stepLabel(step.kind, i18n)}</strong>{" "}
                    {t("review.by", { who: actorWithClient(step.by, i18n, adminClient) })}
                    {method ? ` ${method}` : ""}
                  </p>
                  <p className="history-time">
                    <time dateTime={step.at}>{i18n.dateTime(step.at)}</time>
                  </p>
                  {step.comment ? <blockquote>{step.comment}</blockquote> : null}
                </div>
              </li>
            );
          })}
        </ol>
      )}
    </section>
  );
}
