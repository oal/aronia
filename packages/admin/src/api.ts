import { AUTHORING_API_PATH, createAuthoringClient, type AuthoringClient, type AuthoringResult } from "@aronia-cms/client/authoring";
import { isAroniaError, AroniaError, QUERY_API_PATH, toProblem } from "@aronia-cms/client";
import type { FieldName } from "./model/problems.js";
import type { I18n } from "./i18n/i18n.js";
import type { PlainKey } from "./i18n/types.js";
import { formatHere } from "./pages/changeset/zones.js";
import type { Session } from "./session.js";

/** The Authoring API as this page calls it: the session's bearer token, refreshed once when a call answers 401. */
export function authoringFor(session: Session, fetchImpl?: typeof fetch): AuthoringClient {
  return createAuthoringClient({
    token: () => session.token(),
    onUnauthorized: async () => {
      await session.refresh();
      return true;
    },
    ...(fetchImpl ? { fetch: fetchImpl } : {}),
  });
}

export type UploadResult = AuthoringResult<"uploads.create">;

/** How an upload reports its progress, and how it is stopped. */
export interface UploadOptions {
  /** Bytes sent so far of the request's total, as the browser reports them (once at the end without a progress event). */
  onProgress?: (loaded: number, total: number) => void;
  signal?: AbortSignal;
}

export type Uploader = (file: File, options?: UploadOptions) => Promise<UploadResult>;

function parseBody(text: string): unknown {
  try {
    return text.length > 0 ? JSON.parse(text) : null;
  } catch {
    return null;
  }
}

/**
 * Sends the multipart form with XMLHttpRequest, the one browser API that reports an upload's progress (fetch doesn't).
 * Resolves with the status and body text; a network failure or an abort rejects.
 */
function sendWithProgress(form: FormData, token: string | null, options: UploadOptions): Promise<{ status: number; text: string }> {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open("POST", `${AUTHORING_API_PATH}/uploads`);
    xhr.setRequestHeader("accept", "application/json");
    if (token) xhr.setRequestHeader("authorization", `Bearer ${token}`);
    xhr.withCredentials = true;
    xhr.upload.onprogress = (event) => {
      if (event.lengthComputable) options.onProgress?.(event.loaded, event.total);
    };
    xhr.onload = () => resolve({ status: xhr.status, text: xhr.responseText });
    xhr.onerror = () => reject(new UnansweredUpload("The upload didn't reach the host."));
    xhr.onabort = () => reject(new DOMException("The upload was stopped.", "AbortError"));
    // Stopped before it started (the person cancelled while the file was queued): nothing is sent.
    if (options.signal?.aborted) {
      reject(new DOMException("The upload was stopped.", "AbortError"));
      return;
    }
    options.signal?.addEventListener("abort", () => xhr.abort(), { once: true });
    xhr.send(form);
  });
}

/**
 * Uploads a file (uploads.create): a multipart form with the file as `file`, which the typed client (JSON only)
 * doesn't send, with the session's bearer token, refreshed once on a 401 as the client does. In the browser it goes
 * through XMLHttpRequest to report progress; a test's fetch (`fetchImpl`) is used as it is, reporting the whole file
 * once it is sent.
 */
export function uploaderFor(session: Session, fetchImpl?: typeof fetch): Uploader {
  const useXhr = fetchImpl === undefined && typeof XMLHttpRequest !== "undefined";
  const doFetch = fetchImpl ?? globalThis.fetch.bind(globalThis);
  return async (file, options = {}) => {
    const send = async (): Promise<{ status: number; text: string }> => {
      const form = new FormData();
      form.append("file", file, file.name);
      const token = await session.token();
      if (useXhr) return sendWithProgress(form, token, options);
      const response = await doFetch(`${AUTHORING_API_PATH}/uploads`, {
        method: "POST",
        headers: { accept: "application/json", ...(token ? { authorization: `Bearer ${token}` } : {}) },
        credentials: "same-origin",
        body: form,
        ...(options.signal ? { signal: options.signal } : {}),
      });
      return { status: response.status, text: await response.text() };
    };
    let response = await send();
    if (response.status === 401) {
      await session.refresh();
      response = await send();
    }
    const body = parseBody(response.text);
    if (response.status < 200 || response.status >= 300) throw new AroniaError(toProblem(response.status, body));
    options.onProgress?.(file.size, file.size);
    return body as UploadResult;
  };
}

/**
 * Gives up an edit lease as the page goes away (closing the tab, reloading): a request that outlives the page
 * (`keepalive`), with the token the session already has, since there is no time to ask for one.
 */
export function releaseLeaseOnExit(session: Session, target: ExitTarget & { /** The claim on this field, or the lease on the whole part. */ field?: string | null }, fetchImpl?: typeof fetch): void {
  sendOnExit(session, target, "leases/release", target.field ? { field: target.field } : {}, fetchImpl);
}

/** Says that the form closed as the page goes away, in the same way. */
export function leavePresenceOnExit(session: Session, target: ExitTarget, fetchImpl?: typeof fetch): void {
  sendOnExit(session, target, "presence/leave", {}, fetchImpl);
}

interface ExitTarget {
  entry: string;
  locale: string | null;
  changeset: string | null;
}

function sendOnExit(session: Session, target: ExitTarget, path: string, more: { field?: string }, fetchImpl?: typeof fetch): void {
  const token = session.info?.accessToken;
  if (!token) return;
  const doFetch = fetchImpl ?? globalThis.fetch.bind(globalThis);
  const body = JSON.stringify({ locale: target.locale, ...(target.changeset ? { changeset: target.changeset } : { target: "shared" }), ...more });
  void doFetch(`${AUTHORING_API_PATH}/entries/${encodeURIComponent(target.entry)}/${path}`, {
    method: "POST",
    keepalive: true,
    credentials: "same-origin",
    headers: { accept: "application/json", "content-type": "application/json", authorization: `Bearer ${token}` },
    body,
  }).catch(() => undefined);
}

/** The entry and locale a path on the site shows, as the Query API resolves it. */
export interface PreviewPlace {
  entry: string;
  locale: string | null;
}

/**
 * Resolves a path on a site in a preview token's stack: its entry, or null (nothing there, a redirect, an error). A
 * site with a host per locale needs the locale the path is in.
 */
export type PreviewResolver = (site: string, path: string, token: string, locale?: string | null) => Promise<PreviewPlace | null>;

/**
 * The preview pane's resolver: the Query API's `GET /sites/{site}/resolve?path=` on this host with the pane's preview
 * token, so the path resolves in the stack the frame shows (the shared drafts, or the working changeset).
 */
export function previewResolverFor(fetchImpl?: typeof fetch): PreviewResolver {
  const doFetch = fetchImpl ?? globalThis.fetch.bind(globalThis);
  return async (site, path, token, inLocale) => {
    try {
      const query = new URLSearchParams({ path, ...(inLocale ? { locale: inLocale } : {}) });
      const response = await doFetch(`${QUERY_API_PATH}/sites/${encodeURIComponent(site)}/resolve?${query}`, {
        credentials: "omit",
        headers: { accept: "application/json", authorization: `Bearer ${token}` },
      });
      if (!response.ok) return null;
      const body = parseBody(await response.text());
      if (typeof body !== "object" || body === null) return null;
      const resolved = body as { kind?: unknown; entry?: { id?: unknown; locale?: unknown }; route?: { locale?: unknown } };
      if (resolved.kind !== "entry" || typeof resolved.entry?.id !== "string") return null;
      const locale = typeof resolved.route?.locale === "string" ? resolved.route.locale : typeof resolved.entry.locale === "string" ? resolved.entry.locale : null;
      return { entry: resolved.entry.id, locale };
    } catch {
      return null;
    }
  };
}

/**
 * Whether a preview token still reads (M24-B2): `outdated` when the Query API refuses it with `previewOutdated` (a version
 * overlay built for a model no longer applied; a new token builds it again), else `ok` (anything else is the frame's to show).
 */
export type PreviewChecker = (site: string, token: string) => Promise<"ok" | "outdated">;

/** The review's check of a version-overlay token: one read of the site's root through the Query API on this host. */
export function previewCheckerFor(fetchImpl?: typeof fetch): PreviewChecker {
  const doFetch = fetchImpl ?? globalThis.fetch.bind(globalThis);
  return async (site, token) => {
    try {
      const response = await doFetch(`${QUERY_API_PATH}/sites/${encodeURIComponent(site)}/resolve?path=%2F`, {
        credentials: "omit",
        headers: { accept: "application/json", authorization: `Bearer ${token}` },
      });
      if (response.status !== 409) return "ok";
      const body = parseBody(await response.text());
      return typeof body === "object" && body !== null && (body as { reason?: unknown }).reason === "previewOutdated" ? "outdated" : "ok";
    } catch {
      return "ok";
    }
  };
}

/** A problem the page shows: what happened, what to do, and any link the problem carries. */
export interface ProblemView {
  title: string;
  message: string;
  hint: string | null;
  reason: string | null;
  code: string;
  stepUp: string | null;
  /** The pages of a loop the tree would have (`treeCycle`), each under the next and the last under the first; else none. */
  pages: readonly CyclePage[];
  /** The scheduled changeset a change would break (`breaksScheduled`), where the person may see it. */
  request?: { id: string; title: string | null } | null;
}

/** A page a `treeCycle` refusal names: its title is null when it has none, or none the person may read. */
export interface CyclePage {
  entry: string;
  title: string | null;
}

/** The page's own title for a refusal reason it explains; others keep the host's title. */
const REASON_TITLES: { readonly [reason: string]: PlainKey } = {
  turnRunning: "reason.turnRunning",
  authorCannotApprove: "reason.authorCannotApprove",
  stepUpRequired: "reason.stepUpRequired",
  personRequired: "reason.personRequired",
  userRequired: "reason.userRequired",
  approvalRequired: "reason.approvalRequired",
  approvalStale: "reason.approvalStale",
  contentChanged: "reason.contentChanged",
  changesetNotOpen: "reason.changesetNotOpen",
  missingPermission: "reason.missingPermission",
  providerSignInRequired: "reason.providerSignInRequired",
  lastSignInMethod: "reason.lastSignInMethod",
  ownUser: "reason.ownUser",
  lastRoleManager: "reason.lastRoleManager",
  emailUnavailable: "reason.emailUnavailable",
  addressReserved: "reason.addressReserved",
  sessionRequired: "reason.sessionRequired",
  assistantOff: "reason.assistantOff",
  budgetSpent: "reason.budgetSpent",
  conversationTooLong: "reason.conversationTooLong",
  modelChanged: "reason.modelChanged",
  draftedChildren: "reason.draftedChildren",
  createdInChangeset: "reason.createdInChangeset",
  visibilityLeftOut: "reason.visibilityLeftOut",
  treeCycle: "reason.treeCycle",
  schemaPending: "reason.schemaPending",
  targetLanguageMissing: "reason.targetLanguageMissing",
};

/**
 * Refusals the page explains in its own words, keyed by reason (the core's English detail and hint stay the API's): a
 * person managing people reads what it means for them, not the permission's name.
 */
const REASON_TEXTS: { readonly [reason: string]: { message: PlainKey; hint: PlainKey } } = {
  ownUser: { message: "reason.ownUser.text", hint: "reason.ownUser.hint" },
  lastRoleManager: { message: "reason.lastRoleManager.text", hint: "reason.lastRoleManager.hint" },
  emailUnavailable: { message: "reason.emailUnavailable.text", hint: "reason.emailUnavailable.hint" },
  turnRunning: { message: "reason.turnRunning.text", hint: "reason.turnRunning.hint" },
  createdInChangeset: { message: "reason.createdInChangeset.text", hint: "reason.createdInChangeset.hint" },
  visibilityLeftOut: { message: "reason.visibilityLeftOut.text", hint: "reason.visibilityLeftOut.hint" },
  draftedChildren: { message: "reason.draftedChildren.text", hint: "reason.draftedChildren.hint" },
  schemaPending: { message: "reason.schemaPending.text", hint: "reason.schemaPending.hint" },
  targetLanguageMissing: { message: "reason.targetLanguageMissing.text", hint: "reason.targetLanguageMissing.hint" },
};

/** An upload that got no answer, which XMLHttpRequest says nothing more about. */
class UnansweredUpload extends Error {}

/** What browsers call a request that got no answer: Chrome, Firefox, then Safari's three. A module that couldn't be loaded isn't one. */
const UNANSWERED = /^(failed to fetch|network ?error( when attempting to fetch resource\.?)?|load failed|the network connection was lost\.?|the internet connection appears to be offline\.?)$/i;

/** Whether no answer came: the connection is gone, or the host is. */
export function isUnanswered(error: unknown): boolean {
  return error instanceof UnansweredUpload || (error instanceof TypeError && UNANSWERED.test(error.message));
}

/**
 * Turns a failure into what the page says about it, from the problem's reason and hint (never a guess). The title is
 * the page's, in the UI language; the detail and hint are the host's, except for the reasons the page explains itself
 * (REASON_TEXTS).
 */
export function describeProblem(error: unknown, i18n: Pick<I18n, "t" | "lang">): ProblemView {
  if (isAroniaError(error)) return fromProblem(error, i18n);
  if (isUnanswered(error)) return { title: i18n.t("editor.save.offline"), message: i18n.t("problem.offline.text"), hint: null, reason: null, code: "internal", stepUp: null, pages: [], request: null };
  return { title: i18n.t("problem.generic"), message: error instanceof Error ? error.message : String(error), hint: null, reason: null, code: "internal", stepUp: null, pages: [], request: null };
}

/**
 * A failure to make a new entry or a copy: where the person's role doesn't reach that place, or a field it needs, in the page's words
 * alone (the core's name the permission, and speak to an agent).
 */
export function describeAdding(error: unknown, i18n: Pick<I18n, "t" | "lang">): ProblemView {
  const view = describeProblem(error, i18n);
  if (view.reason !== "missingPermission") return view;
  // Only a refusal of the place names what is refused there: one of a field says so in its sentence alone.
  const place = isAroniaError(error) && error.fieldErrors.some((e) => e.code === "missingPermission");
  return { ...view, title: i18n.t("refused.add.title"), message: i18n.t(place ? "refused.add.text" : "refused.add.field"), hint: i18n.t(place ? "refused.add.hint" : "refused.add.field.hint") };
}

/** An address of the CMS's, or the site's own (the core's `addressReserved`), in the page's words: what is there, and what to do. */
export function explainReserved(reason: string | null | undefined, facts: { readonly [key: string]: unknown } | null | undefined, i18n: Pick<I18n, "t">): { title: string; message: string; hint: string } | null {
  const path = facts?.["path"];
  if (reason !== "addressReserved" || typeof path !== "string") return null;
  const host = facts?.["sharedHostName"];
  return {
    title: i18n.t("reason.addressReserved"),
    message:
      facts?.["reserved"] === "/__aronia" ? i18n.t("reason.addressReserved.site", { path }) : typeof host === "string" ? i18n.t("reason.addressReserved.host", { path, host }) : i18n.t("reason.addressReserved.cms", { path }),
    hint: i18n.t("reason.addressReserved.hint"),
  };
}

/** Whether a refusal is about fields' values, which its errors name one by one. */
export function aboutFields(reason: string | null | undefined): boolean {
  return reason === "requiredMissing" || reason === "fieldInvalid";
}

/** The pages a `treeCycle` refusal names (the problem's `pages`), or none for any other reason. */
export function cyclePages(reason: string | null | undefined, facts: { readonly [key: string]: unknown } | null | undefined): CyclePage[] {
  const pages = facts?.["pages"];
  if (reason !== "treeCycle" || !Array.isArray(pages)) return [];
  return (pages as unknown[]).flatMap((page): CyclePage[] => {
    if (typeof page !== "object" || page === null) return [];
    const { entry, title } = page as { entry?: unknown; title?: unknown };
    return typeof entry === "string" ? [{ entry, title: typeof title === "string" && title.trim() !== "" ? title : null }] : [];
  });
}

/**
 * A page that would be under itself (`treeCycle`), in the page's words: a move under the page's own pages, or a changeset
 * whose moves make a loop with the tree they publish into (`acrossLayers`). The pages are listed beside it (`CyclePages`).
 */
export function explainCycle(reason: string | null | undefined, facts: { readonly [key: string]: unknown } | null | undefined, i18n: Pick<I18n, "t">): { title: string; message: string; hint: string } | null {
  if (cyclePages(reason, facts).length === 0) return null;
  const { t } = i18n;
  return facts?.["acrossLayers"] === true
    ? { title: t("reason.treeCycle.loop"), message: t("reason.treeCycle.loop.text"), hint: t("reason.treeCycle.loop.hint") }
    : { title: t("reason.treeCycle"), message: t("reason.treeCycle.text"), hint: t("reason.treeCycle.hint") };
}

/** A refusal the page explains from the facts it carries, or null: the host's own words stand. */
export function explainProblem(reason: string | null | undefined, facts: { readonly [key: string]: unknown } | null | undefined, i18n: Pick<I18n, "t" | "lang">): { title: string; message: string; hint: string } | null {
  return explainReserved(reason, facts, i18n) ?? explainCycle(reason, facts, i18n) ?? explainBroken(reason, facts, i18n) ?? explainProvider(reason, facts, i18n);
}

/** The scheduled changeset a change would break (`breaksScheduled`): none for one the person doesn't see, or any other reason. */
export function brokenRequest(reason: string | null | undefined, facts: { readonly [key: string]: unknown } | null | undefined): { id: string; title: string | null; publishAt: string | null } | null {
  const changeset = facts?.["changeset"];
  if (reason !== "breaksScheduled" || typeof changeset !== "object" || changeset === null) return null;
  const { id, title, publishAt } = changeset as { id?: unknown; title?: unknown; publishAt?: unknown };
  return typeof id === "string" ? { id, title: typeof title === "string" && title.trim() !== "" ? title : null, publishAt: typeof publishAt === "string" ? publishAt : null } : null;
}

/** Whether an error says that a scheduled changeset would fail, in a sentence with its id, field keys and UTC times. */
const isAboutScheduled = (pointer: string) => pointer === "/scheduled" || pointer.startsWith("/scheduled/");

/** What is wrong in the broken changeset, field by field: the first of the core's errors only repeats its sentence, with ids and UTC times. */
export function errorsToShow<E extends { readonly pointer: string }>(reason: string | null | undefined, errors: readonly E[]): readonly E[] {
  return reason === "breaksScheduled" ? errors.filter((e) => !isAboutScheduled(e.pointer)) : errors;
}

/** A change that would keep a scheduled changeset from publishing, in the page's words, with its time as the person's clock has it. */
function explainBroken(reason: string | null | undefined, facts: { readonly [key: string]: unknown } | null | undefined, i18n: Pick<I18n, "t" | "lang">): { title: string; message: string; hint: string } | null {
  if (reason !== "breaksScheduled") return null;
  const { t, lang } = i18n;
  const title = t("reason.breaksScheduled");
  const broken = brokenRequest(reason, facts);
  // Nothing is wrong in it: it only goes live after an end time its approval didn't know of. Its one error is the core's sentence.
  const cause = facts?.["cause"] as { reason?: unknown } | null | undefined;
  const stale = cause?.reason === "approvalStale";
  const why = stale ? ` ${t("reason.breaksScheduled.stale")}` : "";
  if (broken === null) return { title, message: t("reason.breaksScheduled.unseen") + why, hint: t("reason.breaksScheduled.unseen.hint") };
  const request = broken.title ?? t("end.refused.someRequest");
  return {
    title,
    message: (broken.publishAt === null ? t("reason.breaksScheduled.text", { request }) : t("reason.breaksScheduled.at", { request, when: formatHere(broken.publishAt, lang) })) + why,
    hint: t(stale ? "reason.breaksScheduled.stale.hint" : "reason.breaksScheduled.hint"),
  };
}

/** The identity provider a refusal says a permission comes from (the problem's `provider`), or none. */
export function refusedProvider(error: unknown): { provider: string; removed?: boolean }[] {
  const provider = isAroniaError(error) && error.code === "refused" ? error.extensions["provider"] : undefined;
  return typeof provider === "string" && isAroniaError(error) ? [{ provider, removed: error.extensions["providerRemoved"] === true }] : [];
}

/** A right that came from an identity provider's role that doesn't count now, in the page's words. */
function explainProvider(reason: string | null | undefined, facts: { readonly [key: string]: unknown } | null | undefined, i18n: Pick<I18n, "t">): { title: string; message: string; hint: string } | null {
  const provider = facts?.["provider"];
  if (reason !== "providerSignInRequired" || typeof provider !== "string") return null;
  return { title: i18n.t("roles.signInAgain.title", { provider }), message: i18n.t("reason.providerSignInRequired.text", { provider }), hint: i18n.t("reason.providerSignInRequired.hint", { provider }) };
}

/**
 * One error of a problem: a publish check's title in the UI language, or the page's words where it has some, or the host's
 * English message.
 */
export function errorText(
  error: { readonly pointer?: string; readonly code: string; readonly reason?: string | null; readonly message: string; readonly locale?: string | null; readonly title?: { readonly [language: string]: string | undefined } | null },
  i18n: Pick<I18n, "t" | "lang">,
  field: FieldName | null = null,
): string {
  if (error.pointer !== undefined && isAboutScheduled(error.pointer)) return i18n.t("reason.breaksScheduled.error");
  if (error.code === "fieldConflict") return i18n.t("problem.field.both");
  if (error.code === "routeTaken") {
    const path = /^'(.+)' is /.exec(error.message)?.[1];
    if (path !== undefined) return i18n.t("reason.routeTaken.error", { path });
  }
  if (error.code === "addressReserved") return i18n.t("reason.addressReserved.error");
  if (error.reason === "draftLeased") return i18n.t("refused.leased");
  if (error.code === "badUpload") return i18n.t("reason.badUpload.text");
  const title = error.title?.[i18n.lang];
  if (title) return title;
  // The language is shown beside the error by its name: the core's own words end with its code.
  const said = error.message.replace(/\.$/, "");
  const where = error.locale ? ` in '${error.locale}'` : "";
  const message = where !== "" && said.endsWith(where) ? said.slice(0, -where.length) : error.message;
  if (field === null) return message;
  // The core begins with the field's key in quotes. What says no more than that it is required is said in the page's words.
  const key = `'${field.key}'`;
  if (error.code === "requiredMissing" && message.replace(/\.$/, "") === `${key} is required to publish`) return i18n.t("problem.field.required", { field: field.label });
  return message.startsWith(key) ? i18n.t("problem.field.name", { field: field.label }) + message.slice(key.length) : message;
}

/** A field error's hint for beside its text, when the hint is one or two lines; longer hints stay out of the list. */
export function errorHint(error: { readonly hint?: string | null }): string | null {
  const hint = error.hint?.trim();
  if (!hint) return null;
  return hint.split(/\r?\n/).length <= 2 ? hint : null;
}

function fromProblem(error: AroniaError, i18n: Pick<I18n, "t" | "lang">): ProblemView {
  const stepUp = typeof error.extensions["stepUp"] === "string" ? error.extensions["stepUp"] : null;
  const key = error.reason !== null ? REASON_TITLES[error.reason] : undefined;
  const text = error.reason !== null ? REASON_TEXTS[error.reason] : undefined;
  // A file of a kind the asset type doesn't take: the error's own words are its media type alone.
  const wrongFile = error.fieldErrors.some((e) => e.code === "badUpload");
  const explained = wrongFile ? { title: i18n.t("reason.badUpload"), message: i18n.t("reason.badUpload.text"), hint: i18n.t("reason.badUpload.hint") } : explainProblem(error.reason, error.extensions, i18n);
  return {
    title: explained ? explained.title : key ? i18n.t(key) : error.title,
    message: explained ? explained.message : text ? i18n.t(text.message) : (error.detail ?? error.title),
    hint: explained ? explained.hint : text ? i18n.t(text.hint) : error.hint,
    reason: error.reason,
    code: error.code,
    stepUp,
    pages: cyclePages(error.reason, error.extensions),
    request: brokenRequest(error.reason, error.extensions),
  };
}
