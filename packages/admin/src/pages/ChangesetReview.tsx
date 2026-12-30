import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { Link } from "@tanstack/react-router";
import { mayRun, useAccess, useAnyPreview, useApp, useHasPreview, useSessionInfo, useSite } from "../app.js";
import { ChangesetSites } from "../components/ChangesetSites.js";
import { siteLabelOf } from "../model/site.js";
import { cyclePages, describeProblem, errorHint, errorText, explainProblem } from "../api.js";
import { useReferenceTitles } from "../components/useTitles.js";
import { Icon } from "../components/icons.js";
import { useBreadcrumbs } from "../components/frame.js";
import { CyclePages } from "../components/CyclePages.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { NotFound } from "../components/Shell.js";
import { Badge, Button, CheckboxField, HashDetails, Notice, StateBadge, TextAreaField, useKindLabel } from "../components/ui.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { readForm, typeLabel, type FormModel } from "../model/form.js";
import { actorName, actorWithClient, authorText, changesetOffers, changesetTitle, methodLabel, reviewActions, stepLabel, type Review } from "../model/review.js";
import { ChangesetManage } from "./changeset/ChangesetActions.js";
import { useChangesetDecision, useChangesetDiff } from "./changeset/decision.js";
import { ChangesetEntries } from "./changeset/ChangesetEntries.js";
import { fullScreenSearch } from "../editor/preview/fullScreen.js";
import { changesetPreviewPage, entriesWithPages } from "../editor/preview/changesetPage.js";
import { isTakenDown, publishedFingerprint, publishedPlace, useChangesetComparison, type ComparedEntry } from "./compare/published.js";
import { isReviewed, useReviewed, type Ticks } from "./compare/reviewed.js";
import { PagePictures, PictureBudgetProvider, PicturesNote } from "./changeset/PagePictures.js";

/** How often the page reads the changeset again. */
const REFRESH_MS = 30_000;

export { DIFF_PAGE_SIZE, saveIntent, takeIntent, type ApproveIntent } from "./changeset/decision.js";

export function ChangesetReview({ id, resume }: { id: string; resume: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const anyPreview = useAnyPreview();
  const hasPreview = useHasPreview();
  const { sites } = useSite();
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
  const { pages, loaded, complete } = useChangesetDiff(id);
  const diff = useMemo(() => ({ data: complete, isFetching: pages.isFetching }), [complete, pages.isFetching]);
  // The changeset's content changed (an edit, an entry added or removed, an agent's write): the diff and the validation
  // are read again for it, and the approval state comes with them.
  // Only a change of the hash changesets.get reports counts (not a difference from the diff's, which may be newer).
  const decision = useChangesetDecision({
    id,
    view: diff.data,
    fetching: diff.isFetching,
    resume,
    onResumed: () => void navigate({ to: "/changesets/$id", params: { id }, search: {}, replace: true }),
  });
  const { comment, setComment, rejectComment, setRejectComment, problem, setProblem, done, setDone, reviewedHash, approve, reject } = decision;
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
  // A published changeset's entries (M24-B2): its diff is empty once its drafts are gone, so its changes are listed from changesets.compare.
  const published = changeset.data?.state === "published";
  // Validation says whether it would publish: nothing to say of one that has (M24-C).
  const validation = useQuery({ queryKey: ["changeset", id, "validate"], enabled: changeset.data !== undefined && !published, queryFn: () => api.call("changesets.validate", { changeset: id }) });
  // Compare on pages (M24): an open changeset's, beside its preview, and a published one's (M24-B2, which has no preview).
  // Some site has a preview address here (each site's own, sites.list's `preview`); whether one this changeset touches does is `previewable`, below.
  const previews = anyPreview && mayRun(access.data, "preview.createToken");
  const compares = previews && (comparable(changeset.data?.state) || published);
  // A published changeset's entries; for an open one, only the pages that show its entries without a page of their own.
  const comparison = useChangesetComparison(id, published || compares);
  const shownOn = useMemo(() => new Map((comparison.data?.entries ?? []).flatMap((e) => (e.shownOn ? [[e.entry, e.shownOn] as const] : []))), [comparison.data]);
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => readForm(schema.data?.manifest, i18n.lang), [schema.data, i18n.lang]);

  const changedValues = useMemo(() => (loaded?.entries ?? []).flatMap((entry) => entry.parts.flatMap((part) => part.changes.flatMap((change) => [change.before, change.after]))), [loaded]);
  const titles = useReferenceTitles(changedValues, id);
  // The Reviewed ticks (Checked, for a published changeset) the compare route keeps in this browser, shown on each entry here too.
  const user = useSessionInfo()?.user.id ?? null;
  const { ticks, set: setTick } = useReviewed(user, id);

  const [rejecting, setRejecting] = useState(false);

  // Preview (M22-A): the full-screen preview at the changeset's first page (in the changeset's order, the first of its
  // first 20 entries with an address there, its own or its place's in the changeset's tree), else the front page of the
  // first entry's site; Exit comes back here. The entries are read a few at a time, not one after another.
  const preview = useMutation({
    mutationFn: async () => {
      if (!anyPreview) throw new Error(t("review.preview.nothing"));
      // Its entries on a site with a preview address here (each site's own, sites.list's `preview`).
      const page = await changesetPreviewPage(api, id, entriesWithPages(loaded?.entries ?? []), hasPreview);
      if (page === "nothing") throw new Error(t("review.preview.nothing"));
      if (page === "noSite") throw new Error(t("review.preview.noSite"));
      return page;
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
  if (changeset.isError) return isAroniaError(changeset.error, "not_found") ? <NotFound /> : <ProblemNotice error={changeset.error} />;
  if (pages.isError) return <ProblemNotice error={pages.error} />;
  if (!loaded) return <Loading label={t("review.loading")} />;

  // Shown as the pages arrive; Approve waits until every page is in (a reviewer approves the whole changeset).
  const view = loaded;
  // Preview needs a site it touches with a preview address here (one of shared entries alone is looked up as it opens).
  const touched = changeset.data.sites ?? [];
  const previewable = touched.length === 0 || touched.some(hasPreview);
  const actions = reviewActions(changeset.data.state, changeset.data.review);
  // access.mine hides what would be refused (a convenience: the core decides every call).
  const mayApprove = access.data === undefined || (access.data.approve && mayRun(access.data, "changesets.approve"));
  const canApprove = actions.canApprove && mayApprove;
  const canReject = actions.canReject && mayRun(access.data, "changesets.reject");
  const offers = changesetOffers(changeset.data.state, (op) => mayRun(access.data, op), changeset.data.mayRename);
  const changedSince = decision.changedSince;
  const busy = approve.isPending || reject.isPending || diff.isFetching || !view.complete;
  const publishedEntries = comparison.data?.entries ?? [];
  return (
    <article className="review" aria-busy={busy}>
      <header className="page-header review-header">
        <div className="page-header-text">
          <div className="review-badges">
            <StateBadge state={changeset.data.state} testId="state" />
            {changeset.data.kind !== "named" ? <span className="chip">{kindLabel(changeset.data.kind)}</span> : null}
            <ChangesetSites sites={changeset.data.sites} />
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
        {previews && (published ? publishedEntries.length > 0 : view.entries.length > 0) ? (
          previewable ? (
            <div className="page-actions">
              {compares ? (
                <Link to="/changesets/$id/compare" params={{ id }} search={{}} className="button button-secondary" data-testid="changeset-compare">
                  <Icon name="swap" />
                  {t("compare.open")}
                </Link>
              ) : null}
              {published ? null : (
                <Button icon="fullScreen" onPress={() => preview.mutate()} isDisabled={preview.isPending} data-testid="changeset-preview">
                  {preview.isPending ? t("review.preview.opening") : t("review.preview.open")}
                </Button>
              )}
            </div>
          ) : (
            <p className="page-actions review-no-preview muted" data-testid="changeset-no-preview">
              {t("review.preview.unavailable", { sites: i18n.list(touched.map((site) => siteLabelOf(sites, site, i18n.lang))) })}
            </p>
          )
        ) : null}
      </header>

      {done ? (
        <Notice tone="success" role="status">
          <p>{done}</p>
        </Notice>
      ) : null}
      {problem ? <ProblemNotice problem={problem} changeset={id} /> : null}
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
            <Button onPress={decision.confirmReviewed}>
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
                  decision.approveReviewed();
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
                  reject.mutate(undefined, { onSuccess: () => setRejecting(false) });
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
          {published ? null : <Validation result={validation.data} error={validation.error} pending={validation.isPending} changeset={id} />}
        </div>

        <div className="review-main">
          <PictureBudgetProvider>
            {published ? (
              <section className="changes" aria-labelledby="changes">
                <div className="section-head-row">
                  <h2 id="changes" className="section-title">
                    {t("compare.published.list")}
                  </h2>
                  {comparison.data?.complete && comparison.data.total > 0 ? (
                    <p className="section-count" data-testid="diff-count">
                      {t("review.count", { count: comparison.data.total })}
                    </p>
                  ) : null}
                </div>
                <PicturesNote />
                {comparison.error ? (
                  <ProblemNotice error={comparison.error} />
                ) : !comparison.data?.complete ? (
                  <Loading label={t("compare.published.listLoading")} />
                ) : publishedEntries.length === 0 ? (
                  <p className="section-text">{t("compare.published.listEmpty")}</p>
                ) : (
                  <ul className="published-entries" aria-labelledby="changes" data-testid="published-entries">
                    {publishedEntries.map((entry) => (
                      <PublishedEntry key={entry.entry} entry={entry} changeset={id} model={model} compare={compares} ticks={ticks} onTick={setTick} />
                    ))}
                  </ul>
                )}
              </section>
            ) : (
              <ChangesetEntries
                view={changeset.data}
                diff={view}
                model={model}
                titles={titles}
                compare={compares}
                shownOn={shownOn}
                ticks={ticks}
                onTick={setTick}
                canAdd={offers.addEntry}
                canRemove={offers.removeEntry}
              />
            )}
          </PictureBudgetProvider>
          {view.review ? <History review={view.review} /> : null}
        </div>
      </div>
    </article>
  );
}

function Validation({ result, error, pending, changeset }: { result: AuthoringResult<"changesets.validate"> | undefined; error: Error | null; pending: boolean; changeset: string }) {
  const i18n = useI18n();
  const { t } = i18n;
  const listed = result?.problems ?? [];
  const total = result?.problemCount ?? listed.length;
  const groups = new Map<string | null, typeof listed>();
  for (const item of listed) {
    const entry = item.entry ?? null;
    const group = groups.get(entry);
    if (group) group.push(item);
    else groups.set(entry, [item]);
  }
  const words = explainProblem(result?.problem?.reason, result?.problem?.extensions, i18n) ?? { title: result?.problem?.title ?? "", message: result?.problem?.detail, hint: result?.problem?.hint };
  const loop = cyclePages(result?.problem?.reason, result?.problem?.extensions);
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
      ) : groups.size > 0 ? (
        <Notice tone="warning" role="alert" title={t("review.problemsTitle")}>
          <ul className="problem-list validation-problems" data-testid="validation-problems">
            {[...groups].map(([entry, items]) => (
              <li key={entry ?? "other"} className="validation-problem-group" data-entry={entry ?? undefined}>
                {entry ? (
                  <Link to="/entries/$id" params={{ id: entry }} search={{ changeset }} className="text-link validation-problem-entry">
                    {entry}
                  </Link>
                ) : (
                  <span className="validation-problem-entry">{t("review.problemsNoEntry")}</span>
                )}
                <ul className="problem-list">
                  {items.map((item, i) => {
                    const problem = item.problem;
                    const explained = explainProblem(problem.reason, problem.extensions, i18n) ?? { title: problem.title, message: problem.detail, hint: problem.hint };
                    const pages = cyclePages(problem.reason, problem.extensions);
                    return (
                      <li key={i} className="problem-entry">
                        <span className="problem-summary">
                          <strong>{explained.title}</strong>
                          {explained.message ? <span> {explained.message}</span> : null}
                        </span>
                        <CyclePages pages={pages} changeset={changeset} />
                        {pages.length === 0 && problem.errors && problem.errors.length > 0 ? (
                          <ul className="problem-list">
                            {problem.errors.map((e, j) => (
                              <li key={j} className="problem-entry">
                                <span className="problem-summary">
                                  <code>{e.pointer}</code> {errorText(e, i18n)}
                                </span>
                                {errorHint(e) ? <p className="notice-hint">{errorHint(e)}</p> : null}
                              </li>
                            ))}
                          </ul>
                        ) : null}
                        {explained.hint ? <p className="notice-hint">{explained.hint}</p> : null}
                      </li>
                    );
                  })}
                </ul>
              </li>
            ))}
          </ul>
          {total > listed.length ? <p className="muted">{t("review.problemsMore", { count: total, shown: listed.length })}</p> : null}
        </Notice>
      ) : result?.problem ? (
        <Notice tone="warning" role="alert" title={words.title}>
          {words.message ? <p>{words.message}</p> : null}
          <CyclePages pages={loop} changeset={changeset} />
          {loop.length === 0 && result.problem.errors && result.problem.errors.length > 0 ? (
            <ul className="problem-list">
              {result.problem.errors.map((e, i) => (
                <li key={i} className="problem-entry">
                  <span className="problem-summary">
                    <code>{e.pointer}</code> {errorText(e, i18n)}
                  </span>
                  {errorHint(e) ? <p className="notice-hint">{errorHint(e)}</p> : null}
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

/** What a published changeset did to an entry, in words (changesets.compare's kind). */
const PUBLISHED_KINDS = {
  changed: "compare.kind.changed",
  created: "compare.kind.created",
  deleted: "compare.kind.deleted",
  unpublished: "compare.kind.unpublished",
  moved: "compare.kind.moved",
} as const;

/**
 * An entry a published changeset published (M24-B2), as changesets.compare names it: its title (a link to it), its type,
 * what the changeset did to it, whether it was published again since, and Compare on its pages. Its field changes are the
 * compare route's (entries.diff between the versions).
 */
function PublishedEntry({ entry, changeset, model, compare, ticks, onTick }: { entry: ComparedEntry; changeset: string; model: FormModel; compare: boolean; ticks: Ticks; onTick: (entry: string, fingerprint: string, ticked: boolean) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const title = entry.title ?? t("entry.untitled");
  const kind = entry.kind in PUBLISHED_KINDS ? PUBLISHED_KINDS[entry.kind as keyof typeof PUBLISHED_KINDS] : PUBLISHED_KINDS.changed;
  const page = entry.pages.find((p) => p.path !== null) ?? entry.pages[0];
  const fingerprint = publishedFingerprint(entry);
  const ticked = isReviewed(ticks, entry.entry, fingerprint);
  const [unfolded, setUnfolded] = useState(false);
  const bodyId = useId();
  const folded = ticked && !unfolded;
  return (
    <li className="published-entry" data-testid="published-entry">
      <div className="published-entry-head">
        {entry.kind === "deleted" ? (
          <span className="published-entry-title">{title}</span>
        ) : (
          <Link to="/entries/$id" params={{ id: entry.entry }} search={{}} className="published-entry-title">
            {title}
          </Link>
        )}
        <span className="chip">{typeLabel(model, entry.type)}</span>
        <Badge tone={entry.kind === "created" ? "success" : isTakenDown(entry) ? "danger" : "neutral"}>{t(kind)}</Badge>
        {entry.changedAgain ? <Badge tone="warning">{t("compare.badge.again")}</Badge> : null}
        {compare ? (
          <Link to="/changesets/$id/compare" params={{ id: changeset }} search={{ entry: entry.entry }} className="entry-compare" aria-label={t("compare.entry", { title })} data-testid="entry-compare">
            <Icon name="swap" />
            {t("compare.short")}
          </Link>
        ) : null}
        <span className="entry-tick">
          <CheckboxField
            isSelected={ticked}
            onChange={(next) => {
              onTick(entry.entry, fingerprint, next);
              setUnfolded(false);
            }}
          >
            <span aria-hidden="true">{t("compare.looked")}</span>
            <span className="visually-hidden">{t("compare.lookedEntry", { title })}</span>
          </CheckboxField>
        </span>
        {ticked ? (
          <Button size="sm" variant="quiet" className="cs-entry-fold" aria-expanded={unfolded} {...(unfolded ? { "aria-controls": bodyId } : {})} onPress={() => setUnfolded((v) => !v)} data-testid="entry-fold">
            {unfolded ? t("csEntries.hideChanges") : t("csEntries.showChanges")}
          </Button>
        ) : null}
      </div>
      {/* The note that it changed again since stays visible when the card folds. */}
      {entry.changedAgain ? (
        <p className="published-entry-note muted">{t("compare.note.againShort", { who: actorName(entry.changedAgain.by, i18n), when: i18n.dateTime(entry.changedAgain.at) })}</p>
      ) : null}
      {folded ? null : (
        <div id={bodyId} className="cs-entry-body">
          {page ? (
            <p className="published-entry-path muted">
              {page.path ?? page.previousPath}
              {page.path !== null && page.previousPath ? ` ← ${page.previousPath}` : null}
            </p>
          ) : null}
          {compare ? <PagePictures changeset={changeset} entry={entry.entry} title={title} published place={publishedPlace(entry)} shownOn={entry.shownOn ?? null} /> : null}
        </div>
      )}
    </li>
  );
}

/** Whether a changeset in this state is compared on its pages as an open one (M24-A): open until it is published or abandoned. */
export function comparable(state: string | null | undefined): boolean {
  return state === "open" || state === "in_review" || state === "approved" || state === "scheduled" || state === "failed";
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
