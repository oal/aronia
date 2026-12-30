import { type AuthoringOperationName, type AuthoringOperations } from "./authoring.gen.js";
export * from "./authoring.gen.js";
/** Where the Authoring API is mounted on an Aronia host. */
export declare const AUTHORING_API_PATH = "/api/authoring/v1";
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
type InputArgs<K extends AuthoringOperationName> = {
    [key: string]: never;
} extends AuthoringInput<K> ? [input?: AuthoringInput<K>, options?: AuthoringCallOptions] : [input: AuthoringInput<K>, options?: AuthoringCallOptions];
/** The Authoring API, one typed call per operation of the catalog (docs/spec/06-api.md). */
export interface AuthoringClient {
    call<K extends AuthoringOperationName>(operation: K, ...args: InputArgs<K>): Promise<AuthoringResult<K>>;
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
export declare function buildAuthoringRequest<K extends AuthoringOperationName>(operation: K, input: AuthoringInput<K> | undefined, options?: AuthoringCallOptions): AuthoringRequest;
/** An Authoring API client: every operation of the catalog, typed from its OpenAPI document; failures throw AroniaError with the problem. */
export declare function createAuthoringClient(options: AuthoringClientOptions): AuthoringClient;
