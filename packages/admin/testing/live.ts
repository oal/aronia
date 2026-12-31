// Presence, field claims and the live stream on the fake host (docs/spec/13-admin.md#working-together): who is present, whose
// leases an entry has, and a stream that opens and says nothing until a test makes it. For tests, stories and the demo.
import { accessOf, type Answer, type Call, type Handler, type Json, type TurnStep } from "./fakeHost.js";

const BASE = "/api/authoring/v1";

type Body = { [key: string]: Json };

/** The operations of presence and the stream, for access.mine. */
export const liveOperations = ["live.stream", "presence.list", "presence.report", "presence.leave"];

export interface Who {
  id: string;
  name: string;
  /** `user` unless said. */
  kind?: "user" | "service";
  /** An agent's client; the admin's own for a person at a form. */
  client?: string | null;
}

export interface At {
  locale?: string | null;
  changeset?: string | null;
}

const actorOf = ({ id, kind = "user", client = "aronia-admin" }: Who): Json => ({ kind, id, client });
const minutes = (n: number) => new Date(Date.now() + n * 60_000).toISOString();

/** A lease: on one top field, or on the whole part (`field` null). */
export function leaseOf(who: Who, field: string | null, { locale = null, changeset = null }: At = {}): Body {
  return { locale, layer: changeset, field, actor: actorOf(who), name: who.name, since: minutes(-1), expiresAt: minutes(1) };
}

/** Somebody with the entry open in a form, or an agent that wrote to it a moment ago. */
export function presentAt(entry: string, who: Who, { locale = null, changeset = null }: At = {}): Body {
  return { entry, locale, changeset, actor: actorOf(who), agent: (who.client ?? "aronia-admin") !== "aronia-admin", name: who.name, since: minutes(-2), expiresAt: minutes(1) };
}

/** What a lease, or its release, answers. `others`: the leases that conflict; none, and it is given. */
export function leaseAnswer(entry: string, call: Call, others: readonly Json[] = [], at: At = {}): Json {
  const body = (call.body ?? {}) as Body;
  const field = body["field"] ?? null;
  const locale = body["locale"] ?? at.locale ?? null;
  const changeset = body["changeset"] ?? at.changeset ?? null;
  if (new URL(call.path, "https://cms.example.com").pathname.endsWith("/release")) return { entry, locale, changeset, field, released: true };
  return { entry, locale, changeset, field, held: others.length === 0, lease: others[0] ?? null, others: [...others], takenOver: false, renewAfter: 30 };
}

/** A stream that is open and says nothing. */
export const quietStream = (): readonly TurnStep[] => [{ event: "ready", id: "1", data: { changed: false } }, { wait: new Promise(() => undefined) }];

/** Whether two leases stand in each other's way: the same layer, a language they share, and a field they share. */
const meets = (lease: Body, locale: Json, changeset: Json, field: Json) =>
  (lease["layer"] ?? null) === changeset && (lease["locale"] === null || locale === null || lease["locale"] === locale) && (lease["field"] === null || field === null || lease["field"] === field);

/**
 * A host with others at work in it: `present` (what presence.list answers), and `leases`, by entry, which its reads give and a
 * claim or a lease meets until it is taken over. The operations are added to access.mine.
 */
export function withOthers(host: Handler, { present = [], leases = {} }: { present?: readonly Json[]; leases?: { readonly [entry: string]: readonly Body[] } } = {}): Handler {
  const held = new Map(Object.entries(leases).map(([entry, list]) => [entry, [...list]]));
  return async (call: Call): Promise<Answer> => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/live`) return { status: 200, events: quietStream() };
    if (path === `${BASE}/presence`) return { status: 200, body: { items: [...present], more: false } };
    const entry = path.startsWith(`${BASE}/entries/`) ? decodeURIComponent(path.split("/")[5] ?? "") : "";
    const said = presenceAnswer(path, call);
    if (said) return said;
    const others = held.get(entry) ?? [];
    if (others.length > 0 && path === `${BASE}/entries/${encodeURIComponent(entry)}/leases` && call.method === "POST") {
      const body = (call.body ?? {}) as Body;
      const at = [body["locale"] ?? null, body["changeset"] ?? null, body["field"] ?? null] as const;
      if (body["takeOver"] === true) held.set(entry, others.filter((l) => !meets(l, ...at)));
      else if (others.some((l) => meets(l, ...at))) return { status: 200, body: leaseAnswer(entry, call, others.filter((l) => meets(l, ...at))) };
    }
    const answer = await host(call);
    if (answer === undefined || !("body" in answer) || answer.status !== 200 || !isBody(answer.body)) return answer;
    if (path === `${BASE}/access`) {
      const operations = (answer.body["operations"] ?? accessOf()["operations"]) as string[];
      return { ...answer, body: { ...answer.body, operations: [...new Set([...operations, ...liveOperations])] } };
    }
    if (others.length === 0) return answer;
    const read = isBody(answer.body["sys"]) ? answer.body : null;
    if (read && path === `${BASE}/entries/${encodeURIComponent(entry)}`) return { ...answer, body: { ...read, sys: { ...(read["sys"] as Body), leases: others } } };
    const wrote = answer.body["entry"];
    return isBody(wrote) && isBody(wrote["sys"]) ? { ...answer, body: { ...answer.body, entry: { ...wrote, sys: { ...wrote["sys"], leases: others } } } } : answer;
  };
}

function isBody(value: Json | undefined): value is Body {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** presence.report and presence.leave. */
export function presenceAnswer(path: string, call: Call): Answer {
  const at = /\/entries\/([^/]+)\/presence(\/leave)?$/.exec(path);
  if (at === null || call.method !== "POST") return undefined;
  const body = (call.body ?? {}) as Body;
  const said = { entry: decodeURIComponent(at[1]!), locale: body["locale"] ?? null, changeset: body["changeset"] ?? null };
  return { status: 200, body: at[2] ? { ...said, left: true } : { ...said, expiresAt: minutes(0.5), reportAfter: 15 } };
}
