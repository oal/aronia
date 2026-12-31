import { AUTHORING_ROUTES, type AuthoringOperationName, type AuthoringOperations } from "./authoring.gen.js";
import { AroniaError, toProblem, type JsonValue } from "./errors.js";

export * from "./authoring.gen.js";

/** Where the Authoring API is mounted on an Aronia host. */
export const AUTHORING_API_PATH = "/api/authoring/v1";

/** An operation's input. */
export type AuthoringInput<K extends AuthoringOperationName> = AuthoringOperations[K]["input"];

/** An operation's result. */
export type AuthoringResult<K extends AuthoringOperationName> = AuthoringOperations[K]["result"];

export interface AuthoringClientOptions {
  /** The host's origin (`https://cms.example.com`); empty for the same origin (a page the host serves). */
  baseUrl?: string;
  /** The bearer token for each call (a session-bound token on the host's pages); null sends none. */
  token: () => string | null | Promise<string | null>;
  /**
   * Called once when a call answers 401 (the token expired, say): refresh it and return true to repeat the call with
   * the new token, or false to fail with the problem.
   */
  onUnauthorized?: () => Promise<boolean>;
  fetch?: typeof fetch;
  headers?: Record<string, string>;
}

export interface AuthoringCallOptions {
  /** Run for real in a transaction that is rolled back (where the operation supports it). */
  dryRun?: boolean;
  /** The confirm token from a dry run of the same call, where the policy asks for one. */
  confirmToken?: string;
  /** Called with the confirm token a dry run returns (the `Aronia-Confirm-Token` header), to send with the real call. */
  onConfirmToken?: (token: string) => void;
  idempotencyKey?: string;
  signal?: AbortSignal;
  /** Let the request outlive the page that makes it (a save as the tab closes). A body over the browser's limit for that goes as usual. */
  keepalive?: boolean;
}

/** The browsers' limit is 64 KiB for all such requests on their way together: this leaves room for a small one beside it. */
const KEEPALIVE_BYTES = 60_000;

type InputArgs<K extends AuthoringOperationName> = { [key: string]: never } extends AuthoringInput<K>
  ? [input?: AuthoringInput<K>, options?: AuthoringCallOptions]
  : [input: AuthoringInput<K>, options?: AuthoringCallOptions];

export interface AuthoringStreamOptions {
  /** Stops reading the stream. */
  signal?: AbortSignal;
  /** The last event id received, sent as Last-Event-ID so the host resumes after it. */
  lastEventId?: string;
}

/** The Authoring API, one typed call per operation of the catalog (docs/spec/06-api.md). */
export interface AuthoringClient {
  call<K extends AuthoringOperationName>(operation: K, ...args: InputArgs<K>): Promise<AuthoringResult<K>>;
  /**
   * Opens an operation that answers with a live server-sent event stream (live.stream) and returns the open
   * Response, whose body is read event by event. Errors throw AroniaError with the problem.
   */
  stream<K extends AuthoringOperationName>(operation: K, input: AuthoringInput<K> | undefined, options?: AuthoringStreamOptions): Promise<Response>;
}

/** A call as an HTTP request: the method, the path under the API (with the query string) and the JSON body. */
export interface AuthoringRequest {
  method: string;
  path: string;
  body: string | undefined;
}

/**
 * Builds the request for an operation (pure): path parameters from the input go into the path; the rest goes into
 * the query string for a GET and into the JSON body otherwise, as the host binds them.
 */
export function buildAuthoringRequest<K extends AuthoringOperationName>(operation: K, input: AuthoringInput<K> | undefined, options?: AuthoringCallOptions): AuthoringRequest {
  const route = AUTHORING_ROUTES[operation];
  const rest: { [key: string]: JsonValue } = {};
  for (const [key, value] of Object.entries((input ?? {}) as { [key: string]: JsonValue | undefined })) {
    if (value !== undefined) rest[key] = value;
  }
  let path: string = route.path;
  for (const name of route.params) {
    const value = rest[name];
    if (value === undefined || value === null) throw new TypeError(`${operation} needs '${name}'.`);
    path = path.replace(`{${name}}`, encodeURIComponent(typeof value === "string" ? value : JSON.stringify(value)));
    delete rest[name];
  }
  const query = new URLSearchParams();
  let body: string | undefined;
  if (route.method === "GET") {
    for (const [key, value] of Object.entries(rest)) {
      if (value === null) continue;
      for (const item of Array.isArray(value) ? value : [value]) {
        query.append(key, typeof item === "string" ? item : typeof item === "object" ? JSON.stringify(item) : String(item));
      }
    }
  } else {
    body = JSON.stringify(rest);
  }
  if (options?.dryRun) query.set("dryRun", "true");
  const search = query.toString();
  return { method: route.method, path: search.length > 0 ? `${path}?${search}` : path, body };
}

/** An Authoring API client: every operation of the catalog, typed from its OpenAPI document; failures throw AroniaError with the problem. */
export function createAuthoringClient(options: AuthoringClientOptions): AuthoringClient {
  const doFetch = options.fetch ?? globalThis.fetch.bind(globalThis);
  const base = (options.baseUrl ?? "").replace(/\/$/, "") + AUTHORING_API_PATH;

  async function send(request: AuthoringRequest, call: AuthoringCallOptions | undefined, accept: "json" | "file" | "stream", extra?: Record<string, string>): Promise<Response> {
    const headers: Record<string, string> = {
      accept: accept === "file" ? "*/*" : accept === "stream" ? "text/event-stream" : "application/json",
      ...options.headers,
      ...extra,
    };
    const token = await options.token();
    if (token) headers["authorization"] = `Bearer ${token}`;
    if (request.body !== undefined) headers["content-type"] = "application/json";
    if (call?.confirmToken) headers["aronia-confirm-token"] = call.confirmToken;
    if (call?.idempotencyKey) headers["idempotency-key"] = call.idempotencyKey;
    const init: RequestInit = { method: request.method, headers, credentials: "same-origin" };
    if (request.body !== undefined) init.body = request.body;
    if (call?.signal) init.signal = call.signal;
    if (call?.keepalive && new TextEncoder().encode(request.body ?? "").length <= KEEPALIVE_BYTES) init.keepalive = true;
    return doFetch(`${base}/${request.path}`, init);
  }

  return {
    async stream<K extends AuthoringOperationName>(operation: K, input: AuthoringInput<K> | undefined, streamOptions?: AuthoringStreamOptions): Promise<Response> {
      const call: AuthoringCallOptions | undefined = streamOptions?.signal ? { signal: streamOptions.signal } : undefined;
      const request = buildAuthoringRequest(operation, input, call);
      const extra: Record<string, string> = {};
      if (streamOptions?.lastEventId) extra["Last-Event-ID"] = streamOptions.lastEventId;
      let response = await send(request, call, "stream", extra);
      if (response.status === 401 && options.onUnauthorized && (await options.onUnauthorized())) {
        response = await send(request, call, "stream", extra);
      }
      if (!response.ok) {
        let body: unknown = null;
        const text = await response.text();
        if (text.length > 0) {
          try {
            body = JSON.parse(text);
          } catch {
            body = null;
          }
        }
        throw new AroniaError(toProblem(response.status, body));
      }
      return response;
    },

    async call<K extends AuthoringOperationName>(operation: K, ...args: InputArgs<K>): Promise<AuthoringResult<K>> {
      const [input, call] = args;
      const request = buildAuthoringRequest(operation, input, call);
      const file = AUTHORING_ROUTES[operation].file;
      let response = await send(request, call, file ? "file" : "json");
      if (response.status === 401 && options.onUnauthorized && (await options.onUnauthorized())) {
        response = await send(request, call, file ? "file" : "json");
      }
      // A file (uploads.file): the body itself.
      if (file && response.ok) return (await response.blob()) as AuthoringResult<K>;
      let body: unknown = null;
      const text = await response.text();
      if (text.length > 0) {
        try {
          body = JSON.parse(text);
        } catch {
          body = null;
        }
      }
      if (!response.ok) throw new AroniaError(toProblem(response.status, body));
      const confirmToken = response.headers.get("aronia-confirm-token");
      if (confirmToken && call?.onConfirmToken) call.onConfirmToken(confirmToken);
      return body as AuthoringResult<K>;
    },
  };
}
