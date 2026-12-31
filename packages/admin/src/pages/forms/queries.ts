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
 * Runs a write to a form's submissions or counts with the cache held still. Refetches of the
 * forms list and this form's submission lists are cancelled before it runs, and again before a
 * successful write changes the cache. Both are then invalidated without an immediate read, so
 * the cache the write set stays and a refresh that read the state before it cannot put it back.
 * A failed write invalidates them too, which reads active queries again.
 */
export async function writeForm<T>(
  client: QueryClient,
  form: string,
  write: () => Promise<T>,
  change: (result: T) => void,
  options: { refetchSubmissions?: boolean } = {},
): Promise<T> {
  const cancel = () =>
    Promise.all([
      client.cancelQueries({ queryKey: FORMS_KEY }),
      client.cancelQueries({ queryKey: ["forms", form, "submissions"] }),
    ]);
  await cancel();
  try {
    const result = await write();
    // Take the cache back if anything started reading while the write ran.
    await cancel();
    change(result);
    await Promise.all([
      client.invalidateQueries({ queryKey: FORMS_KEY, refetchType: "none" }),
      client.invalidateQueries({ queryKey: ["forms", form, "submissions"], refetchType: options.refetchSubmissions ? "active" : "none" }),
    ]);
    return result;
  } catch (error) {
    await Promise.all([
      client.invalidateQueries({ queryKey: FORMS_KEY }),
      client.invalidateQueries({ queryKey: ["forms", form, "submissions"] }),
    ]);
    throw error;
  }
}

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
