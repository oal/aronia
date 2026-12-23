// System › Webhooks (docs/spec/13-admin.md#system): the list, a webhook's page with its deliveries (redeliver one) and
// "Send test", and the form that creates and edits one, checked by the core's dry run as the person types. The secret
// shows once, when it is made; header values never. Webhooks from configuration are read only.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useId, useMemo, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringInput, AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useApp } from "../../app.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, CheckboxField, ConfirmDialog, EmptyState, Notice, RelativeTime, TextAreaField, TextInputField, type Tone } from "../../components/ui.js";
import { useDocumentTitle, useI18n, type I18n } from "../../i18n/i18n.js";
import { actorName } from "../../model/review.js";
import { NoTabAccess } from "./System.js";

export type Webhook = AuthoringResult<"webhooks.list">["items"][number];
export type Delivery = AuthoringResult<"webhooks.deliveries">["items"][number];
export type EventType = AuthoringResult<"events.types">["items"][number];

/** A webhook's state in words and a tone: disabled, failing since when, or enabled. */
export function webhookState(webhook: Pick<Webhook, "enabled" | "failingSince">, i18n: Pick<I18n, "t">): { label: string; tone: Tone } {
  if (!webhook.enabled) return { label: i18n.t("webhooks.state.disabled"), tone: "danger" };
  if (webhook.failingSince) return { label: i18n.t("webhooks.state.failing"), tone: "warning" };
  return { label: i18n.t("webhooks.state.enabled"), tone: "success" };
}

const DELIVERY_TONES: { [state: string]: Tone } = { pending: "accent", sending: "accent", succeeded: "success", dead: "danger" };

/** A delivery's state in words. */
export function deliveryState(state: string, { t }: Pick<I18n, "t">): string {
  switch (state) {
    case "pending":
      return t("webhooks.delivery.pending");
    case "sending":
      return t("webhooks.delivery.sending");
    case "succeeded":
      return t("webhooks.delivery.succeeded");
    case "dead":
      return t("webhooks.delivery.dead");
    default:
      return state;
  }
}

/** The events a webhook gets, in words: "Every event", or the patterns as they are. */
function eventsText(webhook: Pick<Webhook, "kind" | "events">, i18n: Pick<I18n, "t" | "list">): string {
  if (webhook.kind === "revalidate") return i18n.t("webhooks.kind.revalidateEvents");
  if (webhook.events.includes("*")) return i18n.t("webhooks.events.every");
  return i18n.list(webhook.events);
}

export function WebhooksPage() {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  useDocumentTitle(t("system.tab.webhooks"));
  const [creating, setCreating] = useState(false);
  const [created, setCreated] = useState<{ id: string; name: string; secret: string } | null>(null);
  const navigate = useNavigate();
  const list = useQuery({ queryKey: ["webhooks"], queryFn: () => api.call("webhooks.list"), retry: false });
  if (access.data !== undefined && !access.data.permissions.includes("webhooks.manage")) return <NoTabAccess />;
  return (
    <section className="system-tab" aria-labelledby="webhooks-heading">
      <div className="section-head-row">
        <h2 id="webhooks-heading" className="section-title">
          {t("system.tab.webhooks")}
        </h2>
        <Button variant="primary" icon="plus" onPress={() => setCreating(true)} data-testid="webhook-new">
          {t("webhooks.new")}
        </Button>
      </div>
      <p className="section-text">{t("webhooks.lede")}</p>
      {list.isPending ? (
        <Loading label={t("common.loading")} />
      ) : list.isError ? (
        <ProblemNotice error={list.error} />
      ) : list.data.items.length === 0 ? (
        <div className="card">
          <EmptyState icon="link" title={t("webhooks.empty")}>
            {t("webhooks.emptyText")}
          </EmptyState>
        </div>
      ) : (
        <div className="table-card">
          <table className="list system-table" data-testid="webhook-list">
            <caption className="visually-hidden">{t("webhooks.caption")}</caption>
            <thead>
              <tr>
                <th scope="col">{t("webhooks.col.name")}</th>
                <th scope="col">{t("webhooks.col.url")}</th>
                <th scope="col">{t("webhooks.col.events")}</th>
                <th scope="col">{t("webhooks.col.state")}</th>
              </tr>
            </thead>
            <tbody>
              {list.data.items.map((webhook) => {
                const state = webhookState(webhook, i18n);
                return (
                  <tr key={webhook.id} data-webhook={webhook.name}>
                    <th scope="row">
                      <Link to="/system/webhooks/$id" params={{ id: webhook.id }} className="cell-title">
                        {webhook.name}
                      </Link>
                      <span className="cell-detail">
                        {webhook.kind === "revalidate" ? t("webhooks.kind.revalidate") : t("webhooks.kind.events")}
                        {webhook.source === "config" ? ` · ${t("webhooks.fromConfig")}` : ""}
                        {webhook.include ? ` · ${t("webhooks.withDocuments")}` : ""}
                      </span>
                    </th>
                    <td data-label={t("webhooks.col.url")} className="cell-muted cell-url">
                      {webhook.url}
                    </td>
                    <td data-label={t("webhooks.col.events")} className="cell-muted">
                      {eventsText(webhook, i18n)}
                    </td>
                    <td data-label={t("webhooks.col.state")}>
                      <Badge tone={state.tone}>{state.label}</Badge>
                      {webhook.failingSince && webhook.enabled ? (
                        <span className="cell-detail">
                          {t("webhooks.failingSince")} <RelativeTime value={webhook.failingSince} />
                        </span>
                      ) : null}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      )}
      <WebhookDialog
        isOpen={creating}
        webhook={null}
        onClose={() => setCreating(false)}
        onSaved={(saved, secret) => {
          setCreating(false);
          if (secret) setCreated({ id: saved.id, name: saved.name, secret });
        }}
      />
      <SecretDialog
        shown={created}
        onClose={() => {
          const id = created?.id;
          setCreated(null);
          if (id) void navigate({ to: "/system/webhooks/$id", params: { id } });
        }}
      />
    </section>
  );
}

/** A webhook's page: what it is, its warnings, Edit, Send test, Delete, Enable, and its deliveries. */
export function WebhookPage({ id }: { id: string }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const navigate = useNavigate();
  const access = useAccess();
  const webhook = useQuery({ queryKey: ["webhooks", id], queryFn: () => api.call("webhooks.get", { webhook: id }), retry: false });
  const deliveries = useQuery({
    queryKey: ["webhooks", id, "deliveries"],
    queryFn: () => api.call("webhooks.deliveries", { webhook: id, limit: 50 }),
    retry: false,
    refetchInterval: (query) => (query.state.data?.items.some((d) => d.state === "pending" || d.state === "sending") ? 3000 : false),
  });
  const [editing, setEditing] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [testing, setTesting] = useState(false);
  const [tested, setTested] = useState<Delivery | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [announcement, setAnnouncement] = useState<string | null>(null);
  const name = webhook.data?.name ?? t("system.tab.webhooks");
  useDocumentTitle(name);
  useBreadcrumbs([{ label: t("nav.system"), to: "/system" }, { label: name }]);
  if (access.data !== undefined && !access.data.permissions.includes("webhooks.manage")) return <NoTabAccess />;
  if (webhook.isPending) return <Loading label={t("common.loading")} />;
  if (webhook.isError) return <ProblemNotice error={webhook.error} />;
  const w = webhook.data;
  const config = w.source === "config";
  const state = webhookState(w, i18n);
  const refresh = async () => {
    await client.invalidateQueries({ queryKey: ["webhooks"] });
  };
  const act = (run: () => Promise<string>) => {
    setProblem(null);
    setAnnouncement(null);
    run()
      .then(async (message) => {
        setAnnouncement(message);
        await refresh();
      })
      .catch((err: unknown) => setProblem(err));
  };
  const test = () => {
    setTesting(true);
    setTested(null);
    setProblem(null);
    api
      .call("webhooks.test", { webhook: w.id })
      .then(async (delivery) => {
        setTested(delivery);
        await refresh();
      })
      .catch((err: unknown) => setProblem(err))
      .finally(() => setTesting(false));
  };
  return (
    <div className="system-detail" data-testid="webhook-page">
      <div className="section-head-row">
        <h2 className="section-title">
          {w.name} <Badge tone={state.tone}>{state.label}</Badge>
        </h2>
        <div className="section-actions">
          {!config ? (
            <Button icon="pencil" onPress={() => setEditing(true)} data-testid="webhook-edit">
              {t("webhooks.edit")}
            </Button>
          ) : null}
          <Button icon="play" onPress={test} isDisabled={testing} data-testid="webhook-test">
            {testing ? t("webhooks.testing") : t("webhooks.test")}
          </Button>
          {!config ? (
            <Button variant="danger" icon="trash" onPress={() => setDeleting(true)} data-testid="webhook-delete">
              {t("webhooks.delete")}
            </Button>
          ) : null}
        </div>
      </div>
      <div className="visually-hidden" role="status" aria-live="polite">
        {announcement ?? ""}
      </div>
      {announcement ? (
        <Notice tone="success" testId="webhook-done">
          <p>{announcement}</p>
        </Notice>
      ) : null}
      {problem ? <ProblemNotice error={problem} /> : null}
      {config ? (
        <Notice tone="info" testId="webhook-config">
          <p>{t("webhooks.configText", { name: w.name })}</p>
        </Notice>
      ) : null}
      {!w.enabled ? (
        <Notice tone="warning" title={t("webhooks.disabledTitle")} testId="webhook-disabled">
          <p>{w.disabledReason ?? t("webhooks.disabledNoReason")}</p>
          <Button onPress={() => act(() => api.call("webhooks.update", { webhook: w.id, enabled: true }).then(() => t("webhooks.enabled", { name: w.name })))} data-testid="webhook-enable">
            {t("webhooks.enable")}
          </Button>
        </Notice>
      ) : null}
      {w.documentWarning ? (
        <Notice tone="warning" title={t("webhooks.documentWarningTitle")} testId="webhook-document-warning">
          <p>{w.documentWarning}</p>
          {!config ? <p className="notice-hint">{t("webhooks.documentWarningHint")}</p> : null}
        </Notice>
      ) : null}
      {tested ? <TestResult delivery={tested} /> : null}
      <div className="card">
        <dl className="facts" data-testid="webhook-facts">
          <div>
            <dt>{t("webhooks.col.url")}</dt>
            <dd className="cell-url">{w.url}</dd>
          </div>
          <div>
            <dt>{t("webhooks.field.kind")}</dt>
            <dd>{w.kind === "revalidate" ? t("webhooks.kind.revalidate") : t("webhooks.kind.events")}</dd>
          </div>
          <div>
            <dt>{t("webhooks.col.events")}</dt>
            <dd>{eventsText(w, i18n)}</dd>
          </div>
          <div>
            <dt>{t("webhooks.filters")}</dt>
            <dd>{filtersText(w, i18n)}</dd>
          </div>
          {w.include ? (
            <>
              <div>
                <dt>{t("webhooks.field.include")}</dt>
                <dd>
                  {t("webhooks.withDocuments")}
                  {w.reader ? <span className="cell-detail">{t("webhooks.readAs", { who: actorName(w.reader, i18n) })}</span> : <span className="cell-detail">{t("webhooks.readAsSystem")}</span>}
                </dd>
              </div>
              {w.where ? (
                <div>
                  <dt>{t("webhooks.field.where")}</dt>
                  <dd>
                    <code className="json-inline">{JSON.stringify(w.where)}</code>
                  </dd>
                </div>
              ) : null}
              {w.select ? (
                <div>
                  <dt>{t("webhooks.field.select")}</dt>
                  <dd>
                    <code className="json-inline">{w.select}</code>
                  </dd>
                </div>
              ) : null}
              {w.visibility === "public" ? (
                <div>
                  <dt>{t("webhooks.field.visibility")}</dt>
                  <dd>{t("webhooks.field.publicOnly")}</dd>
                </div>
              ) : null}
            </>
          ) : null}
          <div>
            <dt>{t("webhooks.field.headers")}</dt>
            <dd>{w.headers.length > 0 ? i18n.list(w.headers) : t("webhooks.noHeaders")}</dd>
          </div>
          {w.failingSince && w.enabled ? (
            <div>
              <dt>{t("webhooks.failingSince")}</dt>
              <dd>
                <RelativeTime value={w.failingSince} /> · {t("webhooks.failures", { count: w.failures })}
              </dd>
            </div>
          ) : null}
        </dl>
      </div>
      <h3 className="section-title" id="deliveries-heading">
        {t("webhooks.deliveries")}
      </h3>
      {deliveries.isPending ? (
        <Loading label={t("common.loading")} />
      ) : deliveries.isError ? (
        <ProblemNotice error={deliveries.error} />
      ) : (
        <DeliveryTable deliveries={deliveries.data.items} onRedelivered={(message) => act(async () => message)} onError={setProblem} />
      )}
      <WebhookDialog isOpen={editing} webhook={w} onClose={() => setEditing(false)} onSaved={() => {
        setEditing(false);
        act(async () => t("webhooks.saved", { name: w.name }));
      }} />
      <ConfirmDialog
        isOpen={deleting}
        onOpenChange={setDeleting}
        title={t("webhooks.deleteTitle", { name: w.name })}
        confirmLabel={t("webhooks.deleteConfirm")}
        onConfirm={() => {
          api
            .call("webhooks.delete", { webhook: w.id })
            .then(async () => {
              await refresh();
              await navigate({ to: "/system/webhooks" });
            })
            .catch((err: unknown) => setProblem(err));
        }}
      >
        <p>{t("webhooks.deleteText")}</p>
      </ConfirmDialog>
    </div>
  );
}

function filtersText(w: Pick<Webhook, "sites" | "types" | "locales">, i18n: Pick<I18n, "t" | "list">): string {
  const parts = [
    ...(w.sites.length > 0 ? [i18n.t("webhooks.filter.sites", { list: i18n.list(w.sites) })] : []),
    ...(w.types.length > 0 ? [i18n.t("webhooks.filter.types", { list: i18n.list(w.types) })] : []),
    ...(w.locales.length > 0 ? [i18n.t("webhooks.filter.locales", { list: i18n.list(w.locales) })] : []),
  ];
  return parts.length > 0 ? parts.join("; ") : i18n.t("webhooks.filter.none");
}

/** What "Send test" got back: the receiver's status and the start of its answer, or the error. */
export function TestResult({ delivery }: { delivery: Delivery }) {
  const { t } = useI18n();
  const ok = delivery.state === "succeeded";
  return (
    <Notice tone={ok ? "success" : "danger"} title={ok ? t("webhooks.testOk") : t("webhooks.testFailed")} testId="webhook-test-result" role="status">
      <p>{delivery.lastStatus !== null ? t("webhooks.testStatus", { status: delivery.lastStatus }) : (delivery.lastError ?? "")}</p>
      {delivery.lastResponse ? <pre className="response-start">{delivery.lastResponse}</pre> : null}
    </Notice>
  );
}

/** A webhook's deliveries, newest first: each one's state, attempts, the last response or error, and Redeliver. */
export function DeliveryTable({ deliveries, onRedelivered, onError }: { deliveries: readonly Delivery[]; onRedelivered: (message: string) => void; onError: (error: unknown) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const [busy, setBusy] = useState<string | null>(null);
  if (deliveries.length === 0) {
    return (
      <div className="card">
        <EmptyState icon="clock" title={t("webhooks.noDeliveries")} />
      </div>
    );
  }
  const redeliver = (delivery: Delivery) => {
    setBusy(delivery.id);
    api
      .call("webhooks.redeliver", { delivery: delivery.id })
      .then(async () => {
        await client.invalidateQueries({ queryKey: ["webhooks"] });
        onRedelivered(t("webhooks.redelivered", { type: delivery.type }));
      })
      .catch((err: unknown) => onError(err))
      .finally(() => setBusy(null));
  };
  return (
    <div className="table-card">
      <table className="list system-table" data-testid="delivery-list" aria-labelledby="deliveries-heading">
        <thead>
          <tr>
            <th scope="col">{t("webhooks.col.message")}</th>
            <th scope="col">{t("webhooks.col.state")}</th>
            <th scope="col">{t("webhooks.col.response")}</th>
            <th scope="col">
              <span className="visually-hidden">{t("webhooks.col.actions")}</span>
            </th>
          </tr>
        </thead>
        <tbody>
          {deliveries.map((d) => (
            <tr key={d.id} data-delivery={d.id} data-state={d.state}>
              <th scope="row">
                <span className="cell-title-plain">{d.type}</span>
                <span className="cell-detail">
                  <RelativeTime value={d.createdAt} /> · <code>{d.messageId}</code>
                </span>
              </th>
              <td data-label={t("webhooks.col.state")}>
                <Badge tone={DELIVERY_TONES[d.state] ?? "neutral"}>{deliveryState(d.state, i18n)}</Badge>
                <span className="cell-detail">{t("webhooks.attempts", { count: d.attempts })}</span>
              </td>
              <td data-label={t("webhooks.col.response")} className="cell-muted">
                {d.lastError ? <span>{d.lastError}</span> : d.lastStatus !== null ? <span>HTTP {d.lastStatus}</span> : null}
                {d.lastResponse ? <span className="cell-detail response-snippet">{d.lastResponse}</span> : null}
                {d.lastStatus === null && !d.lastError ? <span>{t("webhooks.noResponse")}</span> : null}
              </td>
              <td className="cell-actions">
                {d.state !== "sending" ? (
                  <Button size="sm" icon="reload" onPress={() => redeliver(d)} isDisabled={busy !== null} aria-label={t("webhooks.redeliverFor", { type: d.type, id: d.messageId })} data-testid="delivery-redeliver">
                    {t("webhooks.redeliver")}
                  </Button>
                ) : null}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** The groups of the event picker, by the event type's first word. */
const GROUPS: readonly { id: string; prefixes: readonly string[]; label: "webhooks.group.entries" | "webhooks.group.changesets" | "webhooks.group.schema" | "webhooks.group.people" | "webhooks.group.other" }[] = [
  { id: "entries", prefixes: ["entry", "draft"], label: "webhooks.group.entries" },
  { id: "changesets", prefixes: ["changeset"], label: "webhooks.group.changesets" },
  { id: "schema", prefixes: ["schema"], label: "webhooks.group.schema" },
  { id: "people", prefixes: ["user", "grant", "token", "client", "authorization", "passkey", "role", "connection"], label: "webhooks.group.people" },
];

/** The event types in the picker's groups (the rest under Other). */
export function groupEvents(types: readonly EventType[]): { id: string; label: (typeof GROUPS)[number]["label"]; items: EventType[] }[] {
  const groups = GROUPS.map((g) => ({ id: g.id, label: g.label, items: types.filter((e) => g.prefixes.includes(e.name.split(".")[0] ?? "")) }));
  const known = new Set(groups.flatMap((g) => g.items.map((e) => e.name)));
  const other = types.filter((e) => !known.has(e.name));
  return [...groups, { id: "other", label: "webhooks.group.other" as const, items: other }].filter((g) => g.items.length > 0);
}

/** Whether every chosen event (or pattern) is about one entry: only then may a delivery carry its document. */
export function onlyEntryEvents(chosen: readonly string[], types: readonly EventType[]): boolean {
  if (chosen.length === 0) return false;
  return chosen.every((pattern) => {
    const matched = types.filter((e) => pattern === e.name || (pattern.endsWith(".*") && e.name.startsWith(pattern.slice(0, -1))) || pattern === "*");
    return matched.length > 0 && matched.every((e) => e.entry);
  });
}

interface Form {
  name: string;
  url: string;
  kind: "events" | "revalidate";
  events: string[];
  sites: string;
  types: string;
  locales: string;
  headers: string;
  /** Send none of the headers it has, instead of keeping them. */
  noHeaders: boolean;
  include: boolean;
  where: string;
  select: string;
  publicOnly: boolean;
}

function formOf(webhook: Webhook | null): Form {
  return {
    name: webhook?.name ?? "",
    url: webhook?.url ?? "",
    kind: webhook?.kind === "revalidate" ? "revalidate" : "events",
    events: webhook && webhook.kind !== "revalidate" ? [...webhook.events] : [],
    sites: webhook?.sites.join(", ") ?? "",
    types: webhook?.types.join(", ") ?? "",
    locales: webhook?.locales.join(", ") ?? "",
    headers: "",
    noHeaders: false,
    include: webhook?.include === "document",
    where: webhook?.where ? JSON.stringify(webhook.where, null, 2) : "",
    select: webhook?.select ?? "",
    publicOnly: webhook?.visibility === "public",
  };
}

function listOf(text: string): string[] {
  return text
    .split(/[,\n]/)
    .map((s) => s.trim())
    .filter((s) => s.length > 0);
}

type Syntax = { where?: string; headers?: string };
type WhereObject = NonNullable<AuthoringInput<"webhooks.create">["where"]>;

/** The form as the operation's input, and what of it isn't even JSON or a header line (said before asking the core). */
function inputOf(form: Form, webhook: Webhook | null, showsDocuments: boolean): { create: AuthoringInput<"webhooks.create">; update: AuthoringInput<"webhooks.update">; syntax: Syntax } {
  const syntax: Syntax = {};
  let where: WhereObject | null = null;
  if (form.where.trim().length > 0) {
    try {
      const parsed: unknown = JSON.parse(form.where);
      if (typeof parsed === "object" && parsed !== null && !Array.isArray(parsed)) where = parsed as WhereObject;
      else syntax.where = "object";
    } catch {
      syntax.where = "json";
    }
  }
  const headers: { [name: string]: string } = {};
  for (const line of form.headers.split("\n").map((l) => l.trim()).filter((l) => l.length > 0)) {
    const at = line.indexOf(":");
    if (at <= 0) syntax.headers = "line";
    else headers[line.slice(0, at).trim()] = line.slice(at + 1).trim();
  }
  const include = showsDocuments && form.include;
  const create: AuthoringInput<"webhooks.create"> = {
    name: form.name.trim(),
    url: form.url.trim(),
    kind: form.kind,
    ...(form.kind === "events" ? { events: form.events } : {}),
    ...(listOf(form.sites).length > 0 ? { sites: listOf(form.sites) } : {}),
    ...(listOf(form.types).length > 0 ? { types: listOf(form.types) } : {}),
    ...(listOf(form.locales).length > 0 ? { locales: listOf(form.locales) } : {}),
    ...(Object.keys(headers).length > 0 ? { headers } : {}),
    ...(include ? { include: "document" } : {}),
    ...(include && where ? { where } : {}),
    ...(include && form.select.trim() ? { select: form.select.trim() } : {}),
    ...(include && form.publicOnly ? { visibility: "public" } : {}),
  };
  const update: AuthoringInput<"webhooks.update"> = {
    webhook: webhook?.id ?? "",
    url: form.url.trim(),
    ...(form.kind === "events" ? { events: form.events } : {}),
    sites: listOf(form.sites),
    types: listOf(form.types),
    locales: listOf(form.locales),
    ...(Object.keys(headers).length > 0 || form.noHeaders ? { headers } : {}),
    ...(include
      ? { include: "document", where: where ?? {}, select: form.select.trim(), visibility: form.publicOnly ? "public" : "" }
      : webhook?.include
        ? { include: "none" }
        : {}),
  };
  return { create, update, syntax };
}

/**
 * The core's errors by the field they point at (`/where`, `/events`, …); the first per field, each with its own message.
 * A problem about one error says it best in its detail (the error's own message is terse there, `missing`).
 */
export function errorsByField(error: unknown): { [field: string]: string } {
  if (!isAroniaError(error)) return {};
  const found: { [field: string]: string } = {};
  const one = error.fieldErrors.length === 1;
  for (const e of error.fieldErrors) {
    const field = e.pointer.split("/")[1] ?? "";
    if (field && found[field] === undefined) found[field] = (one ? error.detail : null) ?? (e.message || error.detail || error.title);
  }
  return found;
}

/**
 * Creates or edits a webhook. Each change is checked by the operation's dry run (debounced) and the core's refusals
 * show by the field they point at; saving runs it for real. The secret a create makes is handed back to show once.
 */
export function WebhookDialog({ isOpen, webhook, onClose, onSaved }: { isOpen: boolean; webhook: Webhook | null; onClose: () => void; onSaved: (webhook: Webhook, secret: string | null) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const types = useQuery({ queryKey: ["events.types"], queryFn: () => api.call("events.types"), staleTime: 10 * 60_000, enabled: isOpen });
  const [form, setForm] = useState<Form>(() => formOf(webhook));
  const [checked, setChecked] = useState<unknown>(null);
  const [checking, setChecking] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const touched = useRef(false);
  useEffect(() => {
    if (!isOpen) return;
    setForm(formOf(webhook));
    setChecked(null);
    setError(null);
    touched.current = false;
  }, [isOpen, webhook?.id]);
  const eventTypes = types.data?.items ?? [];
  const showsDocuments = form.kind === "events" && onlyEntryEvents(form.events, eventTypes);
  const { create, update, syntax } = useMemo(() => inputOf(form, webhook, showsDocuments), [form, webhook, showsDocuments]);
  // The dry run as the person types: what the core would refuse, by field.
  useEffect(() => {
    if (!isOpen || !touched.current) return;
    let live = true;
    const timer = setTimeout(() => {
      setChecking(true);
      const run = webhook ? api.call("webhooks.update", update, { dryRun: true }) : api.call("webhooks.create", create, { dryRun: true });
      run
        .then(() => live && setChecked(null))
        .catch((err: unknown) => live && setChecked(err))
        .finally(() => live && setChecking(false));
    }, 400);
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [isOpen, create, update, webhook, api]);
  const set = <K extends keyof Form>(key: K, value: Form[K]) => {
    touched.current = true;
    setForm((f) => ({ ...f, [key]: value }));
  };
  const fieldErrors = errorsByField(checked ?? error);
  // The core refuses headers nobody wrote here only when the ones it has can't go along to the new address.
  const keptHeaders = webhook !== null && webhook.headers.length > 0 && form.headers.trim() === "" ? i18n.list(webhook.headers) : null;
  const headersError = syntax.headers ? t("webhooks.syntax.header") : fieldErrors["headers"] && keptHeaders !== null ? t("webhooks.field.headersAgain", { names: keptHeaders }) : fieldErrors["headers"];
  // What is refused in the folded part is shown, not left for the person to find.
  const more = useRef<HTMLDetailsElement>(null);
  const refusedInMore = headersError !== undefined || ["sites", "types", "locales"].some((field) => fieldErrors[field] !== undefined);
  useEffect(() => {
    if (refusedInMore && more.current) more.current.open = true;
  }, [refusedInMore]);
  const general = (checked ?? error) !== null && Object.keys(fieldErrors).length === 0 ? (checked ?? error) : null;
  const save = () => {
    setBusy(true);
    setError(null);
    const run: Promise<{ webhook: Webhook; secret: string | null }> = webhook
      ? api.call("webhooks.update", update).then((w) => ({ webhook: w, secret: null }))
      : api.call("webhooks.create", create).then((r) => ({ webhook: r.webhook, secret: r.secret }));
    run
      .then(async ({ webhook: saved, secret }) => {
        await client.invalidateQueries({ queryKey: ["webhooks"] });
        onSaved(saved, secret);
      })
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  const toggle = (name: string, on: boolean) => set("events", on ? [...form.events.filter((e) => e !== name), name] : form.events.filter((e) => e !== name));
  const groups = groupEvents(eventTypes);
  const known = new Set(eventTypes.map((e) => e.name));
  const patterns = form.events.filter((e) => !known.has(e));
  const lang = i18n.lang === "nb" ? "nb" : "en";
  return (
    <SystemDialog
      isOpen={isOpen}
      onClose={onClose}
      busy={busy}
      testId="webhook-dialog"
      wide
      title={webhook ? t("webhooks.editTitle", { name: webhook.name }) : t("webhooks.newTitle")}
      actions={
        <>
          <span className="dialog-status" role="status">
            {checking ? t("webhooks.checking") : ""}
          </span>
          <Button onPress={onClose} isDisabled={busy}>
            {t("common.cancel")}
          </Button>
          <Button variant="primary" onPress={save} isDisabled={busy || syntax.where !== undefined || syntax.headers !== undefined} data-testid="webhook-save">
            {busy ? t("webhooks.saving") : webhook ? t("webhooks.save") : t("webhooks.create")}
          </Button>
        </>
      }
    >
      <div className="system-form">
        {!webhook ? <TextInputField label={t("webhooks.field.name")} value={form.name} onChange={(v) => set("name", v)} maxLength={100} {...(fieldErrors["name"] ? { errorMessage: fieldErrors["name"] } : {})} /> : null}
        <TextInputField label={t("webhooks.col.url")} value={form.url} onChange={(v) => set("url", v)} placeholder="https://www.example.com/hooks/aronia" {...(fieldErrors["url"] ? { errorMessage: fieldErrors["url"] } : {})} />
        {!webhook ? (
          <fieldset className="choice-set">
            <legend className="field-label">{t("webhooks.field.kind")}</legend>
            <CheckboxField isSelected={form.kind === "revalidate"} onChange={(on) => set("kind", on ? "revalidate" : "events")}>
              {t("webhooks.kind.revalidateChoice")}
            </CheckboxField>
          </fieldset>
        ) : null}
        {form.kind === "events" ? (
          <fieldset className="event-picker" data-testid="event-picker" aria-describedby={fieldErrors["events"] ? "event-picker-error" : undefined}>
            <legend className="field-label">{t("webhooks.col.events")}</legend>
            <CheckboxField isSelected={form.events.includes("*")} onChange={(on) => toggle("*", on)}>
              {t("webhooks.events.every")}
            </CheckboxField>
            {types.isPending && isOpen ? <Loading label={t("common.loading")} /> : null}
            {groups.map((group) => {
              const prefixes = [...new Set(group.items.map((e) => e.name.split(".")[0] ?? ""))];
              return (
                <div key={group.id} className="event-group" role="group" aria-label={t(group.label)}>
                  <p className="event-group-title">{t(group.label)}</p>
                  {group.id !== "other"
                    ? prefixes.map((prefix) => (
                        <CheckboxField key={prefix} isSelected={form.events.includes(`${prefix}.*`)} onChange={(on) => toggle(`${prefix}.*`, on)}>
                          {t("webhooks.events.allOf", { group: prefix })} <code>{`${prefix}.*`}</code>
                        </CheckboxField>
                      ))
                    : null}
                  <ul className="event-list">
                    {group.items.map((e) => (
                      <li key={e.name}>
                        <CheckboxField isSelected={form.events.includes(e.name)} onChange={(on) => toggle(e.name, on)}>
                          {e.label[lang]} <code>{e.name}</code>
                        </CheckboxField>
                      </li>
                    ))}
                  </ul>
                </div>
              );
            })}
            {patterns
              .filter((p) => p !== "*" && !groups.some((g) => g.id !== "other" && g.items.some((e) => `${e.name.split(".")[0]}.*` === p)))
              .map((p) => (
                <CheckboxField key={p} isSelected onChange={(on) => toggle(p, on)}>
                  <code>{p}</code>
                </CheckboxField>
              ))}
            {fieldErrors["events"] ? (
              <p className="field-error" id="event-picker-error">
                {fieldErrors["events"]}
              </p>
            ) : null}
          </fieldset>
        ) : (
          <p className="field-description">{t("webhooks.kind.revalidateText")}</p>
        )}
        <details className="system-more" ref={more}>
          <summary>{t("webhooks.filters")}</summary>
          <TextInputField label={t("webhooks.field.sites")} value={form.sites} onChange={(v) => set("sites", v)} description={t("webhooks.field.listHint")} {...(fieldErrors["sites"] ? { errorMessage: fieldErrors["sites"] } : {})} />
          <TextInputField label={t("webhooks.field.types")} value={form.types} onChange={(v) => set("types", v)} description={t("webhooks.field.listHint")} {...(fieldErrors["types"] ? { errorMessage: fieldErrors["types"] } : {})} />
          <TextInputField label={t("webhooks.field.locales")} value={form.locales} onChange={(v) => set("locales", v)} description={t("webhooks.field.listHint")} {...(fieldErrors["locales"] ? { errorMessage: fieldErrors["locales"] } : {})} />
          <TextAreaField
            label={t("webhooks.field.headers")}
            value={form.headers}
            onChange={(v) => {
              set("headers", v);
              if (v.trim() !== "") set("noHeaders", false);
            }}
            description={keptHeaders !== null && !form.noHeaders && !headersError ? t("webhooks.field.headersKept", { names: keptHeaders }) : t("webhooks.field.headersHint")}
            {...(headersError ? { errorMessage: headersError } : {})}
          />
          {keptHeaders !== null ? (
            <CheckboxField isSelected={form.noHeaders} onChange={(on) => set("noHeaders", on)}>
              {t("webhooks.field.noHeaders")}
            </CheckboxField>
          ) : null}
        </details>
        {showsDocuments ? (
          <div className="documents-choice" data-testid="webhook-documents">
            <CheckboxField isSelected={form.include} onChange={(on) => set("include", on)}>
              {t("webhooks.field.includeChoice")}
            </CheckboxField>
            <p className="field-description">{t("webhooks.field.includeHint")}</p>
            {form.include ? (
              <>
                <TextAreaField
                  label={t("webhooks.field.where")}
                  value={form.where}
                  onChange={(v) => set("where", v)}
                  rows={4}
                  description={t("webhooks.field.whereHint")}
                  {...(syntax.where ? { errorMessage: syntax.where === "json" ? t("system.syntax.json") : t("webhooks.syntax.whereObject") } : fieldErrors["where"] ? { errorMessage: fieldErrors["where"] } : {})}
                />
                <TextInputField
                  label={t("webhooks.field.select")}
                  value={form.select}
                  onChange={(v) => set("select", v)}
                  placeholder="title,summary"
                  description={t("webhooks.field.selectHint")}
                  {...(fieldErrors["select"] ? { errorMessage: fieldErrors["select"] } : {})}
                />
                <CheckboxField isSelected={form.publicOnly} onChange={(on) => set("publicOnly", on)}>
                  {t("webhooks.field.publicOnly")}
                </CheckboxField>
                <p className="field-description">{fieldErrors["visibility"] ?? t("webhooks.field.publicOnlyHint")}</p>
              </>
            ) : null}
          </div>
        ) : null}
        {general ? <ProblemNotice error={general} /> : null}
      </div>
    </SystemDialog>
  );
}

/** The secret a new webhook was made with, shown this once, with Copy. */
export function SecretDialog({ shown, onClose }: { shown: { name: string; secret: string } | null; onClose: () => void }) {
  const { t } = useI18n();
  const id = useId();
  const field = useRef<HTMLInputElement>(null);
  const [copied, setCopied] = useState<"no" | "yes" | "manual">("no");
  useEffect(() => setCopied("no"), [shown?.secret]);
  const copy = async () => {
    if (!shown) return;
    try {
      await navigator.clipboard.writeText(shown.secret);
      setCopied("yes");
    } catch {
      field.current?.select();
      setCopied("manual");
    }
  };
  return (
    <SystemDialog
      isOpen={shown !== null}
      onClose={onClose}
      busy={false}
      testId="webhook-secret"
      title={t("webhooks.secretTitle", { name: shown?.name ?? "" })}
      actions={
        <Button variant="primary" onPress={onClose} data-testid="webhook-secret-done">
          {t("webhooks.secretDone")}
        </Button>
      }
    >
      <p>{t("webhooks.secretText")}</p>
      <div className="field">
        <label className="field-label" htmlFor={id}>
          {t("webhooks.secretLabel")}
        </label>
        <div className="handed-link-row">
          <input ref={field} id={id} className="input handed-link-url" type="text" readOnly value={shown?.secret ?? ""} onFocus={() => field.current?.select()} data-testid="webhook-secret-value" />
          <Button icon={copied === "yes" ? "check" : "copy"} onPress={() => void copy()}>
            {copied === "yes" ? t("people.link.copied") : t("people.link.copy")}
          </Button>
        </div>
        <span role="status" className="handed-link-status">
          {copied === "yes" ? t("people.link.copied") : copied === "manual" ? t("people.link.copyManual") : ""}
        </span>
      </div>
    </SystemDialog>
  );
}

/** A modal dialog of the System section: a title, its body and its actions (an alert dialog for what can't be undone). */
export function SystemDialog({
  isOpen,
  onClose,
  busy,
  testId,
  title,
  children,
  actions,
  alert,
  wide,
}: {
  isOpen: boolean;
  onClose: () => void;
  busy: boolean;
  testId: string;
  title: string;
  children: ReactNode;
  actions: ReactNode;
  alert?: boolean;
  wide?: boolean;
}) {
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(o) => (o ? undefined : onClose())} isDismissable={!busy}>
      <Modal className={`modal modal-system${wide ? " modal-wide" : ""}`}>
        <Dialog role={alert ? "alertdialog" : "dialog"} className="dialog" data-testid={testId}>
          <Heading slot="title" className="dialog-title">
            {title}
          </Heading>
          <div className="dialog-body">{children}</div>
          <div className="dialog-actions">{actions}</div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
