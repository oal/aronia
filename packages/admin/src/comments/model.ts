// Comments on content as the admin shows them (docs/spec/15-comments.md#in-the-admin): which go to an agent unless the person says
// otherwise, in which order they stand, and what the page is told of each. Holds no content rule: what may be done is the core's.
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { CommentMark } from "../editor/preview/link.js";

export type Comment = AuthoringResult<"comments.list">["items"][number];
export type Reply = NonNullable<Comment["replies"]>[number];

/** The most comments a page of `comments.list` has. */
export const PAGE = 100;

/** The most entries `comments.list` takes, and a page names. */
export const ENTRIES = 200;

/** An agent answered last, without fixing it: somebody has to say something, or do it. */
export function waitsForPerson(comment: Comment): Reply | null {
  const last = comment.replies?.at(-1);
  return comment.state === "open" && !comment.fixedIn && last?.agent === true ? last : null;
}

/** Whether a comment goes to an agent until the person says otherwise: not one already fixed, or that an agent answered. */
export function startsTicked(comment: Comment): boolean {
  return mayBeFixed(comment) && waitsForPerson(comment) === null;
}

/** Whether there is something left to fix. */
const ID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

/** Whether what a page named as an entry can be one: the page is a site's own, and one wrong id would be refused with all the others. */
export const isEntryId = (id: string) => ID.test(id);

export function mayBeFixed(comment: Comment): boolean {
  return comment.state === "open" && !comment.fixedIn;
}

/** Whether a comment is about what this language of its entry shows. */
export function inLocale(comment: Comment, locale: string | null): boolean {
  return comment.anchor.locale === null || locale === null || comment.anchor.locale === locale;
}

/** The comments in the page's order, those it doesn't show after them, as they were. */
export function inPageOrder(comments: readonly Comment[], found: readonly string[]): Comment[] {
  const at = new Map(found.map((id, i) => [id, i]));
  return comments.map((comment, i) => ({ comment, i })).sort((a, b) => (at.get(a.comment.id) ?? Infinity) - (at.get(b.comment.id) ?? Infinity) || a.i - b.i).map((c) => c.comment);
}

/** The site's comments as the list has them: the open page's in its order, the others as they were written. */
export function siteOrder(read: readonly Comment[], entry: string | null, found: readonly string[]): readonly Comment[] {
  const at = read.findIndex((c) => c.entry.id === entry);
  if (at < 0) return read;
  const rest = read.filter((c) => c.entry.id !== entry);
  return [...rest.slice(0, at), ...inPageOrder(read.filter((c) => c.entry.id === entry), found), ...rest.slice(at)];
}

/** Comments once each, from several reads. */
export function onceEach(...reads: readonly (readonly Comment[])[]): Comment[] {
  return [...new Map(reads.flat().map((c) => [c.id, c])).values()];
}

/** Those an agent finds only when it names their changeset, by it: their entry exists nowhere else. */
export function onlyInChangesets(comments: readonly Comment[]): { changeset: string; ids: string[] }[] {
  const groups = new Map<string, string[]>();
  for (const { id, entry } of comments) if (entry.changeset !== null) groups.set(entry.changeset, [...(groups.get(entry.changeset) ?? []), id]);
  return [...groups].map(([changeset, ids]) => ({ changeset, ids }));
}

/** This page's comments: its entry's, and those of other entries it shows (an author's name). */
export function onPage(own: readonly Comment[], others: readonly Comment[], entry: string | null, locale: string | null, found: readonly string[]): Comment[] {
  const shown = new Set(found);
  return inPageOrder([...own.filter((c) => inLocale(c, locale) || shown.has(c.id)), ...others.filter((c) => c.entry.id !== entry && shown.has(c.id))], found);
}

/** Comments by the entry they are on, in the order the entries come. */
export function byEntry(comments: readonly Comment[]): { entry: Comment["entry"]; comments: Comment[] }[] {
  const groups = new Map<string, { entry: Comment["entry"]; comments: Comment[] }>();
  for (const comment of comments) {
    const group = groups.get(comment.entry.id);
    if (group) group.comments.push(comment);
    else groups.set(comment.entry.id, { entry: comment.entry, comments: [comment] });
  }
  return [...groups.values()];
}

/** What is being commented on: an entry, or text or a picture in a field of it. */
export interface Draft {
  entry: string;
  locale: string | null;
  path: string | null;
  quote: string | null;
  before: string;
  after: string;
}

/** The id the page knows the comment being written by. */
export const DRAFT_ID = "draft";

/** What is typed about these words is kept under, until it is sent: other words have a text of their own. */
export function draftKey({ entry, locale, path, quote, before, after }: Draft): string {
  return JSON.stringify([entry, locale, path, quote, before, after]);
}

/** `comments.create`'s anchor: each part only where it says something. */
export function anchorOf(draft: Draft) {
  return {
    entry: draft.entry,
    ...(draft.locale !== null ? { locale: draft.locale } : {}),
    ...(draft.path !== null ? { path: draft.path } : {}),
    ...(draft.path !== null && draft.quote !== null ? { quote: draft.quote, ...(draft.before ? { before: draft.before } : {}), ...(draft.after ? { after: draft.after } : {}) } : {}),
  };
}

export function draftMark(draft: Draft): CommentMark {
  return { id: DRAFT_ID, entry: draft.entry, locale: draft.locale, path: draft.path, ...(draft.quote !== null ? { quote: draft.quote, before: draft.before, after: draft.after } : {}), tone: "draft" };
}

/** What the page marks for a comment; `label` is on its marker, `name` what the marker is called. */
export function markOf(comment: Comment, label: string, name: string): CommentMark {
  const { locale, path, quote, before, after } = comment.anchor;
  return {
    id: comment.id,
    entry: comment.entry.id,
    locale,
    path,
    ...(quote !== null ? { quote, ...(before !== null ? { before } : {}), ...(after !== null ? { after } : {}) } : {}),
    tone: comment.fixedIn ? "fixed" : "open",
    label,
    name,
  };
}

const MARKS_KEY = "aronia:comment-marks";

/** Whether the page shows the comments' marks, as the person left it in this browser. */
export function readMarks(): boolean {
  try {
    return localStorage.getItem(MARKS_KEY) !== "hidden";
  } catch {
    return true;
  }
}

export function writeMarks(shown: boolean): void {
  try {
    if (shown) localStorage.removeItem(MARKS_KEY);
    else localStorage.setItem(MARKS_KEY, "hidden");
  } catch {
    // Without storage the choice lasts until the page loads again.
  }
}
