// People for the demonstration's worlds: users.list, roles.list and the actions that change them, kept in memory for
// the life of the page. A demonstration host: no rule of the core is checked beyond what the forms check themselves.
import type { Answer, Call, Json } from "../testing/fakeHost.js";

const BASE = "/api/authoring/v1";

type Row = { [key: string]: Json };

const ok = (body: Json, token?: string): Answer => ({ status: 200, body, ...(token === undefined ? {} : { headers: { "aronia-confirm-token": token } }) });
const created = (body: Json): Answer => ({ status: 201, body });
const copy = <T extends Json>(value: T): T => JSON.parse(JSON.stringify(value)) as T;

export interface PeopleHostOptions {
  /** The site the session works in (used for links the host hands out and a grant's site). */
  site: string;
  /** The public origin invitation and recovery links point at. */
  origin: string;
  rows: Json[];
  roles: Json[];
}

/** Users, roles and the actions People offers, over rows kept in memory. */
export function createPeopleHost(options: PeopleHostOptions): (call: Call) => Answer | undefined {
  const rows = copy(options.rows) as Row[];
  const roles = copy(options.roles);
  const now = (): string => new Date().toISOString();
  const inHours = (hours: number): string => new Date(Date.now() + hours * 3_600_000).toISOString();
  const rowOf = (id: unknown): Row | undefined => rows.find((r) => r["id"] === id);
  const link = (kind: "invitation" | "recovery", id: string): string => `${options.origin}/auth/${kind}?token=${kind === "invitation" ? "inv" : "rec"}_demo_${id.replace(/[^a-z0-9]/gi, "")}`;
  const userOf = (row: Row) => row;
  const rolesOf = (body: { [key: string]: Json }): Json[] => {
    const names = Array.isArray(body["roles"]) ? (body["roles"] as Json[]) : [];
    const grants = Array.isArray(body["grants"]) ? (body["grants"] as Json[]) : [];
    const out: Json[] = [];
    for (const role of names) if (typeof role === "string") out.push({ role, source: "assigned" });
    for (const grant of grants) {
      if (typeof grant !== "object" || grant === null || Array.isArray(grant)) continue;
      const g = grant as { [key: string]: Json };
      const role = g["role"];
      if (typeof role !== "string") continue;
      const limits: { [key: string]: Json } = {};
      if (g["site"] !== undefined && g["site"] !== null) limits["site"] = g["site"];
      if (g["subtree"] !== undefined && g["subtree"] !== null) limits["subtree"] = g["subtree"];
      if (g["types"] !== undefined && g["types"] !== null) limits["types"] = g["types"];
      if (g["locales"] !== undefined && g["locales"] !== null) limits["locales"] = g["locales"];
      if (g["ownOnly"] !== undefined && g["ownOnly"] !== null) limits["ownOnly"] = g["ownOnly"];
      out.push({ role, source: "assigned", ...(Object.keys(limits).length > 0 ? { limits } : {}) });
    }
    return out;
  };

  return (call: Call): Answer | undefined => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const body = (call.body ?? {}) as { [key: string]: Json };
    const dry = url.searchParams.get("dryRun") === "true";

    if (path === `${BASE}/roles` && call.method === "GET") return ok({ items: roles });

    if (path === `${BASE}/users` && call.method === "GET") {
      const q = (url.searchParams.get("q") ?? "").toLowerCase();
      const state = url.searchParams.get("state");
      const after = url.searchParams.get("after");
      const limit = Math.max(1, Number(url.searchParams.get("limit") ?? "50") || 50);
      const filtered = rows.filter((r) => {
        const matches = q.length === 0 || [r["id"], r["email"], r["name"]].some((v) => typeof v === "string" && v.toLowerCase().includes(q));
        return matches && (state === null || r["state"] === state);
      });
      const start = after === null ? 0 : Math.max(0, filtered.findIndex((r) => r["id"] === after) + 1);
      const page = filtered.slice(start, start + limit);
      const next = start + limit < filtered.length ? (filtered[start + limit]?.["id"] ?? null) : null;
      return ok({ items: page, next });
    }

    if (path === `${BASE}/users` && call.method === "POST") {
      const email = typeof body["email"] === "string" ? body["email"] : "";
      if (email.length === 0) return { status: 400, body: { type: "about:blank", title: "Refused", status: 400, code: "bad_input", reason: "emailRequired", detail: "An email address is required.", hint: "Enter the person's email address." } };
      const existing = rows.find((r) => r["email"] === email);
      const invited: Row = existing ?? {
        id: email,
        email,
        name: typeof body["name"] === "string" && body["name"].length > 0 ? body["name"] : null,
        state: "invited",
        roles: rolesOf(body),
        signIn: { passkeys: 0, password: false, providers: [] },
        createdAt: now(),
        lastSignInAt: null,
        invitedAt: now(),
        disabledAt: null,
        invitationExpiresAt: inHours(24 * 7),
      };
      if (existing) {
        existing["state"] = "invited";
        existing["invitedAt"] = now();
        existing["invitationExpiresAt"] = inHours(24 * 7);
        if (Array.isArray(body["roles"]) || Array.isArray(body["grants"])) existing["roles"] = rolesOf(body);
      }
      const delivery = body["delivery"];
      const wantsLink = delivery === "link";
      if (dry) return ok({ user: invited, sentTo: null, expiresAt: invited["invitationExpiresAt"] ?? inHours(24), link: null }, `ct_invite_${invited["id"] as string}`);
      if (existing === undefined) rows.push(invited);
      if (wantsLink) return created({ user: invited, sentTo: null, expiresAt: invited["invitationExpiresAt"] ?? inHours(24), link: link("invitation", invited["id"] as string) });
      return created({ user: invited, sentTo: email, expiresAt: invited["invitationExpiresAt"] ?? inHours(24), link: null });
    }

    const userPath = path.startsWith(`${BASE}/users/`) ? path.slice(`${BASE}/users/`.length).split("/") : null;
    if (userPath === null) return undefined;
    const id = decodeURIComponent(userPath[0] ?? "");
    if (id === "me") return undefined;
    const row = rowOf(id);
    if (userPath.length === 1 && call.method === "GET") return row ? ok(row) : undefined;
    if (!row) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "userNotFound", detail: "No user has that id.", hint: "List the people." } };
    const action = userPath[1] ?? "";

    if (action === "roles" && call.method === "PUT" && userPath.length === 2) {
      const held = (row["roles"] as Json[]).filter((r) => (r as Row)["source"] !== "assigned");
      row["roles"] = [...held, ...rolesOf(body)];
      return ok(userOf(row));
    }
    if (action === "disable" && call.method === "POST") {
      if (dry) return ok({ user: row, tokens: 1, connections: 1, sessions: 2 }, "ct_disable");
      row["state"] = "disabled";
      row["disabledAt"] = now();
      return ok({ user: row, tokens: 1, connections: 1, sessions: 2 });
    }
    if (action === "enable" && call.method === "POST") {
      row["state"] = "active";
      row["disabledAt"] = null;
      return ok(userOf(row));
    }
    if (action === "delete" && call.method === "POST") {
      if (dry) return ok({ user: row }, "ct_delete");
      const at = rows.indexOf(row);
      if (at >= 0) rows.splice(at, 1);
      return ok({ user: id, deleted: true });
    }
    if (action === "recover" && call.method === "POST") {
      const wantsLink = body["delivery"] === "link";
      if (dry) return ok({ user: row, sentTo: null, expiresAt: inHours(1), link: null }, `ct_recover_${id}`);
      if (wantsLink) return ok({ user: row, sentTo: null, expiresAt: inHours(1), link: link("recovery", id) });
      return ok({ user: row, sentTo: row["email"] ?? id, expiresAt: inHours(1), link: null });
    }
    if (action === "invitation" && userPath[2] === "revoke" && call.method === "POST") {
      const at = rows.indexOf(row);
      if (at >= 0) rows.splice(at, 1);
      return ok(userOf(row));
    }
    return undefined;
  };
}

/** The roles the demonstration's roles page lists. */
export const demoRoles: Json[] = [
  { name: "admin", permissions: ["*"], source: "builtIn" },
  { name: "editor", permissions: ["content.read", "content.write", "content.publish"], source: "builtIn" },
  { name: "author", permissions: ["content.read", "content.write"], source: "builtIn" },
  { name: "viewer", permissions: ["content.read"], source: "builtIn" },
];
