/** The payload of a `aronia.revalidate` message. */
export interface RevalidatePayload {
    type: "aronia.revalidate";
    timestamp: string;
    data: {
        /** The cache tags to purge: `e:{id}`, `l:{site}:{type}:{locale}`, `r:{site}:{locale}`, `a:{id}`; `s:{site}` is the whole site. */
        tags: string[];
        event: {
            id: string;
            type: string;
            at: string;
        };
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
export declare class WebhookVerificationError extends Error {
    readonly name = "WebhookVerificationError";
}
/** Signs `{id}.{timestamp}.{body}` the Standard Webhooks way: `v1,<base64 HMAC-SHA256>` keyed by the secret's bytes. */
export declare function signWebhook(secret: string, id: string, timestamp: number, body: string): Promise<string>;
/**
 * Verifies a Standard Webhooks message: `webhook-id`, `webhook-timestamp` (within the tolerance) and one of the
 * `v1,` signatures in `webhook-signature` over the raw body. Throws `WebhookVerificationError` otherwise.
 */
export declare function verifyWebhook(headers: Headers, body: string, options: VerifyOptions): Promise<void>;
/** Reads a verified body as a revalidation payload, or throws `WebhookVerificationError` when it isn't one. */
export declare function parseRevalidation(body: string): RevalidatePayload;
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
export declare function createReplayGuard(toleranceSeconds?: number, max?: number): ReplayGuard;
/**
 * Handles a `revalidate` webhook: 204 once the tags are purged, 401 for a message that fails verification (Aronia
 * retries anything but 2xx with the same `webhook-id`, so a failed purge is retried too), 405 for anything but POST,
 * 413 for a body over `maxBodyBytes`. The headers and timestamp are checked before the body is read, and with a
 * `replayGuard` a message id already purged is answered 204 without purging again.
 */
export declare function handleRevalidate(request: Request, options: RevalidateHandlerOptions): Promise<Response>;
/** A revalidate handler with its own replay guard: what an adapter mounts. */
export declare function createRevalidateHandler(options: RevalidateHandlerOptions): (request: Request) => Promise<Response>;
