// The site's side of POST /__aronia/form (docs/spec/14-forms.md#address-and-origin and #answers), framework-free so
// every front end uses one implementation. The cases are tests/fixtures/forms/{answers,origin,bodies}.json.

import { readSubmission, FormBodyError, isJsonContentType, mediaTypeOf, newSubmissionId } from "./body.js";
import { sentCookieHeader, SENT_QUERY, newSentQueryValue } from "./cookie.js";
import { FORM_ENDPOINT, type FormPost } from "./context.js";
import { messagesFor, type FormMessages, type FormMessagesInput } from "./messages.js";
import { isLocalPath } from "./path.js";
import { isSameOriginPost, withParameter } from "./origin.js";

/** The CMS's endpoint a site's server sends a submission to. */
export const CMS_SUBMIT_PATH = "/api/authoring/v1/forms/submit";
/** The header a site sends the visitor's address in, for the rate limit and a spam check only. */
export const VISITOR_ADDRESS_HEADER = "Aronia-Visitor-Address";
/** The header a site sends the visitor's visibility groups in. */
export const VISITOR_GROUPS_HEADER = "Aronia-Visitor-Groups";
/** The most a site waits for the CMS, in milliseconds: the default and the maximum. */
export const MAX_CMS_TIMEOUT_MS = 10_000;
const MAX_ANSWER_BYTES = 256 * 1024;

/** What the CMS made of a submission, before it is written as a JSON answer or as a page. */
export interface FormOutcome {
  kind: "sent" | "problems" | "too-many" | "cms-unavailable" | "unavailable" | "too-large" | "malformed";
  successMessage?: string | null;
  successPage?: string | null;
  problems?: Record<string, string>;
  retryAfter?: string | null;
}

/** What the endpoint needs from the site. */
export interface FormEndpointOptions {
  /** The CMS's origin, or its whole submit URL. */
  cmsUrl: string | (() => string);
  /** A fetch implementation. Defaults to the global fetch. */
  fetch?: typeof fetch;
  /** The service token with the scope `forms:submit`. */
  token: string | (() => string | undefined);
  /** The site to submit as. Default `main`. */
  site?: string | ((request: Request, previewToken: string | null) => string | Promise<string>);
  /**
   * The visitor's address, for the rate limit and a spam check only. No default: the site gives it, from its own
   * connection after its trusted proxy, never from a header the visitor sent.
   */
  visitorAddress: (request: Request) => string | null | undefined | Promise<string | null | undefined>;
  /**
   * The visitor's visibility groups from the site's own sign-in: an empty list is `signedIn`, null or undefined is
   * absent (a visitor who isn't signed in). Never taken from the browser's request.
   */
  visitorGroups?: (request: Request) => readonly string[] | null | undefined | Promise<readonly string[] | null | undefined>;
  /**
   * The preview the site resolved for this post, or null outside preview: its token, and the site it belongs to when
   * known. Nothing else from the preview cookie is passed on.
   */
  previewToken?: (request: Request) => string | { token: string; site?: string | null } | null | undefined | Promise<string | { token: string; site?: string | null } | null | undefined>;
  /** Draws the posted page again for a plain post that needs it (422, 429 or 503). */
  renderPage?: (request: Request, post: FormPost) => Promise<Response> | Response;
  /** Extra visitor messages by locale, or a function giving the messages for a locale. */
  messages?: FormMessagesInput | ((locale: string) => FormMessages);
  /** The most it waits for the CMS, in milliseconds. Default and maximum 10 000. */
  timeoutMs?: number;
  /** The address the endpoint answers at. Default `/__aronia/form`. */
  path?: string;
  /**
   * The site's own public origins (`https://www.example.com`), for a server behind a proxy whose request URL is an
   * internal address. `X-Forwarded-Host` is never trusted.
   */
  publicOrigins?: readonly string[];
  /** The response header a drawn-again page's cache tags are in, removed from the answer. Default `Cache-Tag`. */
  tagHeader?: string;
  /**
   * Refuses a post before its body is read, as a site's own rate limit may: returns true for too many. A JSON post
   * gets `429` `{"status":"retry"}` with no message, since the visitor's language isn't known yet.
   */
  beforeRead?: (request: Request) => boolean | Promise<boolean>;
}

const BASE_HEADERS = {
  "Cache-Control": "no-store",
  "X-Content-Type-Options": "nosniff",
  "Referrer-Policy": "strict-origin-when-cross-origin",
} as const;

function baseHeaders(extra: Record<string, string> = {}): Headers {
  const headers = new Headers(BASE_HEADERS);
  for (const [name, value] of Object.entries(extra)) headers.set(name, value);
  return headers;
}

/** A JSON answer with `no-store` and the site's protective headers. */
export function jsonAnswer(status: number, value: unknown, extra: Record<string, string> = {}): Response {
  const headers = baseHeaders({ "Content-Type": "application/json; charset=utf-8", ...extra });
  return new Response(JSON.stringify(value), { status, headers });
}

/** A bare answer: its status, `no-store` and the site's protective headers. */
export function emptyAnswer(status: number, extra: Record<string, string> = {}): Response {
  return new Response(null, { status, headers: baseHeaders(extra) });
}

/** A path or URL as a header carries it: characters outside ASCII percent-encoded in UTF-8. */
export function asciiLocation(location: string): string {
  if (/^[\x20-\x7e]*$/.test(location)) return location;
  let result = "";
  for (const char of location) {
    const code = char.codePointAt(0)!;
    if (code <= 0x7f) {
      result += char;
    } else {
      for (const byte of new TextEncoder().encode(char)) result += `%${byte.toString(16).toUpperCase().padStart(2, "0")}`;
    }
  }
  return result;
}

/** The CMS's submit address from an origin or a whole URL. */
function submitUrlOf(value: string): string {
  const url = new URL(value);
  if (url.pathname === "/" || url.pathname === "") return new URL(CMS_SUBMIT_PATH, url).toString();
  return url.toString();
}

/** Whether an answer to this request is JSON: a JSON post, or a fetch that asks for JSON. */
function wantsJson(request: Request): boolean {
  if (isJsonContentType(request.headers.get("content-type"))) return true;
  if (mediaTypeOf(request.headers.get("content-type")) === "application/x-www-form-urlencoded") return false;
  return (request.headers.get("accept") ?? "").toLowerCase().includes("application/json");
}

function problemsAsJson(problems: Record<string, string>): Record<string, string> {
  // Without a prototype, so a posted input key such as __proto__ stays an ordinary key.
  const result: Record<string, string> = Object.create(null) as Record<string, string>;
  for (const [key, value] of Object.entries(problems).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) result[key] = value;
  return result;
}

function answersAsJson(answers: Record<string, string[]>): Record<string, string | string[]> {
  // Without a prototype, so keys such as __proto__, constructor and toString stay ordinary answer keys.
  const result: Record<string, string | string[]> = Object.create(null) as Record<string, string | string[]>;
  for (const [key, values] of Object.entries(answers)) result[key] = values.length === 1 ? values[0]! : [...values];
  return result;
}

/** The page text from the CMS: empty unless it is a same-origin path. */
function localPage(value: string | null | undefined): string | null {
  return typeof value === "string" && value.length > 0 && isLocalPath(value) ? value : null;
}

/** Logs only a status or a type name: never an answer, an address or a message that could hold one. */
function warn(text: string): void {
  const { console } = globalThis as { console?: { warn(...data: unknown[]): void } };
  console?.warn(text);
}

/**
 * Sends one submission to the CMS and waits for its answer: at most 10 seconds, with the service token, the
 * visitor's address and groups. The answer is the CMS's: sent, problems, too many, unavailable or nothing.
 */
async function submit(
  request: Request,
  options: FormEndpointOptions,
  body: { id: string; form: string; locale: string; page: string; answers: Record<string, string[]>; hidden: string | null },
  site: string,
  previewToken: string | null,
): Promise<FormOutcome> {
  const token = (typeof options.token === "function" ? options.token() : options.token)?.trim();
  if (token === undefined || token.length === 0) {
    warn("Aronia: a form submission wasn't sent, since the site has no service token with the scope forms:submit; the visitor was asked to try again.");
    return { kind: "cms-unavailable" };
  }
  const asked = options.timeoutMs ?? MAX_CMS_TIMEOUT_MS;
  const timeout = Number.isFinite(asked) && asked > 0 ? Math.min(asked, MAX_CMS_TIMEOUT_MS) : MAX_CMS_TIMEOUT_MS;
  const payload: Record<string, unknown> = {
    id: body.id,
    form: body.form,
    site,
    locale: body.locale,
    page: body.page,
    answers: answersAsJson(body.answers),
  };
  if (body.hidden !== null) payload["hidden"] = body.hidden;
  if (previewToken !== null) payload["previewToken"] = previewToken;

  const headers: Record<string, string> = {
    Authorization: `Bearer ${token}`,
    "Content-Type": "application/json",
    Accept: "application/json",
  };
  try {
    const visitorAddress = await options.visitorAddress(request);
    if (typeof visitorAddress === "string" && visitorAddress.trim().length > 0) headers[VISITOR_ADDRESS_HEADER] = visitorAddress.trim();
    // In preview the visitor's groups are not looked up: the preview's own token checks what is read.
    const groups = previewToken === null && options.visitorGroups ? await options.visitorGroups(request) : null;
    if (groups !== null && groups !== undefined) headers[VISITOR_GROUPS_HEADER] = groups.length === 0 ? "signedIn" : groups.join(",");
  } catch (error) {
    const name = error instanceof Error ? error.name : typeof error;
    warn(`Aronia: the site's visitor address or groups failed for a form submission (${name}); the visitor was asked to try again.`);
    return { kind: "cms-unavailable" };
  }

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeout);
  const onAbort = () => controller.abort();
  request.signal.addEventListener("abort", onAbort, { once: true });
  try {
    const fetcher: typeof fetch = options.fetch ?? ((input, init) => globalThis.fetch(input, init));
    const cmsUrl = typeof options.cmsUrl === "function" ? options.cmsUrl() : options.cmsUrl;
    const response = await fetcher(submitUrlOf(cmsUrl), {
      method: "POST",
      headers,
      body: JSON.stringify(payload),
      redirect: "manual",
      signal: controller.signal,
    });
    const status = response.status;
    if (status === 200 || status === 422) {
      const text = await readAnswer(response);
      if (text === null) return { kind: "cms-unavailable" };
      let answer: unknown;
      try {
        answer = JSON.parse(text);
      } catch {
        return { kind: "cms-unavailable" };
      }
      if (answer === null || typeof answer !== "object" || Array.isArray(answer)) return { kind: "cms-unavailable" };
      const record = answer as Record<string, unknown>;
      if (status === 200) {
        const message = typeof record["successMessage"] === "string" ? record["successMessage"] : null;
        const page = typeof record["successPage"] === "string" ? record["successPage"] : null;
        return { kind: "sent", successMessage: message, successPage: page };
      }
      // Without a prototype, so an input key such as __proto__ stays an ordinary key.
      const problems: Record<string, string> = Object.create(null) as Record<string, string>;
      const map = record["problems"];
      if (map !== null && typeof map === "object" && !Array.isArray(map)) {
        for (const [key, value] of Object.entries(map as Record<string, unknown>)) {
          if (typeof value === "string") problems[key] = value;
        }
      }
      return { kind: "problems", problems };
    }
    if (status === 429) return { kind: "too-many", retryAfter: response.headers.get("retry-after") };
    if (status === 404) return { kind: "unavailable" };
    if (status === 413) return { kind: "too-large" };
    if (status === 400) return { kind: "malformed" };
    warn(`Aronia: the CMS didn't take a form submission (status ${status}); the visitor was asked to try again.`);
    return { kind: "cms-unavailable" };
  } catch (error) {
    const name = error instanceof Error ? error.name : typeof error;
    warn(`Aronia: sending a form submission to the CMS failed (${name}); the visitor was asked to try again.`);
    return { kind: "cms-unavailable" };
  } finally {
    clearTimeout(timer);
    request.signal.removeEventListener("abort", onAbort);
  }
}

async function readAnswer(response: Response): Promise<string | null> {
  if (response.body === null) return "";
  const reader = response.body.getReader();
  const chunks: Uint8Array[] = [];
  let read = 0;
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      read += value.byteLength;
      if (read > MAX_ANSWER_BYTES) {
        void reader.cancel().catch(() => {});
        return null;
      }
      chunks.push(value);
    }
  } catch {
    return null;
  }
  const all = new Uint8Array(read);
  let at = 0;
  for (const chunk of chunks) {
    all.set(chunk, at);
    at += chunk.byteLength;
  }
  return new TextDecoder().decode(all);
}

/** One form's messages for a locale. */
function messagesOf(options: FormEndpointOptions, locale: string): FormMessages {
  if (typeof options.messages === "function") return options.messages(locale);
  return messagesFor(locale, options.messages);
}

/** A plain post's page drawn again with a status; no-store, the endpoint's protective headers, and never a cache tag. */
async function drawnAgain(
  request: Request,
  options: FormEndpointOptions,
  post: FormPost,
  status: number,
  retryAfter?: string | null,
): Promise<Response> {
  const extra: Record<string, string> = retryAfter ? { "Retry-After": retryAfter } : {};
  if (!options.renderPage) return emptyAnswer(status, extra);
  let rendered: Response;
  try {
    rendered = await options.renderPage(request, post);
  } catch (error) {
    const name = error instanceof Error ? error.name : typeof error;
    warn(`Aronia: drawing a form's page again failed (${name}).`);
    return emptyAnswer(status, extra);
  }
  if (rendered.status !== 200 && rendered.status !== status) {
    // A page that isn't there any more: the status of the post, with no page to show it in.
    void rendered.body?.cancel().catch(() => {});
    return emptyAnswer(status, extra);
  }
  const headers = new Headers(rendered.headers);
  headers.set("Cache-Control", "no-store");
  headers.set("X-Content-Type-Options", "nosniff");
  headers.set("Referrer-Policy", "strict-origin-when-cross-origin");
  headers.delete("Cache-Tag");
  headers.delete(options.tagHeader ?? "Cache-Tag");
  headers.delete("X-Aronia-Cache");
  if (retryAfter) headers.set("Retry-After", retryAfter);
  return new Response(rendered.body, { status, headers });
}

/**
 * Answers `POST /__aronia/form` (and 405 for anything else there); returns null for every other path.
 *
 * Every answer is `no-store` with the site's protective headers. The same-origin rule is checked first, then the
 * body (at most 256 KiB). Nothing of an answer or the visitor's address is logged.
 */
export function createFormEndpoint(options: FormEndpointOptions): (request: Request) => Promise<Response | null> {
  if (typeof options.visitorAddress !== "function") {
    throw new TypeError("A form endpoint needs a visitorAddress function: the visitor's address is for the rate limit only and has no default.");
  }
  const path = options.path ?? FORM_ENDPOINT;

  const answer = async (request: Request, url: URL): Promise<Response> => {
    if (request.method !== "POST") {
      return emptyAnswer(405, { Allow: "POST" });
    }
    const json = wantsJson(request);
    let body;
    try {
      if (!isSameOriginPost(url, (name) => request.headers.get(name), options.publicOrigins === undefined ? {} : { publicOrigins: options.publicOrigins })) {
        return json ? jsonAnswer(403, { status: "error" }) : emptyAnswer(403);
      }
      if (options.beforeRead && (await options.beforeRead(request))) {
        // Refused before the body is read: the visitor's language isn't known yet, so the script has the text.
        return json ? jsonAnswer(429, { status: "retry" }) : emptyAnswer(429);
      }
      body = await readSubmission(request, { forms: true, requireSite: false, requireId: false });
    } catch (error) {
      if (error instanceof FormBodyError) {
        return json ? jsonAnswer(error.status, { status: "error" }) : emptyAnswer(error.status);
      }
      const name = error instanceof Error ? error.name : typeof error;
      warn(`Aronia: reading a form post failed (${name}).`);
      return json ? jsonAnswer(503, { status: "retry" }) : emptyAnswer(503);
    }
    if (!isLocalPath(body.page)) {
      return json ? jsonAnswer(400, { status: "error" }) : emptyAnswer(400);
    }
    // The preview of the post: the site's resolved cookie preview, or the body's previewToken when it sent one.
    // Nothing else from the cookie is passed on.
    // A preview that can't be checked fails the post: sent on without it, a send in preview would be stored.
    let resolvedPreview: string | { token: string; site?: string | null } | null = null;
    let previewFailed = false;
    if (body.previewToken === null) {
      try {
        resolvedPreview = (await options.previewToken?.(request)) ?? null;
      } catch (error) {
        previewFailed = true;
        const name = error instanceof Error ? error.name : typeof error;
        warn(`Aronia: checking a form post's preview failed (${name}); the visitor was asked to try again.`);
      }
    }
    const resolvedToken = resolvedPreview === null ? null : typeof resolvedPreview === "string" ? resolvedPreview : resolvedPreview.token;
    const previewSite = resolvedPreview !== null && typeof resolvedPreview === "object" ? (resolvedPreview.site ?? null) : null;
    const previewToken = body.previewToken !== null ? body.previewToken : resolvedToken;
    let site: string;
    if (body.previewToken === null && previewSite !== null) site = previewSite;
    else if (typeof options.site === "function") site = await options.site(request, previewToken);
    else site = options.site ?? "main";
    const id = body.id ?? newSubmissionId();
    const outcome: FormOutcome = previewFailed ? { kind: "cms-unavailable" } : await submit(
      request,
      options,
      { id, form: body.form, locale: body.locale, page: body.page, answers: body.answers, hidden: body.hidden },
      site,
      previewToken,
    );
    const messages = messagesOf(options, body.locale);
    const retryHeaders: Record<string, string> = outcome.retryAfter ? { "Retry-After": outcome.retryAfter } : {};
    switch (outcome.kind) {
      case "sent": {
        const message = outcome.successMessage && outcome.successMessage.length > 0 ? outcome.successMessage : messages.sent;
        if (json) {
          // A successPage that isn't a same-site path is not sent on, as on a plain post.
          return jsonAnswer(200, { status: "sent", successMessage: message, successPage: localPage(outcome.successPage) });
        }
        const page = localPage(outcome.successPage);
        if (page !== null) {
          return emptyAnswer(303, { Location: asciiLocation(page) });
        }
        // Behind a proxy that ends TLS the request itself is http; the header only decides the visitor's own cookie's flag.
        const forwarded = request.headers.get("X-Forwarded-Proto")?.split(",")[0]?.trim().toLowerCase();
        const secure = url.protocol === "https:" || forwarded === "https";
        const headers = baseHeaders({
          "Set-Cookie": sentCookieHeader(body.form, body.instance, secure),
          Location: asciiLocation(withParameter(body.page, SENT_QUERY, newSentQueryValue())),
        });
        return new Response(null, { status: 303, headers });
      }
      case "problems": {
        const problems = outcome.problems ?? {};
        if (json) return jsonAnswer(422, { status: "problems", problems: problemsAsJson(problems) });
        return drawnAgain(request, options, { formId: body.form, instance: body.instance, page: body.page, locale: body.locale, answers: body.answers, problems, notice: false }, 422);
      }
      case "too-many": {
        if (json) return jsonAnswer(429, { status: "retry", message: messages.tryAgain }, retryHeaders);
        return drawnAgain(request, options, { formId: body.form, instance: body.instance, page: body.page, locale: body.locale, answers: body.answers, problems: {}, notice: true }, 429, outcome.retryAfter);
      }
      case "cms-unavailable": {
        if (json) return jsonAnswer(503, { status: "retry", message: messages.tryAgain });
        return drawnAgain(request, options, { formId: body.form, instance: body.instance, page: body.page, locale: body.locale, answers: body.answers, problems: {}, notice: true }, 503);
      }
      case "unavailable":
        return json ? jsonAnswer(404, { status: "unavailable" }) : emptyAnswer(404);
      case "too-large":
        return json ? jsonAnswer(413, { status: "error" }) : emptyAnswer(413);
      case "malformed":
      default:
        return json ? jsonAnswer(400, { status: "error" }) : emptyAnswer(400);
    }
  };
  return async (request: Request): Promise<Response | null> => {
    const url = new URL(request.url);
    if (url.pathname !== path) return null;
    try {
      return await answer(request, url);
    } catch (error) {
      // Only the type is named: an exception's message could hold a value.
      const name = error instanceof Error ? error.name : typeof error;
      warn(`Aronia: taking a form post failed (${name}); nothing of the answers is logged.`);
      return wantsJson(request) ? jsonAnswer(503, { status: "retry" }) : emptyAnswer(503);
    }
  };
}
