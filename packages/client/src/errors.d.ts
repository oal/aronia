/** The problem codes of the API (docs/spec/06-api.md#errors). */
export type ProblemCode = "usage" | "unauthenticated" | "refused" | "not_found" | "conflict" | "validation" | "needs_confirmation" | "rate_limited" | "unavailable" | "internal";
/** A field-scoped problem, addressed by JSON Pointer. */
export interface ProblemError {
    pointer: string;
    code: string;
    message: string;
    /** A publish check's title in English and Norwegian, shown in the admin's UI language; omitted when none. */
    title?: {
        en: string;
        nb: string;
    };
    /** A publish check error's longer explanation in English; omitted when none. */
    detail?: string;
    /** A publish check error's hint in English; omitted when none. */
    hint?: string;
    /** Publishing's field problems: the entry the field belongs to. */
    entry?: string;
    /** Publishing's field problems: the variant's locale (none for a field of the invariant part). */
    locale?: string;
    /** A reference problem's other end: for `requiredRefNotLive`, the entry that must be live first; for `targetLanguageMissing`, the target that must get the language. */
    target?: string;
}
/** A machine-applicable next step: an operation with its input. */
export interface ProblemFix {
    operation: string;
    input: {
        [key: string]: JsonValue;
    };
}
export type JsonValue = string | number | boolean | null | JsonValue[] | {
    [key: string]: JsonValue;
};
/** The problem details the API returns (RFC 9457, extended with code, reason, hint and fix). */
export interface ProblemDetails {
    type?: string;
    title: string;
    status: number;
    code: ProblemCode;
    reason: string | null;
    detail: string | null;
    hint: string | null;
    fix: ProblemFix | null;
    errors: ProblemError[];
    traceId?: string;
    /** Members beyond the documented ones (a refusal's `stepUp` or `approvalPath`, a conflict's `contentHash`). */
    extensions?: {
        [key: string]: JsonValue;
    };
}
/**
 * Every failed call throws an AroniaError. Network failures and timeouts have status 0, code `unavailable` and
 * reason `unreachable` or `timeout`.
 */
export declare class AroniaError extends Error {
    readonly name: string;
    readonly status: number;
    readonly code: ProblemCode;
    readonly reason: string | null;
    readonly title: string;
    readonly detail: string | null;
    readonly hint: string | null;
    readonly fix: ProblemFix | null;
    /**
     * Where the problem is: the problem's `errors` (each a JSON Pointer into the input or the entry, a code and a message),
     * empty when it names none. Not called `errors` on purpose: tools that report errors (Astro's dev overlay, for one) take
     * an error with an `errors` array for an aggregate of others and report those instead of this one.
     */
    readonly fieldErrors: ProblemError[];
    readonly traceId: string | null;
    /** The problem's extension members (`stepUp`, `approvalPath`, `contentHash`, …); empty when it has none. */
    readonly extensions: {
        readonly [key: string]: JsonValue;
    };
    /** The failed response's cache tags. A resolve miss is tagged `r:{site}:{locale}`, so a 404 page can be purged. */
    readonly cacheTags: readonly string[];
    constructor(problem: ProblemDetails, options?: {
        cause?: unknown;
        cacheTags?: readonly string[];
    });
}
/**
 * A direct read of live content the reader isn't admitted to (docs/spec/09-security.md#visibility): a REST problem or a
 * GraphQL error with the reason `restricted`. `signedIn` says whether to ask the visitor to sign in (false: 401) or to say
 * they may not read it (true: 403); `visibility` is what it needs: requirements that must all hold, each a list of names
 * (`signedIn` or groups) any of which admits a reader.
 */
export declare class RestrictedError extends AroniaError {
    readonly name: string;
    readonly visibility: readonly (readonly string[])[];
    readonly signedIn: boolean;
    constructor(problem: ProblemDetails, options?: {
        cause?: unknown;
        cacheTags?: readonly string[];
    });
}
/**
 * A read that ran out of its deadline (the page view's time limit, or the client's `deadlineMs`/`withDeadline`): an
 * AroniaError with status 0, code `unavailable` and reason `deadline`. The site can tell it apart with `isDeadlineError`
 * and answer as it does for a CMS that can't be reached (a 503, say).
 */
export declare class DeadlineError extends AroniaError {
    readonly name: string;
}
/** True when `error` is a DeadlineError: a read that ran out of its total time limit, not a single attempt's timeout. */
export declare function isDeadlineError(error: unknown): error is DeadlineError;
/** The error a problem throws: a RestrictedError for `restricted`, an AroniaError otherwise. */
export declare function problemError(problem: ProblemDetails, options?: {
    cause?: unknown;
    cacheTags?: readonly string[];
}): AroniaError;
/** True when `error` is a RestrictedError: live content the visitor may read once signed in (or in another group). */
export declare function isRestrictedError(error: unknown): error is RestrictedError;
/** True when `error` is an AroniaError, optionally with the given code. */
export declare function isAroniaError(error: unknown, code?: ProblemCode): error is AroniaError;
/** The code for a status when a response carries no problem body. */
export declare function codeForStatus(status: number): ProblemCode;
/** Reads a problem body defensively: whatever the server sent, the result has the documented shape. */
export declare function toProblem(status: number, body: unknown): ProblemDetails;
