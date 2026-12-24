// Settings for the demonstration's worlds: the person's language, passkeys and connections, kept in memory for the
// life of the page. Adding a passkey needs a real WebAuthn ceremony, so it answers with a friendly problem instead.
import type { Answer, Call, Json } from "../testing/fakeHost.js";

const BASE = "/api/authoring/v1";

type Row = { [key: string]: Json };

const ok = (body: Json, token?: string): Answer => ({ status: 200, body, ...(token === undefined ? {} : { headers: { "aronia-confirm-token": token } }) });
const copy = <T extends Json>(value: T): T => JSON.parse(JSON.stringify(value)) as T;
const problem = (status: number, code: string, reason: string, detail: string, hint: string): Answer => ({
  status,
  body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint },
});

export interface SettingsState {
  language: string | null;
}

export interface SettingsHostOptions {
  /** The person signed in (their connections are the ones listed without `all`). */
  actorId: string;
  passkeys: Json[];
  connections: Json[];
  state: SettingsState;
}

/** Passkeys, connections and the language preference, over state kept in memory. */
export function createSettingsHost(options: SettingsHostOptions): (call: Call) => Answer | undefined {
  const passkeys = copy(options.passkeys) as Row[];
  const connections = copy(options.connections) as Row[];
  const now = (): string => new Date().toISOString();
  const passkeyList = (): Json => ({
    items: passkeys,
    signIn: { passkeys: passkeys.length, password: false, providers: [] },
  });
  const connectionView = (c: Row): Json => ({ ...c, user: c["user"] ?? options.actorId });

  return (call: Call): Answer | undefined => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const body = (call.body ?? {}) as { [key: string]: Json };
    const dry = url.searchParams.get("dryRun") === "true";

    if (path === `${BASE}/passkeys` && call.method === "GET") return ok(passkeyList());

    if (path === `${BASE}/passkeys/options` && call.method === "POST") {
      return problem(403, "refused", "passkeyUnavailable", "Adding a passkey needs a real passkey in this browser, which the demonstration can't do.", "Use one of the passkeys listed here; this is demonstration content.");
    }
    if (path === `${BASE}/passkeys` && call.method === "POST") {
      return problem(403, "refused", "passkeyUnavailable", "Adding a passkey needs a real passkey in this browser, which the demonstration can't do.", "Use one of the passkeys listed here; this is demonstration content.");
    }
    const keyDelete = new RegExp(`^${BASE}/passkeys/([^/]+)/delete$`).exec(path);
    if (keyDelete && call.method === "POST") {
      const id = decodeURIComponent(keyDelete[1] ?? "");
      const at = passkeys.findIndex((p) => p["id"] === id);
      if (at < 0) return problem(404, "not_found", "passkeyNotFound", "No passkey has that id.", "Reload the list.");
      if (dry) return ok(passkeyList(), "ct_passkey_delete");
      const [removed] = passkeys.splice(at, 1);
      return ok(removed?.["current"] === true ? { ...(passkeyList() as Row), signedOut: true } : passkeyList());
    }

    if (path === `${BASE}/connections` && call.method === "GET") {
      const everyone = url.searchParams.get("all") === "true";
      const ended = url.searchParams.get("ended") === "true";
      const items = connections.filter((c) => (everyone || c["user"] === options.actorId) && (ended || c["revokedAt"] === null));
      return ok({ items: items.map(connectionView), next: null });
    }
    const revoke = new RegExp(`^${BASE}/connections/([^/]+)/revoke$`).exec(path);
    if (revoke && call.method === "POST") {
      const id = decodeURIComponent(revoke[1] ?? "");
      const connection = connections.find((c) => c["id"] === id);
      if (!connection) return problem(404, "not_found", "connectionNotFound", "No connection has that id.", "Reload the list.");
      if (dry) return ok(connectionView(connection), "ct_connection_revoke");
      connection["revokedAt"] = now();
      return ok(connectionView(connection));
    }

    if (path === `${BASE}/users/me/preferences` && call.method === "PUT") {
      const language = typeof body["language"] === "string" && body["language"].length > 0 ? body["language"] : null;
      if (!dry) options.state.language = language;
      return ok({ language });
    }
    return undefined;
  };
}
