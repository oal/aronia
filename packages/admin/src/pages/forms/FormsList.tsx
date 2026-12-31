// The Forms section's list (docs/spec/13-admin.md#forms): one compact row for each form, with the unhandled count
// standing out and the total muted. A row opens the form's inbox, and Edit form is its second action. Only on a host
// with the forms package (`showsForms`).
import { Link } from "@tanstack/react-router";
import { showsForms, useAccess, useSite } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { DocumentPage, EmptyDocument } from "../../components/DocumentPage.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Badge, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { unhandledFirst } from "../../model/forms.js";
import { siteLabelOf } from "../../model/site.js";
import { useFormsList } from "./queries.js";

export function FormsListPage() {
  const { t } = useI18n();
  const access = useAccess();
  if (access.isPending) return <Loading label={t("common.loading")} />;
  if (!showsForms(access.data)) return <NotFound />;
  return <FormsList />;
}

function FormsList() {
  const { t, lang, number } = useI18n();
  const { sites, ready } = useSite();
  const list = useFormsList();
  const items = list.data?.items ?? [];
  const sorted = unhandledFirst(items);
  const severalSites = new Set(items.map((item) => item.site).filter((site) => site !== null)).size > 1;
  const anyClosed = items.some((item) => item.access === "none");
  return (
    <DocumentPage title={t("nav.forms")} lede={t("forms.lede")}>
      <div className="forms-list-page">
        {anyClosed ? (
          <Notice tone="info" title={t("forms.closed.title")} testId="forms-closed-note">
            <p>{t("forms.closed.text")}</p>
          </Notice>
        ) : null}
        {list.data === undefined ? (
          list.isPending ? (
            <Loading label={t("common.loading")} />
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
            const title = item.title || t("entry.untitled");
            const site = item.site !== null && ready ? sites.find((s) => s.id === item.site) : undefined;
            const siteName = item.site !== null && ready ? siteLabelOf(sites, item.site, lang) : null;
            const content = (
              <>
                <span className="forms-form-open-text">
                  <span className="forms-form-titles">
                    <span className="forms-form-title">{title}</span>
                    {severalSites && siteName !== null ? (
                      <span className="forms-form-site">
                        {site !== undefined ? <SiteMark site={site} label={siteName} size="chip" /> : null}
                        {siteName}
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
                          <strong className="forms-unhandled-number">{number(item.unhandled)}</strong> <span>{t("forms.unhandledLabel", { count: item.unhandled })}</span>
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
                  <Link to="/forms/$form" params={{ form: item.id }} className="history-pick forms-form-open" data-testid={`form-open-${item.id}`}>
                    {content}
                  </Link>
                )}
                {item.deleted ? null : (
                  <Link
                    to="/entries/$id"
                    params={{ id: item.id }}
                    search={{}}
                    className="button button-secondary button-sm forms-form-edit"
                    aria-label={t("forms.editFor", { title })}
                    data-testid={`form-edit-${item.id}`}
                  >
                    <Icon name="pencil" />
                    {t("forms.edit")}
                  </Link>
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
