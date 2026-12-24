import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useApp } from "../app.js";
import { describeProblem, type ProblemView } from "../api.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, CheckboxField, ConfirmDialog, EmptyState, Notice, RelativeTime } from "../components/ui.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { clientHost, connectionKindLabel } from "../model/review.js";

type Connection = AuthoringResult<"connections.list">["items"][number];

/** Your connections (everyone's with tokens.manage): the apps you consented to, and revoking them. */
export function Connections() {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const client = useQueryClient();
  useDocumentTitle(t("settings.tab.connections"));
  const [everyone, setEveryone] = useState(false);
  const [problem, setProblem] = useState<ProblemView | null>(null);
  const [confirming, setConfirming] = useState<Connection | null>(null);
  const list = useQuery({ queryKey: ["connections", everyone], queryFn: () => api.call("connections.list", everyone ? { all: true } : {}), retry: false });
  // Everyone's connections need tokens.manage: offered only to those who have it (the core decides either way).
  const mayManage = access.data === undefined || access.data.permissions.includes("tokens.manage");
  const revoke = useMutation({
    mutationFn: (connection: string) => api.call("connections.revoke", { connection }),
    onSuccess: async () => {
      setProblem(null);
      await client.invalidateQueries({ queryKey: ["connections"] });
    },
    onError: (error) => setProblem(describeProblem(error, i18n)),
  });
  return (
    <section className="settings-section-stack" aria-labelledby="connections-heading">
      <div className="section-head">
        <h2 id="connections-heading" className="section-title">
          {t("settings.tab.connections")}
        </h2>
        <p className="section-text">{everyone ? t("connections.introEveryone") : t("connections.intro")}</p>
      </div>
      {mayManage ? (
        <CheckboxField isSelected={everyone} onChange={setEveryone}>
          {t("connections.everyone")}
        </CheckboxField>
      ) : null}
      {(access.data?.providerRoles ?? []).map((from) =>
        // The frame says it already when this session is without them too.
        from.lapsed && access.data?.signInAgain?.some((p) => p.provider === from.provider && (p.removed === true) === (from.removed === true)) ? null : from.removed ? (
          <Notice key={`${from.provider}:removed`} tone="warning" testId="provider-roles-removed">
            <p>{t(from.lapsed ? "roles.removed" : "connections.provider.removed", { provider: from.provider, time: i18n.dateTime(from.countsUntil) })}</p>
          </Notice>
        ) : from.lapsed ? (
          <Notice key={from.provider} tone="warning" title={t("connections.provider.lapsed.title", { provider: from.provider })} testId="provider-roles-lapsed">
            <p>{t("connections.provider.lapsed", { provider: from.provider })}</p>
          </Notice>
        ) : (
          <Notice key={from.provider} tone="info" testId="provider-roles">
            <p>{t("connections.provider.until", { provider: from.provider, time: i18n.dateTime(from.countsUntil) })}</p>
          </Notice>
        ),
      )}
      {problem ? <ProblemNotice problem={problem} /> : null}
      {list.isPending ? (
        <Loading label={t("common.loading")} />
      ) : list.isError ? (
        <ProblemNotice error={list.error} />
      ) : list.data.items.length === 0 ? (
        <div className="card">
          <EmptyState icon="link" title={t("connections.none")} />
        </div>
      ) : (
        <div className="table-card">
          <table className="list">
            <thead>
              <tr>
                <th scope="col">{t("connections.col.app")}</th>
                {everyone ? <th scope="col">{t("connections.col.user")}</th> : null}
                <th scope="col">{t("connections.col.kind")}</th>
                <th scope="col">{t("connections.col.scopes")}</th>
                <th scope="col">{t("connections.col.connected")}</th>
                <th scope="col">{t("connections.col.lastUsed")}</th>
                <th scope="col">
                  <span className="visually-hidden">{t("connections.col.actions")}</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {list.data.items.map((c: Connection) => (
                <tr key={c.id}>
                  <td data-label={t("connections.col.app")}>
                    <span className="cell-title-plain">{c.client}</span>
                    {clientHost(c.clientId) ? <span className="cell-detail">{clientHost(c.clientId)}</span> : null}
                  </td>
                  {everyone ? <td data-label={t("connections.col.user")}>{c.user}</td> : null}
                  <td data-label={t("connections.col.kind")}>{connectionKindLabel(c.kind, i18n)}</td>
                  <td data-label={t("connections.col.scopes")}>
                    {c.scopes.map((scope) => (
                      <code key={scope} className="scope">
                        {scope}
                      </code>
                    ))}
                  </td>
                  <td data-label={t("connections.col.connected")} className="cell-muted">
                    <RelativeTime value={c.createdAt} />
                  </td>
                  <td data-label={t("connections.col.lastUsed")} className="cell-muted">
                    <RelativeTime value={c.lastUsedAt} />
                  </td>
                  <td className="cell-actions">
                    <Button variant="danger" size="sm" isDisabled={revoke.isPending} onPress={() => setConfirming(c)}>
                      {t("connections.revoke")}
                      <span className="visually-hidden"> {c.client}</span>
                    </Button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      <ConfirmDialog
        isOpen={confirming !== null}
        onOpenChange={(open) => (open ? null : setConfirming(null))}
        title={t("connections.confirm.title", { client: confirming?.client ?? "" })}
        confirmLabel={t("connections.revoke")}
        onConfirm={() => {
          if (confirming) revoke.mutate(confirming.id);
        }}
      >
        <p>{t("connections.confirm.text")}</p>
      </ConfirmDialog>
    </section>
  );
}
