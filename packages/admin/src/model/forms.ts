// What the Forms section reads and keeps in its addresses (docs/spec/13-admin.md#forms). Which forms and submissions a
// person may see, what they may open and when submissions are deleted are the core's; this only shapes what it says.
import type { AuthoringResult } from "@aronia-cms/client/authoring";

export type FormItem = AuthoringResult<"forms.list">["items"][number];
export type SubmissionSummary = AuthoringResult<"forms.listSubmissions">["items"][number];
export type SubmissionList = AuthoringResult<"forms.listSubmissions">;
export type SubmissionView = AuthoringResult<"forms.getSubmission">;
export type SubmissionAnswer = SubmissionView["answers"][number];
export type FormRecipients = AuthoringResult<"forms.getRecipients">;

/** Which submissions the inbox shows: unhandled first, or handled, or all. */
export type InboxShow = "unhandled" | "handled" | "all";

/** The inbox's filter in the address (`?show=handled` or `?show=all`; the default unhandled is left out). */
export interface InboxSearch {
  show?: "handled" | "all";
}

export function readInboxSearch(search: Record<string, unknown>): InboxSearch {
  const show = search["show"];
  return show === "handled" || show === "all" ? { show } : {};
}

export function showOf(search: InboxSearch): InboxShow {
  return search.show ?? "unhandled";
}

/** The short form of a submission's id, to tell rows apart without opening them (the last part is the random one). */
export function shortId(id: string): string {
  return id.slice(-8);
}

/** What to display for one answer: chosen option labels, a checkbox's agreed text, else its values. */
export function answerLines(answer: SubmissionAnswer): string[] {
  if (answer.options.length > 0) return [answer.options.map((option) => (option.label ? option.label : option.key)).join(", ")];
  if (answer.agreedText !== null) return [answer.agreedText];
  if (answer.values.length === 0) return [""];
  return [...answer.values];
}
