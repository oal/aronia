/**
 * Every failed call throws an AroniaError. Network failures and timeouts have status 0, code `unavailable` and
 * reason `unreachable` or `timeout`.
 */
export class AroniaError extends Error {
    name = "AroniaError";
    status;
    code;
    reason;
    title;
    detail;
    hint;
    fix;
    /**
     * Where the problem is: the problem's `errors` (each a JSON Pointer into the input or the entry, a code and a message),
     * empty when it names none. Not called `errors` on purpose: tools that report errors (Astro's dev overlay, for one) take
     * an error with an `errors` array for an aggregate of others and report those instead of this one.
     */
    fieldErrors;
    traceId;
    /** The problem's extension members (`stepUp`, `approvalPath`, `contentHash`, …); empty when it has none. */
    extensions;
    /** The failed response's cache tags. A resolve miss is tagged `r:{site}:{locale}`, so a 404 page can be purged. */
    cacheTags;
    constructor(problem, options) {
        super(problem.detail ?? problem.title, options?.cause === undefined ? undefined : { cause: options.cause });
        this.cacheTags = options?.cacheTags ?? [];
        this.status = problem.status;
        this.code = problem.code;
        this.reason = problem.reason;
        this.title = problem.title;
        this.detail = problem.detail;
        this.hint = problem.hint;
        this.fix = problem.fix;
        this.fieldErrors = problem.errors;
        this.traceId = problem.traceId ?? null;
        this.extensions = problem.extensions ?? {};
    }
}
/**
 * A direct read of live content the reader isn't admitted to (docs/spec/09-security.md#visibility): a REST problem or a
 * GraphQL error with the reason `restricted`. `signedIn` says whether to ask the visitor to sign in (false: 401) or to say
 * they may not read it (true: 403); `visibility` is what it needs: requirements that must all hold, each a list of names
 * (`signedIn` or groups) any of which admits a reader.
 */
export class RestrictedError extends AroniaError {
    name = "RestrictedError";
    visibility;
    signedIn;
    constructor(problem, options) {
        super(problem, options);
        const raw = problem.extensions?.["visibility"];
        this.visibility = Array.isArray(raw)
            ? raw.filter((r) => Array.isArray(r)).map((r) => r.filter((n) => typeof n === "string"))
            : [];
        this.signedIn = problem.code === "refused";
    }
}
/**
 * A read that ran out of its deadline (the page view's time limit, or the client's `deadlineMs`/`withDeadline`): an
 * AroniaError with status 0, code `unavailable` and reason `deadline`. The site can tell it apart with `isDeadlineError`
 * and answer as it does for a CMS that can't be reached (a 503, say).
 */
export class DeadlineError extends AroniaError {
    name = "DeadlineError";
}
/** True when `error` is a DeadlineError: a read that ran out of its total time limit, not a single attempt's timeout. */
export function isDeadlineError(error) {
    return error instanceof DeadlineError;
}
/** The error a problem throws: a RestrictedError for `restricted`, an AroniaError otherwise. */
export function problemError(problem, options) {
    return problem.reason === "restricted" ? new RestrictedError(problem, options) : new AroniaError(problem, options);
}
/** True when `error` is a RestrictedError: live content the visitor may read once signed in (or in another group). */
export function isRestrictedError(error) {
    return error instanceof RestrictedError;
}
/** True when `error` is an AroniaError, optionally with the given code. */
export function isAroniaError(error, code) {
    return error instanceof AroniaError && (code === undefined || error.code === code);
}
const CODES = [
    "usage",
    "unauthenticated",
    "refused",
    "not_found",
    "conflict",
    "validation",
    "needs_confirmation",
    "rate_limited",
    "unavailable",
    "internal",
];
/** The code for a status when a response carries no problem body. */
export function codeForStatus(status) {
    switch (status) {
        case 400:
            return "usage";
        case 401:
            return "unauthenticated";
        case 403:
            return "refused";
        case 404:
            return "not_found";
        case 409:
            return "conflict";
        case 422:
            return "validation";
        case 428:
            return "needs_confirmation";
        case 429:
            return "rate_limited";
        case 502:
        case 503:
        case 504:
            return "unavailable";
        default:
            return "internal";
    }
}
/** Reads a problem body defensively: whatever the server sent, the result has the documented shape. */
export function toProblem(status, body) {
    const o = typeof body === "object" && body !== null ? body : {};
    const str = (v) => (typeof v === "string" ? v : null);
    const code = CODES.find((c) => c === o["code"]) ?? codeForStatus(status);
    const problem = {
        title: str(o["title"]) ?? `The request failed with HTTP ${status}`,
        status,
        code,
        reason: str(o["reason"]),
        detail: str(o["detail"]),
        hint: str(o["hint"]),
        fix: isFix(o["fix"]) ? o["fix"] : null,
        errors: Array.isArray(o["errors"]) ? o["errors"] : [],
    };
    const traceId = str(o["traceId"]);
    if (traceId !== null)
        problem.traceId = traceId;
    const extensions = {};
    for (const [key, value] of Object.entries(o)) {
        if (!KNOWN.has(key) && isJson(value))
            extensions[key] = value;
    }
    if (Object.keys(extensions).length > 0)
        problem.extensions = extensions;
    return problem;
}
const KNOWN = new Set(["type", "title", "status", "code", "reason", "detail", "hint", "fix", "errors", "traceId", "instance"]);
function isJson(value) {
    if (value === null || typeof value === "string" || typeof value === "number" || typeof value === "boolean")
        return true;
    if (Array.isArray(value))
        return value.every(isJson);
    return typeof value === "object" && Object.values(value).every(isJson);
}
function isFix(value) {
    return (typeof value === "object" &&
        value !== null &&
        typeof value.operation === "string" &&
        typeof value.input === "object");
}
//# sourceMappingURL=errors.js.map