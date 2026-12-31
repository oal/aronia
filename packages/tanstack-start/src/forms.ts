// Forms on TanStack Start (docs/spec/14-forms.md): the server side of POST /__aronia/form and what a page's loader
// reads of a form's post. The framework-free half is @aronia-cms/forms.

import { AsyncLocalStorage } from "node:async_hooks";
import { getRequest } from "@tanstack/react-start/server";
import {
  bypassesFormCache,
  normalizeInstance,
  showsSentMessage,
  type FormContext,
  type FormPost,
  type FormState,
} from "@aronia-cms/forms";

/** What the posted page's render reads: the form's state after a plain post. */
const posts = new AsyncLocalStorage<FormPost>();

/** The form post being drawn, or null on an ordinary page. */
export function currentFormPost(): FormPost | null {
  return posts.getStore() ?? null;
}

/** Runs `run` with a form post for the page it draws. The handler uses it around the inner request. */
export function withFormPost<T>(post: FormPost, run: () => T): T {
  return posts.run(post, run);
}

/**
 * The state of one form on the page being rendered: the problems, kept answers or notice of a plain post's page,
 * or the sent state when the request has both the sent cookie of this form and its copy and the `aronia_form`
 * query parameter. Null on an ordinary page.
 */
export function formStateOf(formId: string, instance: string | number = 0): FormState | null {
  const copy = normalizeInstance(instance);
  const post = posts.getStore();
  if (post !== undefined && post.formId === formId && post.instance === copy) {
    return { instance: copy, sent: false, answers: post.answers, problems: post.problems, notice: post.notice };
  }
  const request = getRequest();
  if (showsSentMessage(request.headers.get("cookie"), new URL(request.url).searchParams, formId, copy)) {
    return { instance: copy, sent: true, answers: {}, problems: {}, notice: false };
  }
  return null;
}

/** Whether a request must stay out of the page cache and be `no-store`: it carries the sent cookie or the form's query parameter. */
export function bypassesPageCacheForForm(request: Request): boolean {
  return bypassesFormCache(request.headers.get("cookie"), new URL(request.url).searchParams);
}

export type { FormContext, FormPost, FormState };
