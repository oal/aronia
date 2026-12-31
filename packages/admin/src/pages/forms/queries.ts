// The Forms section's shared reads and query-cache changes. After a change the forms' counts and the open list are
// kept right in the cache, so moving between the forms and an inbox asks the host nothing more.
import { useQuery, type InfiniteData, type QueryClient } from "@tanstack/react-query";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import type { FormItem, InboxShow, SubmissionList, SubmissionSummary, SubmissionView } from "../../model/forms.js";

export const FORMS_KEY = ["forms", "list"] as const;
export type Folder = "inbox" | "spam";
export const submissionsKey = (form: string, folder: Folder, show: InboxShow) => ["forms", form, "submissions", folder, show] as const;
export const submissionKey = (form: string, submission: string) => ["forms", form, "submission", submission] as const;
export const recipientsKey = (form: string) => ["forms", form, "recipients"] as const;

/**
 * Runs a write to a form's submissions or counts while the cache is held still. Refetches of the
 * forms list, this form's submission lists and opened submissions that are in flight are cancelled
 * before the write and again before a successful write changes the cache. What the last write
 * cancelled is invalidated and read again: the forms list when any read was cancelled (or a write
 * failed), and the submission lists when one was cancelled, a write failed or a list needs refilling.
 */
export async function writeForm<T>(
  client: QueryClient,
  form: string,
  write: () => Promise<T>,
  change: (result: T) => void,
  options: { refetchSubmissions?: boolean } = {},
): Promise<T> {
  const lists = [["forms", form, "submissions"], ["forms", form, "submission"]];
  const keys = [FORMS_KEY, ...lists];
  const state = running.get(client) ?? { writes: 0, all: false, lists: false };
  running.set(client, state);
  const cancel = async () => {
    // What a write cancels must be read again, or a list that was loading stays without an answer.
    if (keys.some((queryKey) => client.isFetching({ queryKey }) > 0)) state.all = true;
    await Promise.all(keys.map((queryKey) => client.cancelQueries({ queryKey })));
  };
  // Another write's refresh may already have read this one, so the last of them reads again.
  if (state.writes > 0) state.all = true;
  state.writes += 1;
  try {
    await cancel();
    const result = await write();
    await cancel();
    change(result);
    if (options.refetchSubmissions) state.lists = true;
    return result;
  } catch (error) {
    state.all = true;
    throw error;
  } finally {
    state.writes -= 1;
    const last = state.writes === 0;
    const readForms = last && state.all;
    const readLists = last && (state.all || state.lists);
    if (last) running.delete(client);
    await Promise.all([
      client.invalidateQueries({ queryKey: FORMS_KEY, refetchType: readForms ? "active" : "none" }),
      ...lists.map((queryKey) => client.invalidateQueries({ queryKey, refetchType: readLists ? "active" : "none" })),
    ]);
  }
}

/** The writes under way, and what the last of them must read again. */
const running = new WeakMap<QueryClient, { writes: number; all: boolean; lists: boolean }>();

/** Every form the person reads, with its counts. */
export function useFormsList(enabled = true) {
  const { api } = useApp();
  return useQuery({
    queryKey: FORMS_KEY,
    enabled,
    queryFn: () => api.call("forms.list"),
    staleTime: 30_000,
    // New submissions show while the page is visible, without moving what is open or where it is scrolled.
    refetchInterval: 60_000,
    refetchIntervalInBackground: false,
  });
}

/** One form in the list, with the list's state. */
export function useFormItem(form: string, enabled = true) {
  const list = useFormsList(enabled);
  const item: FormItem | null = list.data?.items.find((entry) => entry.id === form) ?? null;
  return { ...list, item };
}

/** A submission outside the person's reach answers as one that doesn't exist. */
export function isGoneSubmission(error: unknown): boolean {
  return isAroniaError(error, "not_found") && error.reason === "submission";
}

/** A form outside the person's reach answers as one that doesn't exist. */
export function isGoneEntry(error: unknown): boolean {
  return isAroniaError(error, "not_found") && error.reason === "entry";
}

export interface CountDelta {
  submissions?: number;
  unhandled?: number;
  spam?: number;
}

/** Keeps a form's counts in the list right after a change, without asking the host for the list again. */
export function adjustFormCounts(client: QueryClient, form: string, delta: CountDelta): void {
  client.setQueryData<AuthoringResult<"forms.list">>(FORMS_KEY, (now) => {
    if (!now) return now;
    return {
      ...now,
      items: now.items.map((item) => {
        if (item.id !== form) return item;
        const change = (value: number | null, by: number | undefined): number | null => (value === null || by === undefined ? value : Math.max(0, value + by));
        return {
          ...item,
          submissions: change(item.submissions, delta.submissions),
          unhandled: change(item.unhandled, delta.unhandled),
          spam: change(item.spam, delta.spam),
        };
      }),
    };
  });
}

/** Keeps every cached page of a form's submission lists in step with a change (`null` removes it), taking it out of a list whose filter no longer matches it. */
export function updateSubmissionLists(client: QueryClient, form: string, submission: string, change: Partial<SubmissionSummary> | null): void {
  for (const query of client.getQueryCache().findAll({ queryKey: ["forms", form, "submissions"] })) {
    const key = query.queryKey as readonly unknown[];
    const folder = key[3] as Folder;
    const show = key[4] as InboxShow;
    client.setQueryData<InfiniteData<SubmissionList>>(query.queryKey, (data) => {
      if (!data) return data;
      return {
        ...data,
        pages: data.pages.map((page) => ({
          ...page,
          items: page.items.flatMap((row) => {
            if (row.id !== submission) return [row];
            if (change === null) return [];
            const next = { ...row, ...change };
            if (folder === "spam" ? !next.spam : next.spam) return [];
            if (folder === "inbox") {
              if (show === "unhandled" && next.handled) return [];
              if (show === "handled" && !next.handled) return [];
            }
            return [next];
          }),
        })),
      };
    });
  }
}

/**
 * Keeps an opened submission and every cached page of its lists in step with a change (`null` removes it), taking it out
 * of a list whose filter no longer matches it.
 */
export function changeSubmission(client: QueryClient, form: string, submission: string, change: Partial<SubmissionSummary> | null): void {
  updateSubmissionLists(client, form, submission, change);
  if (change === null) {
    client.removeQueries({ queryKey: submissionKey(form, submission), exact: true });
    return;
  }
  client.setQueryData<SubmissionView>(submissionKey(form, submission), (now) => (now ? { ...now, ...change } : now));
}
