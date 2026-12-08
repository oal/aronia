// The receiving end of a `revalidate` webhook (docs/spec/07-frontend.md#caching-and-revalidation, 10 Platform):
// Standard Webhooks signatures checked with Web Crypto over the raw body, a five-minute timestamp window, and the
// payload's cache tags handed to whatever purges (an in-process page cache, a CDN's API). Framework-free: Request in,
// Response out, so any adapter mounts it as a route.

/** The payload of a `aronia.revalidate` message. */
export interface RevalidatePayload {
  type: "aronia.revalidate";
  timestamp: string;
  data: {
    /** The cache tags to purge: `e:{id}`, `l:{site}:{type}:{locale}`, `r:{site}:{locale}`, `a:{id}`; `s:{site}` is the whole site. */
    tags: string[];
    event: { id: string; type: string; at: string };
    part: number;
    parts: number;
  };
}

export interface VerifyOptions {
  /** The webhook's secret, `whsec_` and base64 (as `webhooks.create` returned it or the configuration holds it). */
  secret: string;
  /** How far the timestamp may be from now, in seconds. Default 300. */
  toleranceSeconds?: number;
  /** The current time in milliseconds (for tests). */
  now?: number;
}

/** A webhook that failed verification. */
export class WebhookVerificationError extends Error {
  override readonly name = "WebhookVerificationError";
}

function base64ToBytes(value: string): Uint8Array<ArrayBuffer> {
  const binary = atob(value);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

function bytesToBase64(bytes: Uint8Array): string {
  let binary = "";
  for (const b of bytes) binary += String.fromCharCode(b);
  return btoa(binary);
}

function timingSafeEqual(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

/** Signs `{id}.{timestamp}.{body}` the Standard Webhooks way: `v1,<base64 HMAC-SHA256>` keyed by the secret's bytes. */
export async function signWebhook(secret: string, id: string, timestamp: number, body: string): Promise<string> {
  const key = await crypto.subtle.importKey("raw", base64ToBytes(secret.startsWith("whsec_") ? secret.slice(6) : secret), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const mac = await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(`${id}.${timestamp}.${body}`));
  return `v1,${bytesToBase64(new Uint8Array(mac))}`;
}

/**
 * Verifies a Standard Webhooks message: `webhook-id`, `webhook-timestamp` (within the tolerance) and one of the
 * `v1,` signatures in `webhook-signature` over the raw body. Throws `WebhookVerificationError` otherwise.
 */
export async function verifyWebhook(headers: Headers, body: string, options: VerifyOptions): Promise<void> {
  const id = headers.get("webhook-id");
  const timestamp = headers.get("webhook-timestamp");
  const signatures = headers.get("webhook-signature");
  if (!id || !timestamp || !signatures) throw new WebhookVerificationError("The message has no Standard Webhooks headers.");
  const seconds = Number(timestamp);
  const now = (options.now ?? Date.now()) / 1000;
  if (!Number.isInteger(seconds) || Math.abs(now - seconds) > (options.toleranceSeconds ?? 300)) {
    throw new WebhookVerificationError("The message's timestamp is too far from now.");
  }
  const expected = await signWebhook(options.secret, id, seconds, body);
  if (!signatures.split(" ").some((s) => timingSafeEqual(s, expected))) {
    throw new WebhookVerificationError("No signature matches.");
  }
}

/** Reads a verified body as a revalidation payload, or throws `WebhookVerificationError` when it isn't one. */
export function parseRevalidation(body: string): RevalidatePayload {
  let value: unknown;
  try {
    value = JSON.parse(body);
  } catch {
    throw new WebhookVerificationError("The body isn't JSON.");
  }
  const payload = value as Partial<RevalidatePayload> | null;
  if (payload?.type !== "aronia.revalidate" || !Array.isArray(payload.data?.tags) || !payload.data.tags.every((t) => typeof t === "string")) {
    throw new WebhookVerificationError("The body isn't an aronia.revalidate message.");
  }
  return payload as RevalidatePayload;
}

export interface RevalidateHandlerOptions extends Omit<VerifyOptions, "now"> {
  /** Purges or revalidates the tags: an in-process cache's `purge`, a CDN's purge API, or both. */
  purge: (tags: readonly string[], payload: RevalidatePayload) => void | Promise<void>;
  /** The largest body accepted, in bytes; a larger one is refused with 413 before it is read. Default 256 KiB. */
  maxBodyBytes?: number;
  /**
   * Remembers the `webhook-id`s purged within the timestamp window, so a replayed (or redelivered) message is answered
   * 204 without purging again. `createRevalidateHandler` keeps one per handler.
   */
  replayGuard?: ReplayGuard;
  /** The current time in milliseconds (for tests). */
  now?: () => number;
}

/** Remembers message ids until they leave the timestamp window (bounded: the oldest are forgotten first). */
export interface ReplayGuard {
  seen(id: string, nowMs: number): boolean;
  remember(id: string, nowMs: number): void;
}

/** A replay guard in memory: ids are kept for the tolerance window, at most `max` of them. */
export function createReplayGuard(toleranceSeconds = 300, max = 10_000): ReplayGuard {
  const ids = new Map<string, number>();
  const prune = (nowMs: number) => {
    for (const [id, until] of ids) {
      if (until > nowMs && ids.size <= max) break;
      ids.delete(id);
    }
  };
  return {
    seen(id, nowMs) {
      prune(nowMs);
      const until = ids.get(id);
      return until !== undefined && until > nowMs;
    },
    remember(id, nowMs) {
      ids.delete(id);
      // Twice the window: a message is accepted up to the tolerance either side of now.
      ids.set(id, nowMs + toleranceSeconds * 2000);
      prune(nowMs);
    },
  };
}

class BodyTooLargeError extends Error {}

/** Reads a body as text, failing once it passes `limit` bytes (without buffering the rest). */
async function readCapped(request: Request, limit: number): Promise<string> {
  const declared = Number(request.headers.get("content-length") ?? "");
  if (Number.isFinite(declared) && declared > limit) throw new BodyTooLargeError();
  if (!request.body) return "";
  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let total = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > limit) {
      await reader.cancel();
      throw new BodyTooLargeError();
    }
    chunks.push(value);
  }
  const bytes = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    bytes.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return new TextDecoder().decode(bytes);
}

const NO_STORE = { "Cache-Control": "no-store" };

/**
 * Handles a `revalidate` webhook: 204 once the tags are purged, 401 for a message that fails verification (Aronia
 * retries anything but 2xx with the same `webhook-id`, so a failed purge is retried too), 405 for anything but POST,
 * 413 for a body over `maxBodyBytes`. The headers and timestamp are checked before the body is read, and with a
 * `replayGuard` a message id already purged is answered 204 without purging again.
 */
export async function handleRevalidate(request: Request, options: RevalidateHandlerOptions): Promise<Response> {
  if (request.method !== "POST") return new Response(null, { status: 405, headers: { Allow: "POST" } });
  const nowMs = (options.now ?? Date.now)();
  const id = request.headers.get("webhook-id");
  const timestamp = request.headers.get("webhook-timestamp");
  const seconds = Number(timestamp);
  if (!id || !timestamp || !request.headers.get("webhook-signature")) {
    return new Response("The message has no Standard Webhooks headers.", { status: 401, headers: NO_STORE });
  }
  if (!Number.isInteger(seconds) || Math.abs(nowMs / 1000 - seconds) > (options.toleranceSeconds ?? 300)) {
    return new Response("The message's timestamp is too far from now.", { status: 401, headers: NO_STORE });
  }
  let body: string;
  try {
    body = await readCapped(request, options.maxBodyBytes ?? 256 * 1024);
  } catch (error) {
    if (error instanceof BodyTooLargeError) return new Response("The message is too large.", { status: 413, headers: NO_STORE });
    throw error;
  }
  try {
    await verifyWebhook(request.headers, body, { secret: options.secret, now: nowMs, ...(options.toleranceSeconds !== undefined ? { toleranceSeconds: options.toleranceSeconds } : {}) });
    if (options.replayGuard?.seen(id, nowMs)) return new Response(null, { status: 204, headers: NO_STORE });
    const payload = parseRevalidation(body);
    await options.purge(payload.data.tags, payload);
    options.replayGuard?.remember(id, nowMs);
    return new Response(null, { status: 204, headers: NO_STORE });
  } catch (error) {
    if (error instanceof WebhookVerificationError) {
      return new Response(error.message, { status: 401, headers: NO_STORE });
    }
    throw error;
  }
}

/** A revalidate handler with its own replay guard: what an adapter mounts. */
export function createRevalidateHandler(options: RevalidateHandlerOptions): (request: Request) => Promise<Response> {
  const replayGuard = options.replayGuard ?? createReplayGuard(options.toleranceSeconds ?? 300);
  return (request) => handleRevalidate(request, { ...options, replayGuard });
}
