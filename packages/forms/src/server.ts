// The server-rendered front ends' form request scope (docs/spec/14-forms.md#two-forms-on-one-page): the post a
// plain post is drawing again, the state of one form on the page, and the warning when two copies share an instance.
// Astro's middleware runs a page in a scope and draws a posted page again in one with its post.

import { AsyncLocalStorage } from "node:async_hooks";
import { bypassesFormCache, normalizeInstance, showsSentMessage } from "./cookie.js";
import type { FormPost, FormState } from "./context.js";

/** The parts of a request a form's sent message is read from. */
export interface FormRequest {
  url: string;
  headers: { get(name: string): string | null };
}

/** What one request's form rendering needs: its post, the request the visitor sent, and how many copies of each form and instance were drawn. */
export interface FormRequestScope {
  post: FormPost | null;
  request: FormRequest | null;
  copies: Map<string, number>;
}

const KEY = Symbol.for("aronia.forms.requestScope");
type Holder = { [KEY]?: AsyncLocalStorage<FormRequestScope> };

function storage(): AsyncLocalStorage<FormRequestScope> {
  const holder = globalThis as Holder;
  return (holder[KEY] ??= new AsyncLocalStorage<FormRequestScope>());
}

/**
 * Runs `run` in a fresh form request scope, with `post` for the page it draws (null on an ordinary page). `request` is
 * the one the visitor sent, for a page that is drawn for another address than its own (a rewrite).
 */
export function withFormRequestScope<T>(post: FormPost | null, run: () => T, request: FormRequest | null = null): T {
  return storage().run({ post, request, copies: new Map<string, number>() }, run);
}

/** The request the visitor sent, or null outside a scope that has one. */
export function currentFormRequest(): FormRequest | null {
  return storage().getStore()?.request ?? null;
}

/** The form post being drawn, or null on an ordinary page. */
export function currentFormPost(): FormPost | null {
  return storage().getStore()?.post ?? null;
}

/** Whether this process is a development server: NODE_ENV first, then Vite's import.meta.env.DEV. */
export function isDevelopment(): boolean {
  try {
    const env = (globalThis as { process?: { env?: Record<string, string | undefined> } }).process?.env;
    if (env?.["NODE_ENV"] !== undefined) return env["NODE_ENV"] === "development";
  } catch {
    // No process: fall through to Vite's flag.
  }
  const vite = (import.meta as { env?: { DEV?: unknown } }).env;
  return vite?.DEV === true;
}

/**
 * Notes one drawn copy of a form and its instance, and in development warns once when a second copy on the same page
 * has the same form id and instance: their ids and answers would collide. Returns whether it warned.
 */
export function warnOnDuplicateForm(formId: string, instance: string | number = 0): boolean {
  const scope = storage().getStore();
  if (scope === undefined) return false;
  const copy = normalizeInstance(instance);
  const key = `${formId}:${copy}`;
  const count = (scope.copies.get(key) ?? 0) + 1;
  scope.copies.set(key, count);
  if (count !== 2 || !isDevelopment()) return false;
  const { console } = globalThis as { console?: { warn(...data: unknown[]): void } };
  console?.warn(
    `Aronia: two forms with the id "${formId}" and the instance "${copy}" are drawn on this page. ` +
      "Set a different instance prop on each copy (0, 1, ...) so their ids and answers stay apart.",
  );
  return true;
}

/**
 * The state of one form on the page being rendered: the problems, kept answers or notice of a plain post's page,
 * or the sent state when the request has both the sent cookie of this form and its copy and the `aronia_form`
 * query parameter. Null on an ordinary page.
 */
export function formStateOf(
  request: FormRequest,
  formId: string,
  instance: string | number = 0,
): FormState | null {
  const copy = normalizeInstance(instance);
  const post = currentFormPost();
  if (post !== null && post.formId === formId && post.instance === copy) {
    return { instance: copy, sent: false, answers: post.answers, problems: post.problems, notice: post.notice };
  }
  const shows = (one: FormRequest | null) => one !== null && showsSentMessage(one.headers.get("cookie"), new URL(one.url).searchParams, formId, copy);
  if (shows(request) || shows(currentFormRequest())) {
    return { instance: copy, sent: true, answers: {}, problems: {}, notice: false };
  }
  return null;
}

/**
 * Whether a request must stay out of the page cache and be `no-store`: it, or the request the visitor sent for this
 * page, carries the sent cookie or the form's query parameter.
 */
export function bypassesPageCacheForForm(request: FormRequest): boolean {
  const bypasses = (one: FormRequest | null) => one !== null && bypassesFormCache(one.headers.get("cookie"), new URL(one.url).searchParams);
  return bypasses(request) || bypasses(currentFormRequest());
}

export type { FormPost, FormState };
