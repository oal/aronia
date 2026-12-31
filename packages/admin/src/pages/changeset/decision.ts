// A changeset's decision, as its review takes it (M24): its diff read page after page as one, and
// Approve and Reject with what a person reviewed (the content hash they opened, sent with Approve, never a newer one),
// a comment, and the step-up round trip (what to approve kept in this tab, only a nonce in the return URL). The core
// decides every call; this holds no rule.
import { useInfiniteQuery, useMutation, useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import { describeProblem, type ProblemView } from "../../api.js";
import { useI18n } from "../../i18n/i18n.js";
import { keepIntent, takeKept } from "../../model/intents.js";
import { reviewActions } from "../../model/review.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { stepUpLink, stepUpWithResume, useResume } from "../../stepUp.js";

export type Diff = AuthoringResult<"changesets.diff">;
export type EntryDiff = Diff["entries"][number];

/** How many entries each changesets.diff call reads: the page loads them all, page after page, before Approve is offered. */
export const DIFF_PAGE_SIZE = 200;

/**
 * The diff's pages read so far, as one: every entry, the review and state as the last page had them, and whether the
 * whole changeset is loaded, from one content hash (pages read across an edit don't make a whole).
 */
export interface LoadedDiff {
  contentHash: string;
  state: Diff["state"];
  review: Diff["review"];
  /** The review it is compared with; null when nothing in it is known to have been read. */
  since: Diff["since"];
  entries: EntryDiff[];
  total: number;
  complete: boolean;
  consistent: boolean;
}

function mergePages(pages: readonly Diff[]): LoadedDiff | undefined {
  const last = pages[pages.length - 1];
  if (!last) return undefined;
  const consistent = pages.every((p) => p.contentHash === last.contentHash);
  return {
    contentHash: last.contentHash,
    state: last.state,
    review: last.review,
    // The first page has the entries taken out since.
    since: pages[0]?.since ?? null,
    entries: pages.flatMap((p) => p.entries),
    total: last.total,
    complete: consistent && (last.next ?? null) === null,
    consistent,
  };
}

/** Every page of a changeset's diff, one after another (read again from the start when it changed between two). */
export function useChangesetDiff(id: string) {
  const { api } = useApp();
  const pages = useInfiniteQuery({
    queryKey: ["changeset", id, "diff"],
    queryFn: ({ pageParam }) => api.call("changesets.diff", { changeset: id, limit: DIFF_PAGE_SIZE, ...(pageParam === null ? {} : { cursor: pageParam }) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  const loaded = useMemo(() => mergePages(pages.data?.pages ?? []), [pages.data]);
  useEffect(() => {
    if (pages.isError || pages.isFetching || !loaded) return;
    if (!loaded.consistent) {
      // It changed between two pages: read it again from the start.
      void pages.refetch();
    } else if (pages.hasNextPage) {
      void pages.fetchNextPage();
    }
  }, [pages, loaded]);
  return { pages, loaded, complete: loaded?.complete ? loaded : undefined };
}

/**
 * What a person asked to approve before the host sent them to step up: kept in this tab's sessionStorage (never in the
 * URL), with a random nonce that is the only thing the return URL carries. Coming back, the page approves only when
 * the URL's nonce is this tab's, the same person's, for this changeset, recent, and the content is still the hash the person reviewed; a
 * link with a nonce this browser never made does nothing.
 */
export interface ApproveIntent {
  changeset: string;
  contentHash: string;
  nonce: string;
  comment: string;
  at: number;
}

/** Stores the intent as `owner`'s (replacing any earlier one) and returns it. */
export function saveIntent(owner: string | null, changeset: string, contentHash: string, comment: string, now?: number): ApproveIntent {
  return keepIntent("approve", owner, { changeset, contentHash, comment }, now);
}

/**
 * The stored intent the return URL's nonce names, `user`'s own, for this changeset and still recent; it is cleared either way, so a
 * nonce acts at most once.
 */
export function takeIntent(user: string | null, changeset: string, nonce: string, now?: number): ApproveIntent | null {
  const kept = takeKept("approve", user, nonce, now);
  if (kept === null || kept["changeset"] !== changeset || typeof kept["contentHash"] !== "string") return null;
  return { changeset, nonce, contentHash: kept["contentHash"], comment: typeof kept["comment"] === "string" ? kept["comment"] : "", at: kept.at };
}

/** An entry's page on the site. */
export interface PublishedPage {
  entry: string;
  site: string;
  locale: string;
  path: string;
}

export interface DecisionOptions {
  id: string;
  /** The whole diff, once every page is in (Approve waits for it); undefined meanwhile. */
  view: LoadedDiff | undefined;
  /** The diff is being read. */
  fetching: boolean;
  /** `?resume=<nonce>`: back from the step-up page. */
  resume: string | null;
  /** Takes `resume` out of the address (it acts once). */
  onResumed: () => void;
  /** Where the step-up page comes back to (a path under the host with its query), else the changeset's page. */
  back?: string | null;
}

/**
 * Approve and Reject for a changeset: the hash the person opened (kept until they confirm they reviewed newer content),
 * the comments, the outcome (`done`, `problem`), and the step-up round trip, approving once on the way back when the
 * content is still what they reviewed.
 */
export function useChangesetDecision({ id, view, fetching, resume, onResumed, back = null }: DecisionOptions) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, session, navigate: go } = useApp();
  const client = useQueryClient();
  const [comment, setComment] = useState("");
  const [rejectComment, setRejectComment] = useState("");
  const [problem, setProblem] = useState<ProblemView | null>(null);
  const [said, setSaid] = useState<{ words: string; about: string | null } | null>(null);
  /** Where the pages this person published here are on the site. Kept here: the review is drawn anew as a published one's. */
  const [live, setLive] = useState<readonly PublishedPage[]>([]);
  /** What was done. `about`: the content hash it left the changeset at, where doing it changed the content. */
  const setDone = useCallback((words: string | null, about: string | null = null) => setSaid(words === null ? null : { words, about }), []);
  /** The content changed: what was said of the content before goes. */
  const outdateDone = useCallback((hash: string) => setSaid((now) => (now?.about === hash ? now : null)), []);

  // The content the person opened: Approve sends this hash, never a newer one they haven't looked at. If a refetch
  // brings other content, the page says so and Approve waits until they confirm they reviewed it as it is now.
  const [reviewedHash, setReviewedHash] = useState<string | null>(null);
  useEffect(() => {
    if (reviewedHash === null && view && resume === null) setReviewedHash(view.contentHash);
  }, [reviewedHash, view, resume]);

  const refresh = () => refreshAfterChange(client, id);

  const approve = useMutation({
    mutationFn: ({ contentHash, note }: { contentHash: string; note: string }) =>
      api.call("changesets.approve", { changeset: id, contentHash, ...(note ? { comment: note } : {}) }),
    onSuccess: async () => {
      setProblem(null);
      setDone(t("review.approvedDone"));
      await refresh();
    },
    onError: async (error, { contentHash, note }) => {
      const stepUp = stepUpLink(error);
      if (stepUp !== null) {
        // Confirm it's you, then come back here: this tab remembers what to approve; the URL carries only a nonce.
        const intent = saveIntent(session.info?.user.id ?? null, id, contentHash, note);
        go(stepUpWithResume(stepUp, intent.nonce, window.location.origin, back));
        return;
      }
      setDone(null);
      setProblem(describeProblem(error, i18n));
      await refresh();
    },
  });

  const reject = useMutation({
    // With the hash of what they read, so the next review can say what changed since. It isn't kept for content they hadn't.
    mutationFn: () => api.call("changesets.reject", { changeset: id, comment: rejectComment.trim(), ...(reviewedHash === null ? {} : { contentHash: reviewedHash }) }),
    onSuccess: async () => {
      setProblem(null);
      setRejectComment("");
      setDone(t("review.rejectedDone"));
      await refresh();
    },
    // Send back's dialog stays open and shows it.
    onError: async () => {
      setDone(null);
      await refresh();
    },
  });

  // Back from the step-up page: approve once, only what this tab asked to approve, if the content is still that.
  useResume(resume, view !== undefined && !fetching, (nonce, user) => {
    if (!view) return true;
    onResumed();
    const intent = takeIntent(user, id, nonce);
    if (intent === null) {
      // A link this tab never made, an old one or somebody else's: nothing is approved; the page is an ordinary review.
      setReviewedHash(view.contentHash);
      return false;
    }
    setComment(intent.comment);
    setReviewedHash(intent.contentHash);
    if (view.contentHash === intent.contentHash && reviewActions(view.state, view.review).canApprove) {
      approve.mutate({ contentHash: intent.contentHash, note: intent.comment });
    } else if (view.contentHash !== intent.contentHash) {
      setProblem({
        title: t("review.resumeChanged.title"),
        message: t("review.resumeChanged.message"),
        hint: t("review.resumeChanged.hint"),
        reason: "contentChanged",
        code: "conflict",
        stepUp: null,
        pages: [],
      });
    }
    return true;
  });

  const changedSince = reviewedHash !== null && view !== undefined && reviewedHash !== view.contentHash;
  /** The person reviewed the content as it is now. */
  const confirmReviewed = () => {
    if (view) setReviewedHash(view.contentHash);
    setProblem(null);
  };
  /** Approves what the person reviewed (nothing while it changed since and they haven't confirmed). */
  const approveReviewed = () => {
    if (reviewedHash !== null && !changedSince) approve.mutate({ contentHash: reviewedHash, note: comment.trim() });
  };
  return { comment, setComment, rejectComment, setRejectComment, problem, setProblem, done: said?.words ?? null, setDone, outdateDone, live, setLive, reviewedHash, changedSince, confirmReviewed, approve, approveReviewed, reject };
}
