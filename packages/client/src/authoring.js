import { AUTHORING_ROUTES } from "./authoring.gen.js";
import { AroniaError, toProblem } from "./errors.js";
export * from "./authoring.gen.js";
/** Where the Authoring API is mounted on an Aronia host. */
export const AUTHORING_API_PATH = "/api/authoring/v1";
/** The browsers' limit is 64 KiB for all such requests on their way together: this leaves room for a small one beside it. */
const KEEPALIVE_BYTES = 60_000;
/**
 * Builds the request for an operation (pure): path parameters from the input go into the path; the rest goes into
 * the query string for a GET and into the JSON body otherwise, as the host binds them.
 */
export function buildAuthoringRequest(operation, input, options) {
    const route = AUTHORING_ROUTES[operation];
    const rest = {};
    for (const [key, value] of Object.entries((input ?? {}))) {
        if (value !== undefined)
            rest[key] = value;
    }
    let path = route.path;
    for (const name of route.params) {
        const value = rest[name];
        if (value === undefined || value === null)
            throw new TypeError(`${operation} needs '${name}'.`);
        path = path.replace(`{${name}}`, encodeURIComponent(typeof value === "string" ? value : JSON.stringify(value)));
        delete rest[name];
    }
    const query = new URLSearchParams();
    let body;
    if (route.method === "GET") {
        for (const [key, value] of Object.entries(rest)) {
            if (value === null)
                continue;
            for (const item of Array.isArray(value) ? value : [value]) {
                query.append(key, typeof item === "string" ? item : typeof item === "object" ? JSON.stringify(item) : String(item));
            }
        }
    }
    else {
        body = JSON.stringify(rest);
    }
    if (options?.dryRun)
        query.set("dryRun", "true");
    const search = query.toString();
    return { method: route.method, path: search.length > 0 ? `${path}?${search}` : path, body };
}
/** An Authoring API client: every operation of the catalog, typed from its OpenAPI document; failures throw AroniaError with the problem. */
export function createAuthoringClient(options) {
    const doFetch = options.fetch ?? globalThis.fetch.bind(globalThis);
    const base = (options.baseUrl ?? "").replace(/\/$/, "") + AUTHORING_API_PATH;
    async function send(request, call, file) {
        const headers = { accept: file ? "*/*" : "application/json", ...options.headers };
        const token = await options.token();
        if (token)
            headers["authorization"] = `Bearer ${token}`;
        if (request.body !== undefined)
            headers["content-type"] = "application/json";
        if (call?.confirmToken)
            headers["aronia-confirm-token"] = call.confirmToken;
        if (call?.idempotencyKey)
            headers["idempotency-key"] = call.idempotencyKey;
        const init = { method: request.method, headers, credentials: "same-origin" };
        if (request.body !== undefined)
            init.body = request.body;
        if (call?.signal)
            init.signal = call.signal;
        if (call?.keepalive && new TextEncoder().encode(request.body ?? "").length <= KEEPALIVE_BYTES)
            init.keepalive = true;
        return doFetch(`${base}/${request.path}`, init);
    }
    return {
        async call(operation, ...args) {
            const [input, call] = args;
            const request = buildAuthoringRequest(operation, input, call);
            const file = AUTHORING_ROUTES[operation].file;
            let response = await send(request, call, file);
            if (response.status === 401 && options.onUnauthorized && (await options.onUnauthorized())) {
                response = await send(request, call, file);
            }
            // A file (uploads.file): the body itself.
            if (file && response.ok)
                return (await response.blob());
            let body = null;
            const text = await response.text();
            if (text.length > 0) {
                try {
                    body = JSON.parse(text);
                }
                catch {
                    body = null;
                }
            }
            if (!response.ok)
                throw new AroniaError(toProblem(response.status, body));
            const confirmToken = response.headers.get("aronia-confirm-token");
            if (confirmToken && call?.onConfirmToken)
                call.onConfirmToken(confirmToken);
            return body;
        },
    };
}
//# sourceMappingURL=authoring.js.map