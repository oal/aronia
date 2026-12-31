// The System section for the demonstration's worlds: webhooks (with their deliveries), jobs (with their runs), event
// handlers (with their parked events) and the event log, over state kept in memory for the life of the page. The seed data is the
// stories' library data; the actions work as the core's would, without the core's rules.
import type { Answer, Call, Json } from "../testing/fakeHost.js";
import { deliveryList, eventTypes, eventsAnswer, handlers as seedHandlers, jobs as seedJobs, parkedFailures, updatedWebhook, webhooks as seedWebhooks } from "../testing/fixtures.js";

const BASE = "/api/authoring/v1";
type Row = { [key: string]: Json };

const copy = <T extends Json>(value: T): T => JSON.parse(JSON.stringify(value)) as T;
const ok = (body: Json, token?: string): Answer => ({ status: 200, body, ...(token === undefined ? {} : { headers: { "aronia-confirm-token": token } }) });
const problem = (status: number, code: string, reason: string, detail: string, hint: string, extra: { [key: string]: Json } = {}): Answer => ({
  status,
  body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint, ...extra },
});
const ago = (minutes: number): string => new Date(Date.now() - minutes * 60_000).toISOString();
const inHours = (hours: number): string => new Date(Date.now() + hours * 3_600_000).toISOString();
const now = (): string => new Date().toISOString();

export interface SystemHostOptions {
  /** The person whose manual runs and changes the pages show as. */
  actor: { kind: "user"; id: string; client: string | null };
  /** Field names the webhook filter form may name (the model's fields the events carry). */
  fields: readonly string[];
}

function runOf(job: string, n: number, state: string, minutes: number, actor: { kind: string; id: string; client: string | null } | null, extra: { [key: string]: Json } = {}): Row {
  return {
    id: `0195f3a2-2222-7000-8000-0000000000${String(n).padStart(2, "0")}`,
    job,
    trigger: actor === null ? "schedule" : "manual",
    state,
    attempts: 1,
    actor,
    createdAt: ago(minutes),
    startedAt: state === "queued" ? null : ago(minutes),
    finishedAt: state === "succeeded" || state === "failed" ? ago(Math.max(0, minutes - 0.5)) : null,
    result: null,
    error: null,
    input: null,
    key: null,
    concurrencyKey: job,
    notBefore: ago(minutes),
    ...extra,
  };
}

/** The System section over data kept in memory. */
export function createSystemHost(options: SystemHostOptions): (call: Call) => Answer | undefined {
  const hooks = new Map<string, Row>(Object.values(seedWebhooks).map((w) => [(w as Row)["id"] as string, copy(w) as Row]));
  const deliveries = new Map<string, Row[]>();
  for (const id of hooks.keys()) {
    const listed = deliveryList(id) as { items: Row[] };
    deliveries.set(id, copy(listed.items) as Row[]);
  }
  const jobDefs = new Map<string, Row>(Object.values(seedJobs).map((j) => [(j as Row)["name"] as string, copy(j) as Row]));
  const runs = new Map<string, Row[]>([
    ["versions.prune", [runOf("versions.prune", 1, "succeeded", 60 * 21, null, { result: { versions: 142, checkpoints: 37 } })]],
    ["retention.expired", [runOf("retention.expired", 2, "succeeded", 9, null)]],
    ["demo.report", [
      runOf("demo.report", 3, "running", 0.2, options.actor, { input: { title: "Weekly" } }),
      runOf("demo.report", 4, "succeeded", 60, options.actor, { input: { title: "Daily", count: 3 }, result: { title: "Daily", count: 3 } }),
      runOf("demo.report", 5, "failed", 120, options.actor, { input: { title: "x" }, error: "The report service timed out." }),
    ]],
  ]);
  const handlerList = new Map<string, Row>(Object.values(seedHandlers).map((h) => [(h as Row)["name"] as string, copy(h) as Row]));
  let failures = copy(parkedFailures) as { items: Row[] };
  let seq = 10;

  const findRun = (id: string): Row | undefined => {
    for (const list of runs.values()) {
      const found = list.find((r) => r["id"] === id);
      if (found) return found;
    }
    return undefined;
  };
  const lastRunOf = (name: string): Json => runs.get(name)?.[0] ?? null;
  const jobRow = (job: Row): Row => ({ ...job, lastRun: lastRunOf(job["name"] as string) });
  const findDelivery = (id: string): Row | undefined => {
    for (const list of deliveries.values()) {
      const found = list.find((d) => d["id"] === id);
      if (found) return found;
    }
    return undefined;
  };
  const hookNotFound = (): Answer => problem(404, "not_found", "webhookNotFound", "No webhook has that id.", "List the webhooks.");

  return (call: Call): Answer | undefined => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const body = (call.body ?? {}) as Row;
    const dry = url.searchParams.get("dryRun") === "true";

    if (path === `${BASE}/events/types` && call.method === "GET") return ok(copy(eventTypes));
    if (path === `${BASE}/events` && call.method === "GET") return ok(copy(eventsAnswer(url.searchParams)));

    // ---- Webhooks ----
    if (path === `${BASE}/webhooks` && call.method === "GET") return ok({ items: [...hooks.values()].map(copy) });
    if (path === `${BASE}/webhooks` && call.method === "POST") {
      const where = body["where"];
      if (where !== undefined && where !== null) {
        if (typeof where !== "object" || Array.isArray(where)) return problem(400, "bad_input", "badInput", "The webhook's filter must be an object.", "Write the filter as a JSON object.");
        for (const key of Object.keys(where)) {
          if (!options.fields.includes(key)) {
            return problem(400, "bad_input", "badInput", `No type the webhook gets has the field '${key}'.`, "Check the field names.", {
              errors: [{ pointer: `/where/${key}`, code: "unknownField", message: key }],
            });
          }
        }
      }
      const id = `0195f3a2-0000-7000-8000-${(0x900 + ++seq).toString(16).padStart(12, "0")}`;
      const made: Row = {
        id,
        name: typeof body["name"] === "string" ? body["name"] : "new",
        kind: typeof body["kind"] === "string" ? body["kind"] : "events",
        source: "api",
        url: typeof body["url"] === "string" ? body["url"] : "",
        events: Array.isArray(body["events"]) ? body["events"] : [],
        sites: Array.isArray(body["sites"]) ? body["sites"] : [],
        types: Array.isArray(body["types"]) ? body["types"] : [],
        locales: Array.isArray(body["locales"]) ? body["locales"] : [],
        headers: Array.isArray(body["headers"]) ? body["headers"] : [],
        enabled: true,
        failures: 0,
        disabledReason: null,
        createdAt: now(),
        updatedAt: now(),
        include: body["include"] ?? null,
        where: body["where"] ?? null,
        select: body["select"] ?? null,
        visibility: body["visibility"] ?? null,
        reader: null,
        documentWarning: null,
        documentWarningAt: null,
        failingSince: null,
      };
      if (dry) return ok({ webhook: made, secret: null });
      hooks.set(id, made);
      deliveries.set(id, []);
      return { status: 201, body: { webhook: made, secret: `whsec_${"9f8e7d6c5b4a39281706f5e4d3c2b1a0"}` } };
    }
    if (path.startsWith(`${BASE}/webhooks/deliveries/`) && path.endsWith("/redeliver") && call.method === "POST") {
      const id = decodeURIComponent(path.split("/")[6] ?? "");
      const delivery = findDelivery(id);
      if (!delivery) return problem(404, "not_found", "deliveryNotFound", "No delivery has that id.", "Reload the deliveries.");
      if (!dry) {
        delivery["state"] = "pending";
        delivery["attempts"] = Number(delivery["attempts"] ?? 0) + 1;
        delivery["nextAttemptAt"] = inHours(0.1);
        delivery["deliveredAt"] = null;
      }
      return ok({ ...copy(delivery), ...(dry ? { state: "pending" } : {}) });
    }
    if (path.startsWith(`${BASE}/webhooks/`)) {
      const [id = "", action = ""] = path.slice(`${BASE}/webhooks/`.length).split("/");
      const hook = hooks.get(decodeURIComponent(id));
      if (!hook) return hookNotFound();
      if (action === "" && call.method === "GET") return ok(copy(hook));
      if (action === "" && call.method === "PATCH") {
        const answer = updatedWebhook(hook, { ...body, updatedAt: now() });
        if (!dry && answer?.status === 200) hooks.set(hook["id"] as string, copy(answer.body as Json) as Row);
        return answer;
      }
      if (action === "delete" && call.method === "POST") {
        if (!dry) {
          hooks.delete(hook["id"] as string);
          deliveries.delete(hook["id"] as string);
        }
        return ok({ id: hook["id"] ?? id, deleted: true });
      }
      if (action === "test" && call.method === "POST") {
        const delivery: Row = {
          id: `0195f3a2-1111-7000-8000-${(0x900 + ++seq).toString(16).padStart(12, "0")}`,
          webhook: hook["id"] as string,
          messageId: `msg_${String(hook["id"]).slice(-8)}`,
          eventId: null,
          type: "webhook.test",
          state: "succeeded",
          attempts: 1,
          lastStatus: 200,
          lastResponse: '{"ok":true}',
          lastError: null,
          createdAt: now(),
          nextAttemptAt: now(),
          deliveredAt: now(),
          payload: null,
        };
        if (!dry) deliveries.get(hook["id"] as string)?.unshift(delivery);
        return ok(copy(delivery));
      }
      if (action === "deliveries" && call.method === "GET") return ok({ items: (deliveries.get(hook["id"] as string) ?? []).map(copy) });
    }

    // ---- Jobs ----
    if (path === `${BASE}/jobs` && call.method === "GET") return ok({ items: [...jobDefs.values()].map((j) => copy(jobRow(j))), schedulerOn: true, restored: false });
    const runMatch = new RegExp(`^${BASE}/jobs/runs/([^/]+)$`).exec(path);
    if (runMatch && call.method === "GET") {
      const run = findRun(decodeURIComponent(runMatch[1] ?? ""));
      return run ? ok(copy(run)) : problem(404, "not_found", "runNotFound", "No job run has that id.", "Reload the job.");
    }
    const jobAction = new RegExp(`^${BASE}/jobs/([^/]+)/(run)?$`).exec(path);
    if (jobAction && jobAction[1] !== "runs") {
      const name = decodeURIComponent(jobAction[1] ?? "");
      const job = jobDefs.get(name);
      if (!job) return problem(404, "not_found", "job", `There is no job '${name}'.`, "List the jobs.");
      if (jobAction[2] === "run" && call.method === "POST") {
        if (job["inputRequired"] === true) {
          const input = body["input"];
          if (typeof input !== "object" || input === null || Array.isArray(input) || typeof (input as Row)["title"] !== "string") {
            return problem(400, "bad_input", "badInput", `The input for the job '${name}' is invalid: /title is required`, "See the job's input schema.", {
              errors: [{ pointer: "/title", code: "required", message: "is required" }],
            });
          }
        }
        const run = runOf(name, ++seq, "queued", 0, options.actor, { input: body["input"] ?? null });
        if (!dry) runs.set(name, [run, ...(runs.get(name) ?? [])]);
        return { status: dry ? 200 : 202, body: copy(run) };
      }
      if (jobAction[2] === undefined && call.method === "GET") return ok({ job: copy(jobRow(job)), runs: (runs.get(name) ?? []).map(copy) });
    }

    // ---- Event handlers ----
    if (path === `${BASE}/handlers` && call.method === "GET") return ok({ items: [...handlerList.values()].map(copy), runnerOn: true, restored: false });
    if (path === `${BASE}/handlers/failures` && call.method === "GET") return ok(copy(failures));
    const handlerAct = new RegExp(`^${BASE}/handlers/([^/]+)/(replay|skip|forget)$`).exec(path);
    if (handlerAct && call.method === "POST") {
      const name = decodeURIComponent(handlerAct[1] ?? "");
      const action = handlerAct[2] ?? "";
      const handler = handlerList.get(name);
      if (!handler) return problem(404, "not_found", "handler", `There is no handler '${name}'.`, "List the handlers.");
      if (action === "replay") {
        const event = typeof body["event"] === "string" ? body["event"] : null;
        const before = failures.items.length;
        failures = { items: event === null ? [] : failures.items.filter((f) => f["event"] !== event) };
        handler["parked"] = Math.max(0, Number(handler["parked"] ?? 0) - (before - failures.items.length));
        return ok({ handler: name, replaying: event === null ? before : 1 });
      }
      if (action === "skip") {
        const waiting = handler["waitingOn"];
        const skipped: Row = waiting !== null && typeof waiting === "object" && !Array.isArray(waiting)
          ? { ...(waiting as Row), state: "parked", nextAttemptAt: null }
          : { handler: name, event: "0195f3a2-3333-7000-8000-000000000009", eventType: "changeset.published", state: "parked", attempts: 1, error: "Skipped by an administrator.", firstFailedAt: ago(5), lastFailedAt: ago(1), nextAttemptAt: null };
        if (dry) return ok({ handler: name, skipped, cursor: handler["cursor"] ?? "0" }, "ct_skip");
        handler["waitingOn"] = null;
        return ok({ handler: name, skipped, cursor: `${handler["cursor"] ?? "0"}.1` });
      }
      const before = failures.items.filter((f) => f["handler"] === name).length;
      failures = { items: failures.items.filter((f) => f["handler"] !== name) };
      handler["parked"] = 0;
      return ok({ handler: name, cursor: true, failures: before });
    }
    return undefined;
  };
}
