import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { managesConnections, managesPeople, useAccess, useApp } from "../app.js";
import { DocumentPage, EmptyDocument, NoAccess, Read } from "../components/DocumentPage.js";
import { Button, ConfirmDialog, Notice, RelativeTime } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { clientHost, connectionKindLabel } from "../model/review.js";

type Connection = AuthoringResult<"connections.list">["items"][number];

/** The apps that act for you (a page of your settings), or for `everyone` (a page of People, with tokens.manage), and revoking them. */
export function Connections({ everyone = false }: { everyone?: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const client = useQueryClient();
  const [problem, setProblem] = useState<unknown>(null);
  const [confirming, setConfirming] = useState<Connection | null>(null);
  // Offered only to those who have the permission (the core decides either way).
  const mayRead = !everyone || access.data === undefined || managesConnections(access.data);
  const list = useQuery({ queryKey: ["connections", everyone], queryFn: () => api.call("connections.list", everyone ? { all: true } : {}), retry: false, enabled: mayRead });
  const revoke = useMutation({
    mutationFn: (connection: string) => api.call("connections.revoke", { connection }),
    onSuccess: async () => {
      setProblem(null);
      await client.invalidateQueries({ queryKey: ["connections"] });
    },
    onError: (error) => setProblem(error),
  });
  const title = everyone ? t("people.tab.connections") : t("settings.tab.connections");
  // People leads back here for whoever may not see them: no step then.
  const trail = everyone ? (managesPeople(access.data) ? [{ label: t("nav.people"), to: "/people" as const }] : []) : [{ label: t("nav.settings"), to: "/settings" as const }];
  if (!mayRead) return <NoAccess title={title} trail={trail} text={t("people.connections.noAccess")} />;
  return (
    <DocumentPage title={title} trail={trail} lede={everyone ? t("connections.introEveryone") : t("connections.intro")} problem={problem}>
      {(everyone ? [] : (access.data?.providerRoles ?? [])).map((from) =>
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
      <Read query={list}>
        {({ items }) =>
          items.length === 0 ? (
            <EmptyDocument icon="link" title={t("connections.none")} />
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
                  {items.map((c: Connection) => (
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
          )
        }
      </Read>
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
    </DocumentPage>
  );
}
