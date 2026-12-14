import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState } from "react";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { Link } from "@tanstack/react-router";
import { mayRun, useAccess, useApp } from "../app.js";
import { describeProblem, errorText, explainReserved, type ProblemView } from "../api.js";
import { FieldChanges, type Titles } from "../components/FieldDiff.js";
import { useReferenceTitles } from "../components/useTitles.js";
import { Icon } from "../components/icons.js";
import { useBreadcrumbs } from "../components/frame.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Badge, Button, HashDetails, Notice, StateBadge, TextAreaField, useKindLabel } from "../components/ui.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { changeKey, groupChanges } from "../model/diff.js";
import { readForm, typeLabel, type FormModel } from "../model/form.js";
import { actorName, actorWithClient, authorText, changesetOffers, changesetTitle, methodLabel, reviewActions, stepLabel, type Review } from "../model/review.js";
import { refreshAfterChange } from "../components/refresh.js";
import { namesLabel, whoLabel } from "../model/visibility.js";
import { ChangesetManage } from "./changeset/ChangesetActions.js";
import { ChangesetEntries } from "./changeset/ChangesetEntries.js";
import { fullScreenSearch } from "../editor/preview/fullScreen.js";
import { sitePath } from "../editor/preview/link.js";

/** How many of a changeset's entries Preview looks at for a page to open, and how many it reads at once. */
const PREVIEW_LOOKS = 20;
const PREVIEW_AT_ONCE = 5;

/** `fn` over `items`, at most `limit` at once; the results in the items' order. */
async function inParallel<T, R>(items: readonly T[], limit: number, fn: (item: T) => Promise<R>): Promise<R[]> {
  const results = new Array<R>(items.length);
  let next = 0;
  const worker = async () => {
    while (next < items.length) {
      const at = next++;
      results[at] = await fn(items[at]!);
    }
  };
  await Promise.all(Array.from({ length: Math.min(limit, items.length) }, worker));
  return results;
}

/** How often the page reads the changeset again. */
const REFRESH_MS = 30_000;

type Diff = AuthoringResult<"changesets.diff">;
type EntryDiff = Diff["entries"][number];

/** How many entries each changesets.diff call reads: the page loads them all, page after page, before Approve is offered. */
export const DIFF_PAGE_SIZE = 200;

/**
 * The diff's pages read so far, as one: every entry, the review and state as the last page had them, and whether the
 * whole changeset is loaded, from one content hash (pages read across an edit don't make a whole).
 */
interface LoadedDiff {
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

const INTENT_KEY = "aronia:approve-intent";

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
    sessionStorage.setItem(INTENT_KEY, JSON.stringify(intent));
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
    const text = sessionStorage.getItem(INTENT_KEY);
    sessionStorage.removeItem(INTENT_KEY);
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

/** The step-up page the problem names, coming back to this page with `?resume=<nonce>` (and nothing else of the intent). */
export function stepUpWithResume(stepUp: string, nonce: string, origin: string): string {
  const url = new URL(stepUp, origin);
  const back = url.searchParams.get("return") ?? "/admin/";
  const [path] = back.split("?");
  url.searchParams.set("return", `${path}?resume=${encodeURIComponent(nonce)}`);
  return url.pathname + url.search;
}

export function ChangesetReview({ id, resume }: { id: string; resume: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, config, navigate: go } = useApp();
  const access = useAccess();
  const kindLabel = useKindLabel();
  const client = useQueryClient();
  const navigate = useNavigate();
  // Read again every 30 seconds and when the tab comes back: someone may edit, approve, schedule or publish it meanwhile.
  const changeset = useQuery({
    queryKey: ["changeset", id, "get"],
    queryFn: () => api.call("changesets.get", { changeset: id }),
    staleTime: REFRESH_MS,
    refetchInterval: REFRESH_MS,
    refetchIntervalInBackground: false,
    refetchOnWindowFocus: "always",
  });
  // Every page of the diff, one after another: a reviewer approves the whole changeset, so all of it is shown first.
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
  const diff = { data: loaded?.complete ? loaded : undefined, isFetching: pages.isFetching };
  // The changeset's content changed (an edit, an entry added or removed, an agent's write): the diff and the validation
  // are read again for it, and the approval state comes with them.
  // Only a change of the hash changesets.get reports counts (not a difference from the diff's, which may be newer).
  const [done, setDone] = useState<string | null>(null);
  const currentHash = changeset.data?.contentHash;
  const seenHash = useRef<string | undefined>(undefined);
  useEffect(() => {
    const before = seenHash.current;
    seenHash.current = currentHash;
    if (before === undefined || currentHash === undefined || before === currentHash) return;
    // What the last decision said ("Approved…") was about the content before.
    setDone(null);
    if (loaded?.contentHash === currentHash) return;
    void client.invalidateQueries({ queryKey: ["changeset", id, "diff"] });
    void client.invalidateQueries({ queryKey: ["changeset", id, "validate"] });
  }, [currentHash, loaded?.contentHash, client, id]);
  const validation = useQuery({ queryKey: ["changeset", id, "validate"], queryFn: () => api.call("changesets.validate", { changeset: id }) });
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => readForm(schema.data?.manifest, i18n.lang), [schema.data, i18n.lang]);

  const changedValues = useMemo(() => (loaded?.entries ?? []).flatMap((entry) => entry.parts.flatMap((part) => part.changes.flatMap((change) => [change.before, change.after]))), [loaded]);
  const titles = useReferenceTitles(changedValues);

  const [comment, setComment] = useState("");
  const [rejecting, setRejecting] = useState(false);
  const [rejectComment, setRejectComment] = useState("");
  const [problem, setProblem] = useState<ProblemView | null>(null);

  // The content the person opened: Approve sends this hash, never a newer one they haven't looked at. If a refetch
  // brings other content, the page says so and Approve waits until they confirm they reviewed it as it is now.
  const [reviewedHash, setReviewedHash] = useState<string | null>(null);
  useEffect(() => {
    if (reviewedHash === null && diff.data && resume === null) setReviewedHash(diff.data.contentHash);
  }, [reviewedHash, diff.data, resume]);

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
      const view = describeProblem(error, i18n);
      if (isAroniaError(error, "refused") && error.reason === "stepUpRequired" && view.stepUp) {
        // Confirm it's you, then come back here: this tab remembers what to approve; the URL carries only a nonce.
        const intent = saveIntent(id, contentHash, note);
        go(stepUpWithResume(view.stepUp, intent.nonce, window.location.origin));
        return;
      }
      setDone(null);
      setProblem(view);
      await refresh();
    },
  });

  const reject = useMutation({
    mutationFn: () => api.call("changesets.reject", { changeset: id, comment: rejectComment.trim() }),
    onSuccess: async () => {
      setProblem(null);
      setRejecting(false);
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
  useEffect(() => {
    if (resume === null || resumed.current || !diff.data || diff.isFetching) return;
    resumed.current = true;
    void navigate({ to: "/changesets/$id", params: { id }, search: {}, replace: true });
    const intent = takeIntent(id, resume);
    if (intent === null) {
      // A link this tab never made (or an old one): nothing is approved; the page is an ordinary review.
      setReviewedHash(diff.data.contentHash);
      return;
    }
    setComment(intent.comment);
    setReviewedHash(intent.contentHash);
    if (diff.data.contentHash === intent.contentHash && reviewActions(diff.data.state, diff.data.review).canApprove) {
      approve.mutate({ contentHash: intent.contentHash, note: intent.comment });
    } else if (diff.data.contentHash !== intent.contentHash) {
      setProblem({
        title: t("review.resumeChanged.title"),
        message: t("review.resumeChanged.message"),
        hint: t("review.resumeChanged.hint"),
        reason: "contentChanged",
        code: "conflict",
        stepUp: null,
      });
    }
  }, [resume, diff.data, diff.isFetching, id, navigate, approve, t]);

  // Preview (M22-A): the full-screen preview at the changeset's first page (in the changeset's order, the first of its
  // first 20 entries with an address there, its own or its place's in the changeset's tree), else the front page of the
  // first entry's site; Exit comes back here. The entries are read a few at a time, not one after another.
  const preview = useMutation({
    mutationFn: async () => {
      if (!config.previewUrl) throw new Error(t("review.preview.nothing"));
      const look = async (item: { entry: string }) => {
        const entry = await api.call("entries.get", { entry: item.entry, changeset: id });
        const site = entry.sys.site;
        if (!site) return null;
        let url = entry.sys.url ?? null;
        if (url === null) {
          const tree = await api.call("sites.tree", { site, root: entry.id, depth: 0, changeset: id, locale: entry.locale ?? null, limit: 1 }).catch(() => null);
          url = tree?.items.find((node) => node.id === entry.id)?.url ?? null;
        }
        return { site, locale: entry.locale ?? null, path: url === null ? null : sitePath(url) };
      };
      const pages = await inParallel((loaded?.entries ?? []).slice(0, PREVIEW_LOOKS), PREVIEW_AT_ONCE, look);
      const found = pages.find((page) => page !== null && page.path !== null) ?? null;
      if (found !== null && found.path !== null) return { site: found.site, path: found.path, locale: found.locale };
      const fallback = pages.find((page) => page !== null) ?? null;
      if (fallback === null) throw new Error(loaded && loaded.entries.length > 0 ? t("review.preview.noSite") : t("review.preview.nothing"));
      return { site: fallback.site, locale: fallback.locale, path: "/" };
    },
    onSuccess: (page) => {
      void navigate({ to: "/preview", search: fullScreenSearch({ site: page.site, changeset: id, path: page.path, locale: page.locale, from: `/changesets/${id}` }) });
    },
    onError: (error) => setProblem(describeProblem(error, i18n)),
  });

  useDocumentTitle(changeset.data ? changesetTitle(changeset.data, i18n) : t("nav.changesets"));
  // The top line's breadcrumbs lead back to the list (they replace the page's own back link since M16-B).
  useBreadcrumbs([{ label: t("nav.changesets"), to: "/changesets" }, { label: changeset.data ? changesetTitle(changeset.data, i18n) : t("nav.changesets") }]);


  if (changeset.isPending || (pages.isPending && !pages.isError)) return <Loading label={t("review.loading")} />;
  if (changeset.isError) return <ProblemNotice error={changeset.error} />;
  if (pages.isError) return <ProblemNotice error={pages.error} />;
  if (!loaded) return <Loading label={t("review.loading")} />;

  // Shown as the pages arrive; Approve waits until every page is in (a reviewer approves the whole changeset).
  const view = loaded;
  const actions = reviewActions(changeset.data.state, changeset.data.review);
  // access.mine hides what would be refused (a convenience: the core decides every call).
  const mayApprove = access.data === undefined || (access.data.approve && mayRun(access.data, "changesets.approve"));
  const canApprove = actions.canApprove && mayApprove;
  const canReject = actions.canReject && mayRun(access.data, "changesets.reject");
  const offers = changesetOffers(changeset.data.state, (op) => mayRun(access.data, op));
  const changedSince = reviewedHash !== null && reviewedHash !== view.contentHash;
  const busy = approve.isPending || reject.isPending || diff.isFetching || !view.complete;
  return (
    <article className="review" aria-busy={busy}>
      <header className="page-header review-header">
        <div className="page-header-text">
          <div className="review-badges">
            <StateBadge state={changeset.data.state} testId="state" />
            {changeset.data.kind !== "named" ? <span className="chip">{kindLabel(changeset.data.kind)}</span> : null}
            {/* An approved changeset's state badge says it already (and a done notice may too): this one is for a
                changeset approved in another state (scheduled, say). */}
            {changeset.data.review.approved && changeset.data.state !== "approved" ? (
              <Badge tone="success" className="badge-approved">
                <Icon name="check" />
                {t("review.badge.approved")}
              </Badge>
            ) : null}
            {changeset.data.review.approvalStale ? (
              <Badge tone="danger" className="badge-stale">
                {t("review.badge.stale")}
              </Badge>
            ) : null}
          </div>
          <h1>{changesetTitle(changeset.data, i18n)}</h1>
          {changeset.data.description ? <p className="page-lede">{changeset.data.description}</p> : null}
          <HashDetails hash={view.contentHash} testId="content-hash" />
        </div>
        {config.previewUrl && view.entries.length > 0 && mayRun(access.data, "preview.createToken") ? (
          <div className="page-actions">
            <Button icon="fullScreen" onPress={() => preview.mutate()} isDisabled={preview.isPending} data-testid="changeset-preview">
              {preview.isPending ? t("review.preview.opening") : t("review.preview.open")}
            </Button>
          </div>
        ) : null}
      </header>

      {done ? (
        <Notice tone="success" role="status">
          <p>{done}</p>
        </Notice>
      ) : null}
      {problem ? <ProblemNotice problem={problem} /> : null}
      {changeset.data.conflicts > 0 ? (
        <Notice tone="warning" role="alert" testId="changeset-conflicts" title={t("csEntries.conflictsTitle", { count: changeset.data.conflicts })}>
          <p>{t("csEntries.conflictsText")}</p>
        </Notice>
      ) : null}
      {changedSince && actions.canApprove ? (
        <Notice tone="warning" role="alert" testId="changed-since" title={t("review.changedSince.title")}>
          <p>{t("review.changedSince.text")}</p>
          {reviewedHash !== null ? <HashDetails hash={view.contentHash} opened={reviewedHash} summary={t("review.changedSince.hashes")} testId="changed-since-hash" /> : null}
          <div className="buttons">
            <Button
              onPress={() => {
                setReviewedHash(view.contentHash);
                setProblem(null);
              }}
            >
              {t("review.changedSince.confirm")}
            </Button>
          </div>
        </Notice>
      ) : null}

      <div className="review-layout">
        <div className="review-aside">
          <ChangesetManage view={changeset.data} />
          <section className="card decide-card" aria-labelledby="decide">
            <h2 id="decide" className="section-title">
              {t("review.decision")}
            </h2>
            {actions.why ? <p className="section-text">{t(actions.why)}</p> : null}
            {actions.canApprove && !mayApprove ? <p className="section-text">{t("review.cannotApprove")}</p> : null}
            {canApprove ? (
              <form
                className="decide"
                onSubmit={(e) => {
                  e.preventDefault();
                  if (reviewedHash !== null && !changedSince) approve.mutate({ contentHash: reviewedHash, note: comment.trim() });
                }}
              >
                <TextAreaField label={t("review.comment")} value={comment} onChange={setComment} maxLength={2000} rows={3} />
                <div className="buttons">
                  <Button type="submit" variant="primary" icon="check" isDisabled={busy || changedSince || reviewedHash === null}>
                    {approve.isPending ? t("review.approving") : t("review.approve")}
                  </Button>
                  {canReject ? (
                    <Button onPress={() => setRejecting((r) => !r)} aria-expanded={rejecting} isDisabled={busy}>
                      {t("review.rejectToggle")}
                    </Button>
                  ) : null}
                </div>
              </form>
            ) : null}
            {rejecting && canReject ? (
              <form
                className="decide decide-reject"
                onSubmit={(e) => {
                  e.preventDefault();
                  reject.mutate();
                }}
              >
                <TextAreaField label={t("review.rejectComment")} value={rejectComment} onChange={setRejectComment} isRequired maxLength={2000} rows={3} />
                <div className="buttons">
                  <Button type="submit" variant="danger" isDisabled={busy || rejectComment.trim().length === 0}>
                    {reject.isPending ? t("review.rejecting") : t("review.reject")}
                  </Button>
                </div>
              </form>
            ) : null}
          </section>
          <Validation result={validation.data} error={validation.error} pending={validation.isPending} />
        </div>

        <div className="review-main">
          <ChangesetEntries view={changeset.data} canAdd={offers.addEntry} canRemove={offers.removeEntry} />
          <section className="changes" aria-labelledby="changes">
            <div className="section-head-row">
              <h2 id="changes" className="section-title">
                {t("review.changes")}
              </h2>
              {view.complete && view.total > 0 ? (
                <p className="section-count" data-testid="diff-count">
                  {t("review.count", { count: view.total })}
                </p>
              ) : null}
            </div>
            {!view.complete ? (
              <Notice tone="info" role="status" testId="diff-progress">
                <p>{t("review.progress", { loaded: view.entries.length, total: view.total })}</p>
              </Notice>
            ) : null}
            {view.entries.length === 0 && view.complete ? (
              <p className="section-text">{t("review.nothing")}</p>
            ) : (
              view.entries.map((entry) => <EntryChanges key={entry.entry} entry={entry} changeset={id} model={model} titles={titles} />)
            )}
          </section>
          {view.review ? <History review={view.review} /> : null}
        </div>
      </div>
    </article>
  );
}

function Validation({ result, error, pending }: { result: AuthoringResult<"changesets.validate"> | undefined; error: Error | null; pending: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const words = explainReserved(result?.problem?.reason, result?.problem?.extensions, i18n) ?? { title: result?.problem?.title ?? "", message: result?.problem?.detail, hint: result?.problem?.hint };
  return (
    <section className="card validation-card" aria-labelledby="validation">
      <h2 id="validation" className="section-title">
        {t("review.validation")}
      </h2>
      {pending ? (
        <Loading label={t("review.validating")} />
      ) : error ? (
        <ProblemNotice error={error} />
      ) : result?.valid ? (
        <p className="validation-ok">
          <Icon name="check" />
          {t("review.valid")}
        </p>
      ) : result?.problem ? (
        <Notice tone="warning" role="alert" title={words.title}>
          {words.message ? <p>{words.message}</p> : null}
          {result.problem.errors && result.problem.errors.length > 0 ? (
            <ul className="problem-list">
              {result.problem.errors.map((e, i) => (
                <li key={i}>
                  <code>{e.pointer}</code> {errorText(e, i18n)}
                </li>
              ))}
            </ul>
          ) : null}
          {words.hint ? <p className="notice-hint">{words.hint}</p> : null}
        </Notice>
      ) : null}
    </section>
  );
}

/** The locale an entry's first changed variant is in (the editor opens there). */
function firstLocale(entry: EntryDiff): string | null {
  return entry.parts.find((p) => p.locale !== null)?.locale ?? null;
}

function EntryChanges({ entry, changeset, model, titles }: { entry: EntryDiff; changeset: string; model: FormModel; titles: Titles }) {
  const i18n = useI18n();
  const { t } = i18n;
  const title = entry.title ?? t("entry.untitled");
  // Only the variants it changes: a part with no field changes and no conflict says nothing.
  const parts = entry.parts.filter((p) => p.changes.length > 0 || p.conflicts.length > 0);
  // A new entry's "Created" says what its New entry badge says already.
  // A visibility change is a row of its own below, with what it does to the pages it covers.
  const structural = entry.changes.filter((c) => !(entry.created && c.kind === "create") && !(entry.visibility && c.kind === "visibility"));
  return (
    <section className="card entry" aria-label={title}>
      <header className="entry-header">
        <h3 className="entry-title">
          <Link to="/entries/$id" params={{ id: entry.entry }} search={{ changeset, ...(firstLocale(entry) ? { locale: firstLocale(entry)! } : {}) }}>
            {title}
          </Link>
        </h3>
        <span className="chip">{typeLabel(model, entry.type)}</span>
        {entry.created ? (
          <Badge tone="success" className="badge-added">
            {t("review.newEntry")}
          </Badge>
        ) : null}
      </header>
      {structural.length > 0 ? (
        <ul className="structural">
          {structural.map((c, i) => {
            const key = changeKey(c.kind);
            return (
              <li key={i}>
                <span className={`badge badge-${c.kind}`}>{key ? t(key) : c.kind}</span>
                {c.locale ? <span className="muted"> ({i18n.languageName(c.locale)})</span> : null}
              </li>
            );
          })}
        </ul>
      ) : null}
      {entry.visibility ? <VisibilityChange change={entry.visibility} model={model} /> : null}
      {parts.length === 0 && structural.length === 0 && !entry.visibility ? <p className="muted">{t("review.noFieldChanges")}</p> : null}
      {parts.map((part) => (
        <div className="part" key={part.locale ?? "invariant"}>
          <h4 className="part-head">{part.locale ? t("review.part.locale", { locale: i18n.languageName(part.locale) }) : t("review.part.invariant")}</h4>
          {part.conflicts.length > 0 ? (
            <Notice tone="warning" role="alert">
              <p>{t("review.conflicts", { count: part.conflicts.length })}</p>
            </Notice>
          ) : null}
          {groupChanges(part.changes).map((group) => (
            <FieldChanges key={group.field} group={group} type={entry.type} model={model} titles={titles} />
          ))}
        </div>
      ))}
    </section>
  );
}

/**
 * What a changeset does to who reads an entry's pages, against what readers have now: its visibility change from what to
 * what, or a move under a parent that reads differently (the entry's own visibility stays), and how many pages it opens
 * up (highlighted) or closes.
 */
function VisibilityChange({ change, model }: { change: NonNullable<EntryDiff["visibility"]>; model: FormModel }) {
  const i18n = useI18n();
  const { t } = i18n;
  const who = whoLabel(change.pages[0]?.after ?? [], model, i18n);
  const byMove = change.before.length === change.after.length && change.before.every((name, i) => name === change.after[i]);
  return (
    <div className={`review-visibility${change.widens ? " review-visibility-widens" : ""}`} data-testid="review-visibility" data-widens={change.widens ? "" : undefined}>
      <p>
        <span className="badge badge-visibility">{t("change.visibility")}</span>{" "}
        {byMove
          ? t("visibility.review.byMove")
          : t("visibility.review.change", { before: namesLabel(change.before, model, i18n), after: namesLabel(change.after, model, i18n) })}
      </p>
      {change.count > 0 ? (
        change.widens ? (
          <Notice tone="warning">
            <p>
              {t("visibility.review.widens", { count: change.count, who })}
            </p>
          </Notice>
        ) : (
          <p className="muted">{t("visibility.review.narrows", { count: change.count, who })}</p>
        )
      ) : null}
    </div>
  );
}

function History({ review }: { review: Review }) {
  const i18n = useI18n();
  const { t } = i18n;
  const history = review.history ?? [];
  const authors = review.authors ?? [];
  return (
    <section className="card history-card" aria-labelledby="history">
      <h2 id="history" className="section-title">
        {t("review.history")}
      </h2>
      {authors.length > 0 ? (
        <p className="section-text">{t("review.writtenBy", { authors: i18n.list(authors.map((a) => authorText(a, actorName(a, i18n), i18n))) })}</p>
      ) : null}
      {history.length === 0 ? (
        <p className="muted">{t("review.noSteps")}</p>
      ) : (
        <ol className="history">
          {history.map((step, i) => {
            const method = methodLabel(step.method, i18n);
            return (
              <li key={i} className={`step step-${step.kind}`}>
                <span className="history-dot" aria-hidden="true" />
                <div className="history-body">
                  <p>
                    <strong>{stepLabel(step.kind, i18n)}</strong>{" "}
                    {t("review.by", { who: actorWithClient(step.by, i18n) })}
                    {method ? ` ${method}` : ""}
                  </p>
                  <p className="history-time">
                    <time dateTime={step.at}>{i18n.dateTime(step.at)}</time>
                  </p>
                  {step.comment ? <blockquote>{step.comment}</blockquote> : null}
                </div>
              </li>
            );
          })}
        </ol>
      )}
    </section>
  );
}
