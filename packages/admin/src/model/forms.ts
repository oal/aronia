// What the Forms section reads and keeps in its addresses (docs/spec/13-admin.md#forms). Which forms and submissions a
// person may see, what they may open and when submissions are deleted are the core's; this only shapes what it says.
import type { AuthoringResult, Formats } from "@aronia-cms/admin-extensions";
import type { FormsTranslate } from "../pages/forms/messages.js";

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

/** What to display for one answer: chosen option labels, a checkbox's agreed text, else its values. */
export function answerLines(answer: SubmissionAnswer): string[] {
  if (answer.options.length > 0) return [answer.options.map((option) => (option.label ? option.label : option.key)).join(", ")];
  if (answer.agreedText !== null) return [answer.agreedText];
  if (answer.values.length === 0) return [""];
  return [...answer.values];
}

/** The first three answers of a submission's stored summary, for the inbox row: the first text and the rest joined. */
export function summaryOfRow(row: Pick<SubmissionSummary, "summary">): { first: string; rest: string } {
  const texts = row.summary.map((line) => line.text).filter((text) => text.length > 0);
  return { first: texts[0] ?? "", rest: texts.slice(1).join(" · ") };
}

/**
 * A received time in a few words for a list: "5 min ago", "3 h ago", "Yesterday", else the day ("29 Dec").
 */
export function shortTime(value: string, t: FormsTranslate, day: Formats["day"], now: number = Date.now()): string {
  const time = Date.parse(value);
  if (Number.isNaN(time)) return "";
  const diff = now - time;
  const minute = 60_000;
  const hour = 60 * minute;
  if (diff < minute) return t("forms.time.now");
  if (diff < hour) return t("forms.time.minutes", { count: Math.max(1, Math.floor(diff / minute)) });
  const date = new Date(time);
  const today = new Date(now);
  const yesterday = new Date(now);
  yesterday.setDate(today.getDate() - 1);
  const sameDay = (a: Date, b: Date) => a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();
  if (sameDay(date, today)) return t("forms.time.hours", { count: Math.floor(diff / hour) });
  if (sameDay(date, yesterday)) return t("forms.time.yesterday");
  return day(value);
}

/** Whether a submission is three days from deletion or less, the only time the inbox list shows it. */
export function deletesSoon(deleteAt: string, now: number = Date.now()): boolean {
  const time = Date.parse(deleteAt);
  return !Number.isNaN(time) && time - now <= 3 * 24 * 60 * 60 * 1000;
}

/** Forms with something unhandled first, keeping the core's order within each group. */
export function unhandledFirst<T extends Pick<FormItem, "unhandled">>(items: readonly T[]): T[] {
  return [...items].sort((a, b) => Number((b.unhandled ?? 0) > 0) - Number((a.unhandled ?? 0) > 0));
}

/** One address a person wrote in the recipients field, with the line number they see. */
export interface RecipientLine {
  address: string;
  line: number;
}

/** The non-empty lines of the recipients field, trimmed, each with its 1-based line in what was typed. */
export function recipientLines(text: string): RecipientLine[] {
  const lines: RecipientLine[] = [];
  text.split(/\r?\n/).forEach((raw, index) => {
    const address = raw.trim();
    if (address.length > 0) lines.push({ address, line: index + 1 });
  });
  return lines;
}

/**
 * The submission before or after a position in the inbox's order (newest first, then id), or null at that end.
 * Position alone is enough, so it finds the neighbour whether or not the submission is still in the list.
 */
export function neighbourOf<T extends Pick<SubmissionSummary, "id" | "receivedAt">>(
  items: readonly T[],
  from: Pick<SubmissionSummary, "id" | "receivedAt">,
  direction: -1 | 1,
): T | null {
  const compare = (left: Pick<SubmissionSummary, "id" | "receivedAt">, right: Pick<SubmissionSummary, "id" | "receivedAt">): number => {
    const time = Date.parse(left.receivedAt) - Date.parse(right.receivedAt);
    if (time !== 0) return time;
    return left.id < right.id ? -1 : left.id > right.id ? 1 : 0;
  };
  let found: T | null = null;
  for (const row of items) {
    if (row.id === from.id) continue;
    const order = compare(row, from);
    // Newest first: a row with a negative order is older (later in the list), a positive one is newer (earlier).
    if (direction > 0 ? order >= 0 : order <= 0) continue;
    if (found === null || (direction > 0 ? compare(row, found) > 0 : compare(row, found) < 0)) found = row;
  }
  return found;
}
