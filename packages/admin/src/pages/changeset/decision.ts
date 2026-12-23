// A changeset's decision, shared by its page and the compare route (M24): its diff read page after page as one, and
// Approve and Reject with what a person reviewed (the content hash they opened, sent with Approve, never a newer one),
// a comment, and the step-up round trip (what to approve kept in this tab, only a nonce in the return URL). The core
// decides every call; this holds no rule.
import { useInfiniteQuery, useMutation, useQueryClient } from "@tanstack/react-query";
import { useEffect, useMemo, useRef, useState } from "react";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import { describeProblem, type ProblemView } from "../../api.js";
import { useI18n } from "../../i18n/i18n.js";
import { APPROVE_INTENT_KEY } from "../../model/intents.js";
import { reviewActions } from "../../model/review.js";
import { refreshAfterChange } from "../../components/refresh.js";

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
 * the URL's nonce is this tab's, for this changeset, recent, and the content is still the hash the person reviewed; a
 * link with a nonce this browser never made does nothing.
 */
export interface ApproveIntent {
  changeset: string;
  contentHash: string;
  nonce: string;
  comment: string;
  at: number;
}

/** How long an intent stays good: the step-up page's own window is minutes. */
export const INTENT_LIFETIME_MS = 15 * 60_000;

function newNonce(): string {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

/** Stores the intent (replacing any earlier one) and returns it. */
export function saveIntent(changeset: string, contentHash: string, comment: string, now: number = Date.now()): ApproveIntent {
  const intent: ApproveIntent = { changeset, contentHash, nonce: newNonce(), comment, at: now };
  try {
    sessionStorage.setItem(APPROVE_INTENT_KEY, JSON.stringify(intent));
  } catch {
    // Storage may be unavailable (a private window): coming back, the person approves again by hand.
  }
  return intent;
}

/**
 * The stored intent the return URL's nonce names, for this changeset and still recent; it is cleared either way, so a
 * nonce acts at most once.
 */
export function takeIntent(changeset: string, nonce: string, now: number = Date.now()): ApproveIntent | null {
  let stored: unknown = null;
  try {
    const text = sessionStorage.getItem(APPROVE_INTENT_KEY);
    sessionStorage.removeItem(APPROVE_INTENT_KEY);
    stored = text ? JSON.parse(text) : null;
  } catch {
    return null;
  }
  if (typeof stored !== "object" || stored === null) return null;
  const o = stored as Record<string, unknown>;
  if (o["nonce"] !== nonce || o["changeset"] !== changeset || typeof o["contentHash"] !== "string" || typeof o["at"] !== "number") return null;
  if (now - o["at"] > INTENT_LIFETIME_MS || o["at"] > now + 60_000) return null;
  return { changeset, nonce, contentHash: o["contentHash"], comment: typeof o["comment"] === "string" ? o["comment"] : "", at: o["at"] };
}

/**
 * The step-up page the problem names, coming back with `?resume=<nonce>` (and nothing else of the intent): to the page
 * the problem names (the changeset's), or to `back` (a path under the host, with its query: the compare route's).
 */
export function stepUpWithResume(stepUp: string, nonce: string, origin: string, back: string | null = null): string {
  const url = new URL(stepUp, origin);
  const named = url.searchParams.get("return") ?? "/admin/";
  const [path, query] = (back ?? named.split("?")[0] ?? "/admin/").split("?");
  const params = new URLSearchParams(back === null ? "" : (query ?? ""));
  params.delete("resume");
  params.set("resume", nonce);
  url.searchParams.set("return", `${path}?${params.toString()}`);
  return url.pathname + url.search;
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
  const { api, navigate: go } = useApp();
  const client = useQueryClient();
  const [comment, setComment] = useState("");
  const [rejectComment, setRejectComment] = useState("");
  const [problem, setProblem] = useState<ProblemView | null>(null);
  const [done, setDone] = useState<string | null>(null);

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
      const problemView = describeProblem(error, i18n);
      if (isAroniaError(error, "refused") && error.reason === "stepUpRequired" && problemView.stepUp) {
        // Confirm it's you, then come back here: this tab remembers what to approve; the URL carries only a nonce.
        const intent = saveIntent(id, contentHash, note);
        go(stepUpWithResume(problemView.stepUp, intent.nonce, window.location.origin, back));
        return;
      }
      setDone(null);
      setProblem(problemView);
      await refresh();
    },
  });

  const reject = useMutation({
    mutationFn: () => api.call("changesets.reject", { changeset: id, comment: rejectComment.trim() }),
    onSuccess: async () => {
      setProblem(null);
      setRejectComment("");
      setDone(t("review.rejectedDone"));
      await refresh();
    },
    onError: async (error) => {
      setDone(null);
      setProblem(describeProblem(error, i18n));
      await refresh();
    },
  });

  // Back from the step-up page: approve once, only what this tab asked to approve, if the content is still that.
  const resumed = useRef(false);
  const onResumedRef = useRef(onResumed);
  onResumedRef.current = onResumed;
  useEffect(() => {
    if (resume === null || resumed.current || !view || fetching) return;
    resumed.current = true;
    onResumedRef.current();
    const intent = takeIntent(id, resume);
    if (intent === null) {
      // A link this tab never made (or an old one): nothing is approved; the page is an ordinary review.
      setReviewedHash(view.contentHash);
      return;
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
  }, [resume, view, fetching, id, approve, t]);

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
  return { comment, setComment, rejectComment, setRejectComment, problem, setProblem, done, setDone, reviewedHash, changedSince, confirmReviewed, approve, approveReviewed, reject };
}
