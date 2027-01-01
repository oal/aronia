// The fake Aronia host the tests and the stories share: the session token endpoint, sign-out, and Authoring API routes
// answered by a handler (then defaults), with the admin's services and providers wired to it. Never imported by the
// app (src/main.tsx), so it stays out of the production bundle.
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { authoringFor, previewCheckerFor, previewResolverFor, uploaderFor } from "../src/api.js";
import { AppProvider, AppRoot, type AppServices } from "../src/app.js";
import { assistantClientFor, type AssistantConfig } from "../src/assistant/wire.js";
import type { AdminExtensionConfig } from "../src/config.js";
import { BUNDLED_LANGUAGES, type UiLanguage } from "../src/i18n/i18n.js";
import { faviconsFor, type Favicons } from "../src/model/favicons.js";
import { presenceAnswer, quietStream } from "./live.js";
import { publishingTogether } from "./publishTogether.js";
import { Session, type SessionEnvironment } from "../src/session.js";

export type Json = string | number | boolean | null | Json[] | { [key: string]: Json };

/** A recorded call to the fake host. */
export interface Call {
  method: string;
  path: string;
  body: Json | null;
  authorization: string | null;
  /** The Idempotency-Key header, when the call sent one. */
  idempotencyKey: string | null;
  /** A multipart body's file (an upload). */
  file: string | null;
  /** The Aronia-Confirm-Token header, when the call sent one. */
  confirmToken: string | null;
  /** The request outlives the page that makes it. */
  keepalive?: true;
  /** The Range header, when the call sent one (a media element or a ranged read). */
  range?: string | null;
}

/**
 * One step of a scripted assistant turn: an event the host streams (`event` and its JSON `data`), or a promise the stream
 * waits on before going on (a test holds the turn there, as a model that is still thinking).
 */
export type TurnStep = { event: string; data: Json; /** The event's own id, which a stream goes on from. */ id?: string } | { wait: Promise<unknown> };

/**
 * A response: its status, JSON body and any extra headers (a dry run's `aronia-confirm-token`); or an assistant turn's
 * event stream (`events`), sent as server-sent events step by step. A stream stops when the request is aborted. Or a
 * file served beside the page (`file`, its address): its bytes are fetched when asked for. Or raw bytes (`bytes`), as
 * a media file is served.
 */
export type Answer =
  | { status: number; body: Json; headers?: { [name: string]: string } }
  | { status: number; bytes: Uint8Array; headers?: { [name: string]: string }; body?: never }
  | { status: 200; events: readonly TurnStep[]; body?: never }
  | { status: 200; file: string; body?: never }
  | undefined;

/** `entries.find`'s and `entries.search`'s `q` in the easy cases: every word somewhere in the text, in any order. */
export const hasWords = (text: string | null | undefined, q: string): boolean => {
  const within = (text ?? "").toLowerCase();
  return q.toLowerCase().split(/\s+/).every((word) => within.includes(word));
};

/** Answers a call, now or later (a promise lets a test hold a response back). */
export type Handler = (call: Call) => Answer | Promise<Answer>;

const BASE = "/api/authoring/v1";

/** The client of the admin's own sessions, as the host names it (AuthorizationServer.SessionClientName): what a person does here has it. */
export const ADMIN_CLIENT = "aronia-admin";

/** access.mine as the fake host answers by default: Ola, a person who may approve, with no language chosen. */
export function accessOf(overrides: { [key: string]: Json } = {}): { [key: string]: Json } {
  return {
    actor: { kind: "user", id: "ola@example.com", name: "Ola Nordmann", client: ADMIN_CLIENT, agent: false },
    scopes: ["content:read", "content:write", "content:publish", "admin"],
    permissions: ["content.read", "content.write", "content.publish", "content.visibility", "changesets.approve", "tokens.manage", "users.manage"],
    publishDirectly: true,
    publishApproval: null,
    approve: true,
    sites: [{ site: "main", types: [] }],
    operations: ["access.mine", "changesets.approve", "changesets.get", "changesets.list", "changesets.reject", "entries.find", "schema.get", "sites.list", "users.setPreferences"],
    preferences: { language: null },
    ...overrides,
  };
}

/** What the fake host answers when the test's handler doesn't: access.mine, sites.list, checkpoints and empty lists. */
function defaults(call: Call): Answer {
  const url = new URL(call.path, "https://cms.example.com");
  // A checkpoint, which a conflict's choice makes of the text that isn't chosen.
  if (call.method === "POST" && /\/entries\/[^/]+\/checkpoints$/.test(url.pathname)) return { status: 201, body: { versions: [], dryRun: false } };
  const said = presenceAnswer(url.pathname, call);
  if (said) return said;
  switch (url.pathname) {
    case `${BASE}/live`:
      return { status: 200, events: quietStream() };
    case `${BASE}/presence`:
      return { status: 200, body: { items: [], more: false } };
    case `${BASE}/access`:
      return { status: 200, body: accessOf() };
    case `${BASE}/sites`:
      return { status: 200, body: { items: [{ id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false }] } };
    case `${BASE}/changesets`:
      return { status: 200, body: { items: [], next: null } };
    case `${BASE}/entries`:
      return { status: 200, body: { items: [], next: null } };
    case `${BASE}/assistant`:
      return { status: 200, body: { on: true, off: null, models: ["default"], defaultModel: "default", budget: null } };
    default:
      return undefined;
  }
}

const OLA = { id: "ola@example.com", name: "Ola Nordmann", email: "ola@example.com" };

/** Whose session the fake host has (Ola's by default), and what its answer waits for (a session that loads late). */
export interface SignedIn {
  user?: { readonly id: string; readonly name: string; readonly email: string };
  signedIn?: Promise<unknown>;
}

/** Entries and summaries with an address where the handler gives none: the one they are published at, as a page whose drafts don't move it has. */
export function withAddresses(body: Json): Json {
  if (Array.isArray(body)) return body.map(withAddresses);
  if (body === null || typeof body !== "object") return body;
  const out = Object.fromEntries(Object.entries(body).map(([key, value]) => [key, withAddresses(value)]));
  return "url" in out && "locales" in out && "title" in out && !("address" in out) && !("depth" in out) ? { ...out, address: out["url"]! } : out;
}

/** A fake Aronia host: the session token endpoint, sign-out, and Authoring API routes answered by `handle` (then defaults). */
export function fakeHost(answers: Handler, { user = OLA, signedIn }: SignedIn = {}) {
  const handle = publishingTogether(answers);
  const calls: Call[] = [];
  const navigated: string[] = [];
  let tokens = 0;
  const fetchImpl: typeof fetch = async (input, init) => {
    const url = new URL(String(input), "https://cms.example.com");
    const text = typeof init?.body === "string" ? init.body : null;
    const call: Call = {
      method: init?.method ?? "GET",
      path: url.pathname + url.search,
      body: text ? (JSON.parse(text) as Json) : null,
      authorization: new Headers(init?.headers).get("authorization"),
      idempotencyKey: new Headers(init?.headers).get("idempotency-key"),
      file: init?.body instanceof FormData ? ((init.body.get("file") as File | null)?.name ?? null) : null,
      confirmToken: new Headers(init?.headers).get("aronia-confirm-token"),
      range: new Headers(init?.headers).get("range"),
      ...(init?.keepalive ? { keepalive: true as const } : {}),
    };
    calls.push(call);
    if (url.pathname === "/auth/session/token") {
      await signedIn;
      tokens++;
      return json(200, {
        access_token: `aro_${tokens}`,
        expires_in: 900,
        csrf: "csrf-1",
        user: { ...user },
        session: { method: "passkey", authenticatedAt: "2026-11-29T10:00:00Z", steppedUpAt: null, stepUpUntil: null },
      });
    }
    if (url.pathname === "/auth/signout") return new Response(null, { status: 204 });
    const answer = (await handle(call)) ?? defaults(call);
    if (answer && "events" in answer) return stream(answer.events, init?.signal ?? null);
    if (answer && "file" in answer) return fetch(answer.file, { signal: init?.signal ?? null });
    if (answer && "bytes" in answer) return new Response(answer.bytes as unknown as BodyInit, { status: answer.status, ...(answer.headers ? { headers: answer.headers } : {}) });
    return answer ? json(answer.status, withAddresses(answer.body), answer.headers) : json(404, { code: "not_found", title: "Not found", status: 404, reason: "operation" });
  };
  const env: SessionEnvironment = {
    fetch: fetchImpl,
    now: () => Date.parse("2026-11-29T10:00:00Z"),
    location: () => "/admin/",
    navigate: (url) => navigated.push(url),
  };
  return { calls, navigated, env, fetch: fetchImpl };
}

/** A scripted turn as server-sent events, written step by step; aborting the request ends it with an AbortError. */
function stream(steps: readonly TurnStep[], signal: AbortSignal | null): Response {
  const encoder = new TextEncoder();
  const aborted = () => new DOMException("The turn was stopped.", "AbortError");
  if (signal?.aborted) throw aborted();
  const body = new ReadableStream<Uint8Array>({
    async start(controller) {
      let stopped = false;
      const onAbort = () => {
        stopped = true;
        controller.error(aborted());
      };
      signal?.addEventListener("abort", onAbort, { once: true });
      for (const step of steps) {
        if (stopped) return;
        if ("wait" in step) {
          await Promise.race([step.wait, new Promise((resolve) => signal?.addEventListener("abort", resolve, { once: true }))]);
          continue;
        }
        controller.enqueue(encoder.encode(`${step.id === undefined ? "" : `id: ${step.id}\n`}event: ${step.event}\ndata: ${JSON.stringify(step.data)}\n\n`));
        // A step at a time, as a model streams.
        await new Promise((resolve) => setTimeout(resolve, 0));
      }
      signal?.removeEventListener("abort", onAbort);
      if (!stopped) controller.close();
    },
  });
  return new Response(body, { status: 200, headers: { "content-type": "text/event-stream" } });
}

/** A JSON response; a string body with its own content type (an image's SVG, say) goes as it is. */
function json(status: number, body: Json, headers: { [name: string]: string } = {}): Response {
  const type = headers["content-type"];
  if (typeof body === "string" && type !== undefined) return new Response(body, { status, headers });
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json", ...headers } });
}

export interface RenderOptions {
  /**
   * The preview address every site has where the host's sites.list doesn't give one (the host's
   * Aronia:Sites:{site}:PreviewUrl): the test's or story's preview site. Default none.
   */
  previewUrl?: string | null;
  /** The browser's languages (default `en-US`). */
  browserLanguages?: readonly string[];
  /** The languages the host ships (default both). */
  languages?: readonly UiLanguage[];
  /** `aronia-config`'s assistant (default none: the host doesn't have it on). */
  assistant?: AssistantConfig | null;
  /** Whether presence and the live stream are on in `aronia-config` (default true). */
  live?: boolean;
  /** The media types besides images the host makes thumbnails of (default none: it has no thumbnailer). */
  thumbnails?: readonly string[];
  /** Admin extensions the host registered (default none). */
  extensions?: readonly AdminExtensionConfig[];
  /**
   * Sites' favicons: by origin, the one URL its favicon loads from (a data: URL or one served beside the stories), or the
   * page's favicons as a test controls them. Default none: every site shows its letters, and nothing is fetched.
   */
  favicons?: { readonly [origin: string]: string } | Favicons;
}

/** The page's favicons for a story or test: only the URLs it names are tried, so nothing reaches the network. */
export function fakeFavicons(favicons: RenderOptions["favicons"] = {}): Favicons {
  if (isFavicons(favicons)) return favicons;
  return faviconsFor({
    urlsOf: (origin) => {
      const url = favicons[origin];
      return url !== undefined ? [url] : [];
    },
  });
}

function isFavicons(favicons: NonNullable<RenderOptions["favicons"]>): favicons is Favicons {
  return typeof (favicons as Partial<Favicons>).want === "function";
}

export type FakeHost = ReturnType<typeof fakeHost>;

/** The admin's services (session, Authoring API client, uploads, configuration) against the fake host. */
export function servicesFor(host: FakeHost, options: RenderOptions = {}): AppServices {
  const session = new Session(host.env);
  const fetchImpl = withPreview(host.fetch, options.previewUrl ?? null);
  return {
    session,
    api: authoringFor(session, fetchImpl),
    config: { languages: options.languages ?? BUNDLED_LANGUAGES, assistant: options.assistant ?? null, live: options.live ?? true, thumbnails: options.thumbnails ?? [], extensions: options.extensions ?? [] },
    navigate: host.env.navigate,
    browserLanguages: options.browserLanguages ?? ["en-US"],
    upload: uploaderFor(session, host.fetch),
    resolvePreview: previewResolverFor(host.fetch),
    checkPreview: previewCheckerFor(host.fetch),
    assistant: assistantClientFor(session, host.fetch),
    favicons: fakeFavicons(options.favicons),
  };
}

/** The fetch with sites.list's sites given `preview` where the handler says nothing about it. */
function withPreview(fetchImpl: typeof fetch, preview: string | null): typeof fetch {
  if (preview === null) return fetchImpl;
  return async (input, init) => {
    const response = await fetchImpl(input, init);
    if (new URL(String(input), "https://cms.example.com").pathname !== `${BASE}/sites` || !response.ok) return response;
    const body = (await response.json()) as { items?: { preview?: string | null; previews?: { [locale: string]: string } }[] };
    // A site the handler gave a preview of its own (or none: `preview: null`) keeps it.
    const items = (body.items ?? []).map((site) => (site.preview !== undefined ? site : { ...site, preview }));
    return new Response(JSON.stringify({ ...body, items }), { status: response.status, headers: response.headers });
  };
}

/** A query client as the tests use it: no retries, nothing kept fresh. */
export function testQueryClient(): QueryClient {
  return new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 0 } } });
}

/** What every page sits in (services, queries, the language, the site and where edits go), wired to the fake host. */
export function FakeAdmin({ services, queries, children }: { services: AppServices; queries: QueryClient; children: ReactNode }) {
  return (
    <AppProvider services={services}>
      <QueryClientProvider client={queries}>
        <AppRoot>{children}</AppRoot>
      </QueryClientProvider>
    </AppProvider>
  );
}

/** A problem body as the host answers. */
export function problem(status: number, code: string, reason: string, detail: string, hint: string, extra: { [key: string]: Json } = {}): { status: number; body: Json } {
  return { status, body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint, ...extra } };
}
