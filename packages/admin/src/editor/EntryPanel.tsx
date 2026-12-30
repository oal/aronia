// The drawer's Details tab: the entry's languages and their status, who has it open, its last edit, when it comes off the site, and its address.
import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useAdminClient, useApp } from "../app.js";
import { EntryStatusBadge, RelativeTime } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { endTimes } from "../model/publishUntil.js";
import { actorName } from "../model/review.js";
import { holderName, type Lease } from "./lease.js";
import type { LocaleStatus } from "./locales.js";
import type { EditorTarget, Entry } from "./session.js";

export function EntryPanel({ entry, target, statuses, others }: { entry: Entry["sys"]; target: EditorTarget; statuses: readonly LocaleStatus[]; others: readonly Lease[] }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const adminClient = useAdminClient();
  const ends = endTimes(entry, target.locale);
  const failed = entry.publishUntilFailed;
  const present = statuses.filter((s) => s.status !== null);
  const events = useQuery({
    queryKey: ["editor-last-edit", target.entry, entry.revision],
    queryFn: () => api.call("entries.events", { entry: target.entry, limit: 10 }),
  });
  const lastEdit = events.data?.items.find((e) => e.type === "entry.draftSaved" || e.type === "entry.published" || e.type === "entry.created");
  return (
    <section className="panel editor-entry" aria-labelledby="editor-entry-title">
      <header className="panel-header">
        <h2 id="editor-entry-title" className="panel-title">
          {t("editor.entry")}
        </h2>
      </header>
      <div className="panel-body">
        <dl className="facts">
          {present.length > 0 ? (
            <div>
              <dt>{t("editor.locales")}</dt>
              <dd>
                <ul className="locale-list">
                  {present.map(({ locale, status }) => {
                    const current = locale === target.locale;
                    return (
                      <li key={locale}>
                        <Link
                          to="/entries/$id"
                          params={{ id: target.entry }}
                          search={{ locale, ...(target.changeset ? { changeset: target.changeset } : {}) }}
                          aria-current={current ? "page" : undefined}
                          className={`locale-link${current ? " locale-link-current" : ""}`}
                        >
                          {i18n.languageName(locale)}
                        </Link>
                        {status && status !== "unknown" ? <EntryStatusBadge status={status} /> : null}
                      </li>
                    );
                  })}
                </ul>
              </dd>
            </div>
          ) : (
            <div>
              <dt>{t("editor.status")}</dt>
              <dd>
                <EntryStatusBadge status={entry.status} />
              </dd>
            </div>
          )}
          <div>
            <dt>{t("editor.openNow")}</dt>
            <dd data-testid="open-now">{others.length > 0 ? i18n.list(others.map((l) => holderName(l, t, adminClient))) : t("editor.onlyYou")}</dd>
          </div>
          <div>
            <dt>{t("editor.lastEdit")}</dt>
            <dd>
              {lastEdit ? (
                <>
                  {actorName(lastEdit.actor, i18n)}, <RelativeTime value={lastEdit.at} />
                </>
              ) : (
                <RelativeTime value={entry.updatedAt} />
              )}
            </dd>
          </div>
          {entry.publishedAt ? (
            <div>
              <dt>{t("editor.published")}</dt>
              <dd>
                <RelativeTime value={entry.publishedAt} />
              </dd>
            </div>
          ) : null}
          {ends.length > 0 ? (
            <div data-testid="publish-until">
              <dt>{t("publishUntil.label")}</dt>
              <dd>
                {ends.map((end) => (
                  <p key={end.locale ?? ""}>{end.locale === null ? i18n.dateTime(end.at) : t("publishUntil.locale", { language: i18n.languageName(end.locale), when: i18n.dateTime(end.at) })}</p>
                ))}
                {entry.publishUntilChanged ? <p className="muted">{t("publishUntil.inChangeset")}</p> : null}
                {failed ? <p className="publish-until-failed">{t("publishUntil.failed", { problem: String(failed["detail"] ?? failed["title"] ?? t("publishUntil.failed.unknown")) })}</p> : null}
              </dd>
            </div>
          ) : null}
          {entry.address ? (
            <div>
              <dt>{t("editor.url")}</dt>
              <dd className="mono">{entry.address}</dd>
            </div>
          ) : null}
        </dl>
      </div>
    </section>
  );
}
