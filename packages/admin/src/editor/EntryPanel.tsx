// The drawer's Details tab: the entry's languages and their status, who has it open, its last edit, when it comes off the site, and its address.
import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useAdminClient, useApp } from "../app.js";
import { EntryStatusBadge, RelativeTime } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { actorName } from "../model/review.js";
import type { Failed } from "../model/endTime.js";
import type { EndTime } from "../model/publishUntil.js";
import type { EndAsk } from "./endTime/EndTimeDialog.js";
import { EndTimes } from "./endTime/EndTimes.js";
import { holderName, type Lease } from "./lease.js";
import type { LocaleStatus } from "./locales.js";
import type { EditorTarget, Entry } from "./session.js";
import type { SentWork } from "./WaitingForApproval.js";

/**
 * `ends`: when it is taken off the site, `failures` the times that passed without it, `sent` the requests on their way, which may
 * change it; `onEnd` changes it here, null where the person may not.
 */
export function EntryPanel({ entry, target, statuses, others, ends, failures = [], sent = [], onEnd }: { entry: Entry["sys"]; target: EditorTarget; statuses: readonly LocaleStatus[]; others: readonly Lease[]; ends: readonly EndTime[]; failures?: readonly Failed[]; sent?: readonly SentWork[]; onEnd: ((ask: EndAsk) => void) | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const adminClient = useAdminClient();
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
          <EndTimes sys={entry} ends={ends} failures={failures} sent={sent} isLive={entry.status !== "unpublished" || target.changeset !== null} onEnd={onEnd} />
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
