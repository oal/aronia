// The Forms section's list (docs/spec/13-admin.md#forms): one compact row for each form, with the unhandled count
// standing out and the total muted. A row opens the form's inbox, and Edit form is its second action.
import { Badge, DocumentPage, EmptyDocument, EntryLink, Loading, Notice, ProblemNotice, SectionLink, SiteName, useFormats } from "@aronia-cms/admin-extensions";
import { unhandledFirst } from "../../model/forms.js";
import styles from "./Forms.module.css";
import { useFormsText } from "./messages.js";
import { useFormsList } from "./queries.js";

export function FormsListPage() {
  const t = useFormsText();
  const formats = useFormats();
  const list = useFormsList();
  const items = list.data?.items ?? [];
  const sorted = unhandledFirst(items);
  const severalSites = new Set(items.map((item) => item.site).filter((site) => site !== null)).size > 1;
  const anyClosed = items.some((item) => item.access === "none");
  return (
    <DocumentPage title={t("forms.title")} description={t("forms.lede")}>
      <div className={`forms-list-page ${styles.page}`}>
        {anyClosed ? (
          <Notice tone="info" title={t("forms.closed.title")} testId="forms-closed-note">
            <p>{t("forms.closed.text")}</p>
          </Notice>
        ) : null}
        {list.data === undefined ? (
          list.isPending ? (
            <Loading label={t("forms.common.loading")} />
          ) : (
            <ProblemNotice error={list.error} />
          )
        ) : (
          <>
            {list.isError ? <ProblemNotice error={list.error} /> : null}
            {items.length === 0 ? (
              <EmptyDocument icon="inbox" title={t("forms.list.emptyTitle")}>
                {t("forms.list.emptyText")}
              </EmptyDocument>
            ) : (
              <ul className="history-list forms-list" data-testid="forms-list">
                {sorted.map((item) => {
                  const title = item.title || t("forms.common.untitled");
                  const content = (
                    <>
                      <span className="forms-form-open-text">
                        <span className="forms-form-titles">
                          <span className="forms-form-title">{title}</span>
                          {severalSites ? (
                            <span className="forms-form-site">
                              <SiteName site={item.site} />
                            </span>
                          ) : null}
                        </span>
                        <span className="forms-form-counts">
                          {item.submissions === null || item.unhandled === null || item.spam === null ? (
                            <span className="muted" data-testid="forms-counts-hidden">
                              {t("forms.countsHidden")}
                            </span>
                          ) : (
                            <>
                              <span className="forms-form-unhandled" data-testid="forms-unhandled">
                                <strong className="forms-unhandled-number">{formats.number(item.unhandled)}</strong> <span>{t("forms.unhandledLabel", { count: item.unhandled })}</span>
                              </span>
                              <span className="forms-form-total muted" data-testid="forms-submissions">
                                {t("forms.submissionsWord", { count: item.submissions })}
                              </span>
                              {item.spam > 0 ? (
                                <span className="forms-form-spam muted" data-testid="forms-spam">
                                  {t("forms.spamWord", { count: item.spam })}
                                </span>
                              ) : null}
                            </>
                          )}
                        </span>
                      </span>
                      <span className="forms-form-state">
                        {item.deleted ? <Badge tone="warning">{t("forms.deleted")}</Badge> : item.live ? <Badge tone="success">{t("forms.live")}</Badge> : <Badge>{t("forms.notLive")}</Badge>}
                      </span>
                    </>
                  );
                  return (
                    <li key={item.id} className="history-item forms-form-item" data-testid="form-row" data-form={item.id}>
                      {item.access === "none" ? (
                        <div className="history-pick forms-form-open" data-testid={`form-open-${item.id}`}>
                          {content}
                        </div>
                      ) : (
                        <SectionLink path={[item.id]} className="history-pick forms-form-open" data-testid={`form-open-${item.id}`}>
                          {content}
                        </SectionLink>
                      )}
                      {item.deleted ? null : (
                        <EntryLink
                          id={item.id}
                          variant="secondary"
                          size="sm"
                          icon="pencil"
                          className="forms-form-edit"
                          aria-label={t("forms.editFor", { title })}
                          data-testid={`form-edit-${item.id}`}
                        >
                          {t("forms.edit")}
                        </EntryLink>
                      )}
                    </li>
                  );
                })}
              </ul>
            )}
          </>
        )}
      </div>
    </DocumentPage>
  );
}
