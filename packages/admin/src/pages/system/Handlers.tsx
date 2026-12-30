// System › Event handlers (docs/spec/13-admin.md#system): each handler's lag, its parked events and the event it
// waits on; Replay (all, or one parked event), Skip (confirmed against the dry run's token) and Forget for a handler
// the host no longer declares.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useApp } from "../../app.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { confirmed, dryRun } from "../../confirmation.js";
import { Badge, Button, EmptyState, Notice, RelativeTime } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { NoTabAccess } from "./System.js";
import { SystemDialog } from "./Webhooks.js";

export type Handler = AuthoringResult<"handlers.list">["items"][number];
export type HandlerFailure = AuthoringResult<"handlers.failures">["items"][number];

type Action = { kind: "skip"; handler: Handler } | { kind: "forget"; handler: Handler };

export function HandlersPage() {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const client = useQueryClient();
  useDocumentTitle(t("system.tab.handlers"));
  const list = useQuery({ queryKey: ["handlers"], queryFn: () => api.call("handlers.list"), retry: false, refetchInterval: 10_000 });
  const parked = useQuery({ queryKey: ["handlers", "parked"], queryFn: () => api.call("handlers.failures", { state: "parked", limit: 200 }), retry: false, refetchInterval: 10_000 });
  const [action, setAction] = useState<Action | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [done, setDone] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  if (access.data !== undefined && !access.data.permissions.includes("handlers.manage")) return <NoTabAccess />;
  const refresh = () => client.invalidateQueries({ queryKey: ["handlers"] });
  const replay = (handler: string, event?: string) => {
    setBusy(event ?? handler);
    setProblem(null);
    setDone(null);
    api
      .call("handlers.replay", { handler, ...(event ? { event } : {}) })
      .then(async (r) => {
        setDone(t("handlers.replaying", { handler, count: r.replaying }));
        await refresh();
      })
      .catch((err: unknown) => setProblem(err))
      .finally(() => setBusy(null));
  };
  return (
    <section className="system-tab" aria-labelledby="handlers-heading">
      <h2 id="handlers-heading" className="section-title">
        {t("system.tab.handlers")}
      </h2>
      <p className="section-text">{t("handlers.lede")}</p>
      <div className="visually-hidden" role="status" aria-live="polite">
        {done ?? ""}
      </div>
      {done ? (
        <Notice tone="success" testId="handlers-done">
          <p>{done}</p>
        </Notice>
      ) : null}
      {problem ? <ProblemNotice error={problem} /> : null}
      {list.isPending ? (
        <Loading label={t("common.loading")} />
      ) : list.isError ? (
        <ProblemNotice error={list.error} />
      ) : (
        <>
          {list.data.restored ? (
            <Notice tone="warning" title={t("handlers.restoredTitle")} testId="handlers-restored">
              <p>{t("handlers.restoredText")}</p>
            </Notice>
          ) : null}
          {!list.data.runnerOn ? (
            <Notice tone="info" title={t("handlers.runnerOffTitle")} testId="handlers-runner-off">
              <p>{t("handlers.runnerOffText")}</p>
            </Notice>
          ) : null}
          {list.data.items.length === 0 ? (
            <div className="card">
              <EmptyState icon="bolt" title={t("handlers.empty")}>
                {t("handlers.emptyText")}
              </EmptyState>
            </div>
          ) : (
            <ul className="handler-list" data-testid="handler-list">
              {list.data.items.map((h) => (
                <li key={h.name} className="card handler-card" data-handler={h.name}>
                  <HandlerCard
                    handler={h}
                    parked={(parked.data?.items ?? []).filter((f) => f.handler === h.name)}
                    busy={busy}
                    onReplay={replay}
                    onSkip={() => {
                      setDone(null);
                      setAction({ kind: "skip", handler: h });
                    }}
                    onForget={() => {
                      setDone(null);
                      setAction({ kind: "forget", handler: h });
                    }}
                  />
                </li>
              ))}
            </ul>
          )}
        </>
      )}
      <HandlerActionDialog
        action={action}
        onClose={() => setAction(null)}
        onDone={(message) => {
          setAction(null);
          setDone(message);
          void refresh();
        }}
      />
    </section>
  );
}

/** How often a handler failed on an event, or that its last attempt only waited for another operation (the `reason`). */
function Attempted({ failure }: { failure: HandlerFailure }) {
  const { t } = useI18n();
  if (!failure.reason) return <>{t("webhooks.attempts", { count: failure.attempts })}</>;
  return (
    <>
      {t("handlers.waited")}
      {failure.attempts > 0 ? ` · ${t("handlers.failedTimes", { count: failure.attempts })}` : null}
    </>
  );
}

/** One handler: its state, lag and filters, the event it waits on, and its parked events with Replay. */
export function HandlerCard({
  handler: h,
  parked,
  busy,
  onReplay,
  onSkip,
  onForget,
}: {
  handler: Handler;
  parked: readonly HandlerFailure[];
  busy: string | null;
  onReplay: (handler: string, event?: string) => void;
  onSkip: () => void;
  onForget: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const headingId = `handler-${h.name.replace(/[^a-zA-Z0-9_-]/g, "-")}`;
  return (
    <article aria-labelledby={headingId}>
      <div className="section-head-row">
        <h3 className="handler-name" id={headingId}>
          <code>{h.name}</code>{" "}
          {!h.declared ? (
            <Badge tone="neutral">{t("handlers.undeclared")}</Badge>
          ) : h.waitingOn ? (
            <Badge tone="danger">{h.waitingOn.reason ? t("handlers.waitingOperation") : t("handlers.waiting")}</Badge>
          ) : h.pending > 0 ? (
            <Badge tone="accent">{t("handlers.behind")}</Badge>
          ) : (
            <Badge tone="success">{t("handlers.upToDate")}</Badge>
          )}
        </h3>
        <div className="section-actions">
          {h.waitingOn ? (
            <Button size="sm" variant="danger" onPress={onSkip} aria-label={t("handlers.skipFor", { handler: h.name })} data-testid="handler-skip">
              {t("handlers.skip")}
            </Button>
          ) : null}
          {h.parked > 0 && h.declared ? (
            <Button size="sm" icon="reload" onPress={() => onReplay(h.name)} isDisabled={busy !== null} aria-label={t("handlers.replayAllFor", { handler: h.name })} data-testid="handler-replay-all">
              {t("handlers.replayAll")}
            </Button>
          ) : null}
          {!h.declared ? (
            <Button size="sm" variant="danger" icon="trash" onPress={onForget} aria-label={t("handlers.forgetFor", { handler: h.name })} data-testid="handler-forget">
              {t("handlers.forget")}
            </Button>
          ) : null}
        </div>
      </div>
      {h.description ? <p className="section-text">{h.description}</p> : null}
      <dl className="facts">
        <div>
          <dt>{t("webhooks.col.events")}</dt>
          <dd>{h.events.length > 0 ? i18n.list(h.events) : "—"}</dd>
        </div>
        {h.declared ? (
          <div>
            <dt>{t("handlers.kinds")}</dt>
            <dd>{h.kinds.length > 0 ? i18n.list(h.kinds) : "—"}</dd>
          </div>
        ) : null}
        <div>
          <dt>{t("handlers.lag")}</dt>
          <dd>
            {h.pending > 0 ? (
              <>
                {t("handlers.pending", { count: h.pending })}
                {h.oldestPendingAt ? (
                  <span className="cell-detail">
                    {t("handlers.oldest")} <RelativeTime value={h.oldestPendingAt} />
                  </span>
                ) : null}
              </>
            ) : (
              t("handlers.noLag")
            )}
          </dd>
        </div>
        {h.onFailure ? (
          <div>
            <dt>{t("handlers.onFailure")}</dt>
            <dd>{h.onFailure === "block" ? t("handlers.onFailure.block") : t("handlers.onFailure.park")}</dd>
          </div>
        ) : null}
        {h.retrying > 0 || h.replaying > 0 ? (
          <div>
            <dt>{t("handlers.failing")}</dt>
            <dd>{t("handlers.retryingReplaying", { retrying: h.retrying, replaying: h.replaying })}</dd>
          </div>
        ) : null}
      </dl>
      {h.waitingOn ? (
        <Notice tone="danger" title={t("handlers.waitingTitle", { type: h.waitingOn.eventType })} testId="handler-waiting">
          <p className="run-error">{h.waitingOn.error}</p>
          <p className="notice-hint">
            <Attempted failure={h.waitingOn} />
            {h.waitingOn.nextAttemptAt ? (
              <>
                {" · "}
                {t("handlers.nextAttempt")} <RelativeTime value={h.waitingOn.nextAttemptAt} />
              </>
            ) : null}
          </p>
        </Notice>
      ) : null}
      {parked.length > 0 ? (
        <div className="table-card handler-parked">
          <table className="list system-table" data-testid="parked-list">
            <caption className="table-caption">{t("handlers.parkedCaption", { count: h.parked })}</caption>
            <thead>
              <tr>
                <th scope="col">{t("handlers.col.event")}</th>
                <th scope="col">{t("handlers.col.error")}</th>
                <th scope="col">
                  <span className="visually-hidden">{t("webhooks.col.actions")}</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {parked.map((f) => (
                <tr key={f.event} data-event={f.event}>
                  <th scope="row">
                    <span className="cell-title-plain">{f.eventType}</span>
                    <span className="cell-detail">
                      <RelativeTime value={f.lastFailedAt} /> · <Attempted failure={f} />
                    </span>
                  </th>
                  <td data-label={t("handlers.col.error")} className="cell-muted run-error">
                    {f.error}
                  </td>
                  <td className="cell-actions">
                    {h.declared ? (
                      <Button size="sm" icon="reload" onPress={() => onReplay(h.name, f.event)} isDisabled={busy !== null} aria-label={t("handlers.replayFor", { type: f.eventType, handler: h.name })} data-testid="handler-replay">
                        {t("handlers.replay")}
                      </Button>
                    ) : null}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : null}
    </article>
  );
}

/**
 * Skip and Forget. Skip asks the core first (a dry run): what it says the handler moves past is shown, and the run
 * carries the dry run's confirm token, so it skips that event and no other.
 */
export function HandlerActionDialog({ action, onClose, onDone }: { action: Action | null; onClose: () => void; onDone: (message: string) => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const [dry, setDry] = useState<{ token: string | null; skipped: HandlerFailure | null } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    if (action === null) return;
    let live = true;
    setDry(null);
    setError(null);
    const run: Promise<{ skipped: HandlerFailure | null; token: string | null }> =
      action.kind === "skip"
        ? dryRun(api, "handlers.skip", { handler: action.handler.name }).then(({ result, token }) => ({ skipped: result.skipped, token }))
        : api.call("handlers.forget", { handler: action.handler.name }, { dryRun: true }).then(() => ({ skipped: null, token: null }));
    run
      .then(({ skipped, token }) => live && setDry({ token, skipped }))
      .catch((err: unknown) => live && setError(err));
    return () => {
      live = false;
    };
  }, [action?.kind, action?.handler.name]);
  if (action === null) return <SystemDialog isOpen={false} onClose={onClose} busy={false} testId="handler-dialog" title="" actions={null}>{null}</SystemDialog>;
  const name = action.handler.name;
  const confirm = () => {
    setBusy(true);
    setError(null);
    const call: Promise<string> =
      action.kind === "skip"
        ? api.call("handlers.skip", { handler: name }, confirmed(dry?.token)).then((r) => t("handlers.skipped", { handler: name, type: r.skipped.eventType }))
        : api.call("handlers.forget", { handler: name }).then(() => t("handlers.forgotten", { handler: name }));
    call
      .then(onDone)
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  return (
    <SystemDialog
      isOpen
      alert
      onClose={onClose}
      busy={busy}
      testId="handler-dialog"
      title={action.kind === "skip" ? t("handlers.skipTitle", { handler: name }) : t("handlers.forgetTitle", { handler: name })}
      actions={
        <>
          <Button onPress={onClose} isDisabled={busy}>
            {t("common.cancel")}
          </Button>
          <Button variant="danger" onPress={confirm} isDisabled={busy || dry === null} data-testid="handler-confirm">
            {action.kind === "skip" ? t("handlers.skip") : t("handlers.forget")}
          </Button>
        </>
      }
    >
      {action.kind === "skip" ? (
        dry?.skipped ? (
          <>
            <p>
              {dry.skipped.reason ? (
                <>
                  {t("handlers.skipWaitText", { type: dry.skipped.eventType })}
                  {dry.skipped.attempts > 0 ? ` ${t("handlers.skipWaitFailed", { count: dry.skipped.attempts })}` : null}
                </>
              ) : (
                t("handlers.skipText", { type: dry.skipped.eventType, count: dry.skipped.attempts })
              )}
            </p>
            <p className="run-error">{dry.skipped.error}</p>
            <p className="field-description">{t("handlers.skipHint")}</p>
          </>
        ) : error ? null : (
          <Loading label={t("common.loading")} />
        )
      ) : (
        <p>{t("handlers.forgetText")}</p>
      )}
      {error ? <ProblemNotice error={error} /> : null}
    </SystemDialog>
  );
}
