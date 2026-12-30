// The Forms section's list (docs/spec/13-admin.md#forms): each form with how many submissions are not handled yet,
// a link to its inbox for whoever may read submissions, and a link to the form in the ordinary editor. Only on a host
// with the forms package (`showsForms`).
import { Link } from "@tanstack/react-router";
import { showsForms, useAccess, useSite } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Badge, EmptyState, Notice, PageHeader } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import type { FormItem } from "../../model/forms.js";
import { siteLabelOf } from "../../model/site.js";
import { useFormsList } from "./queries.js";

export function FormsListPage() {
  const { t } = useI18n();
  const access = useAccess();
  if (access.isPending) return <Loading label={t("common.loading")} />;
  if (!showsForms(access.data)) return <NotFound />;
  return <FormsList />;
}

/** How many submissions a form has: waiting, all not in spam, and in spam (null outside the person's access). */
export function FormCounts({ item }: { item: FormItem }) {
  const { t } = useI18n();
  if (item.submissions === null || item.unhandled === null || item.spam === null) {
    return (
      <p className="forms-counts forms-counts-hidden" data-testid="forms-counts-hidden">
        {t("forms.countsHidden")}
      </p>
    );
  }
  return (
    <ul className="forms-counts" aria-label={t("forms.counts")}>
      <li className="forms-count" data-testid="forms-unhandled">
        {item.unhandled > 0 ? <span className="forms-count-waiting" aria-hidden="true" /> : null}
        {t("forms.unhandledWord", { count: item.unhandled })}
      </li>
      <li className="forms-count" data-testid="forms-submissions">
        {t("forms.submissionsWord", { count: item.submissions })}
      </li>
      <li className="forms-count" data-testid="forms-spam">
        {t("forms.spamWord", { count: item.spam })}
      </li>
    </ul>
  );
}

function FormsList() {
  const { t, lang } = useI18n();
  useDocumentTitle(t("nav.forms"));
  const { sites, ready } = useSite();
  const list = useFormsList();
  const items = list.data?.items ?? [];
  const anyClosed = items.some((item) => item.access === "none");
  return (
    <div className="forms-list-page">
      <PageHeader title={t("nav.forms")} lede={t("forms.lede")} />
      {anyClosed ? (
        <Notice tone="info" title={t("forms.closed.title")} testId="forms-closed-note">
          <p>{t("forms.closed.text")}</p>
        </Notice>
      ) : null}
      {list.isPending ? (
        <Loading label={t("common.loading")} />
      ) : list.isError ? (
        <ProblemNotice error={list.error} />
      ) : items.length === 0 ? (
        <div className="card">
          <EmptyState icon="inbox" title={t("forms.list.emptyTitle")}>
            {t("forms.list.emptyText")}
          </EmptyState>
        </div>
      ) : (
        <ul className="forms-list" data-testid="forms-list">
          {items.map((item) => {
            const title = item.title || t("entry.untitled");
            const site = item.site !== null && ready ? sites.find((s) => s.id === item.site) : undefined;
            const siteName = item.site !== null && ready ? siteLabelOf(sites, item.site, lang) : null;
            return (
              <li key={item.id} className="card forms-form" data-testid="form-row" data-form={item.id}>
                <div className="forms-form-head">
                  <div className="forms-form-title-wrap">
                    <h2 className="forms-form-title">
                      {item.access === "none" ? <span>{title}</span> : (
                        <Link to="/forms/$form" params={{ form: item.id }} className="cell-title">
                          {title}
                        </Link>
                      )}
                    </h2>
                    <div className="forms-form-meta">
                      {siteName !== null ? (
                        <span className="forms-form-site">
                          {site !== undefined ? <SiteMark site={site} label={siteName} size="chip" /> : null}
                          {siteName}
                        </span>
                      ) : null}
                      {item.live ? <Badge tone="success">{t("forms.live")}</Badge> : <Badge>{t("forms.notLive")}</Badge>}
                      {item.deleted ? <Badge tone="warning">{t("forms.deleted")}</Badge> : null}
                    </div>
                  </div>
                  {(item.access !== "none" || !item.deleted) && (
                    <div className="forms-form-actions">
                      {item.access === "none" ? null : (
                        <Link to="/forms/$form" params={{ form: item.id }} className="button button-secondary button-sm" aria-label={t("forms.openFor", { title })}>
                          <Icon name="inbox" />
                          {t("forms.openInbox")}
                        </Link>
                      )}
                      {item.deleted ? null : (
                        <Link to="/entries/$id" params={{ id: item.id }} search={{}} className="button button-secondary button-sm" aria-label={t("forms.editFor", { title })}>
                          <Icon name="pencil" />
                          {t("forms.edit")}
                        </Link>
                      )}
                    </div>
                  )}
                </div>
                <FormCounts item={item} />
                {item.deleted ? (
                  <p className="forms-form-note" data-testid="form-deleted-note">
                    {t("forms.deletedNote")}
                  </p>
                ) : null}
                {item.access === "none" ? (
                  <p className="forms-form-note forms-form-closed" data-testid="form-inbox-closed">
                    {t("forms.inboxClosed")}
                  </p>
                ) : null}
                {item.access === "locales" ? (
                  <p className="forms-form-note" data-testid="form-locales-limited">
                    {t("forms.someLanguages")}
                  </p>
                ) : null}
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}
