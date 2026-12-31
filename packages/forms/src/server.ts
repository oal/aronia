// The server-rendered front ends' form request scope (docs/spec/14-forms.md#two-forms-on-one-page): the post a
// plain post is drawing again, the number of each copy of a form on this page, and the state of one form on it.
// Astro's middleware runs every page in a scope and draws a posted page again in one with its post.

import { AsyncLocalStorage } from "node:async_hooks";
import { bypassesFormCache, normalizeInstance, showsSentMessage } from "./cookie.js";
import type { FormPost, FormState } from "./context.js";

/** What one request's form rendering needs: its post (or null) and how many copies of each form were drawn. */
export interface FormRequestScope {
  post: FormPost | null;
  instances: Map<string, number>;
}

const KEY = Symbol.for("aronia.forms.requestScope");
type Holder = { [KEY]?: AsyncLocalStorage<FormRequestScope> };

function storage(): AsyncLocalStorage<FormRequestScope> {
  const holder = globalThis as Holder;
  return (holder[KEY] ??= new AsyncLocalStorage<FormRequestScope>());
}

/** Runs `run` in a fresh form request scope, with `post` for the page it draws (null on an ordinary page). */
export function withFormRequestScope<T>(post: FormPost | null, run: () => T): T {
  return storage().run({ post, instances: new Map<string, number>() }, run);
}

/** The form post being drawn, or null on an ordinary page. */
export function currentFormPost(): FormPost | null {
  return storage().getStore()?.post ?? null;
}

/** The form request scope of the page being rendered, or null outside one (a static build). */
export function currentFormRequestScope(): FormRequestScope | null {
  return storage().getStore() ?? null;
}

/**
 * The next copy number of a form on the page being drawn (`0`, `1`, ...), per form id and in the order the forms are
 * drawn. Null outside a form request scope.
 */
export function takeFormInstance(formId: string): string | null {
  const scope = storage().getStore();
  if (scope === undefined) return null;
  const next = scope.instances.get(formId) ?? 0;
  scope.instances.set(formId, next + 1);
  return String(next);
}

/**
 * The state of one form on the page being rendered: the problems, kept answers or notice of a plain post's page,
 * or the sent state when the request has both the sent cookie of this form and its copy and the `aronia_form`
 * query parameter. Null on an ordinary page.
 */
export function formStateOf(
  request: { url: string; headers: { get(name: string): string | null } },
  formId: string,
  instance: string | number = 0,
): FormState | null {
  const copy = normalizeInstance(instance);
  const post = currentFormPost();
  if (post !== null && post.formId === formId && post.instance === copy) {
    return { instance: copy, sent: false, answers: post.answers, problems: post.problems, notice: post.notice };
  }
  if (showsSentMessage(request.headers.get("cookie"), new URL(request.url).searchParams, formId, copy)) {
    return { instance: copy, sent: true, answers: {}, problems: {}, notice: false };
  }
  return null;
}

/** Whether a request must stay out of the page cache and be `no-store`: it carries the sent cookie or the form's query parameter. */
export function bypassesPageCacheForForm(request: { url: string; headers: { get(name: string): string | null } }): boolean {
  return bypassesFormCache(request.headers.get("cookie"), new URL(request.url).searchParams);
}

export type { FormPost, FormState };
