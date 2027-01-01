// Reviewing a changeset (docs/spec/13-admin.md#changesets): the page at `/changesets/{id}`. It reads the changeset, every page
// of its changes, what stops it and, for a published one, the versions it published, again as they change; `Review` draws
// them on the stage, in the panel and in the bar. Holds no rule: the core decides every call.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useMemo, useRef } from "react";
import { isAroniaError } from "@aronia-cms/client";
import { useApp } from "../app.js";
import { useBreadcrumbs } from "../components/frame.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { NotFound } from "../components/Shell.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { useLivePoll } from "../live/poll.js";
import { readForm } from "../model/form.js";
import { changesetTitle } from "../model/review.js";
import { useChangesetDecision, useChangesetDiff } from "./changeset/decision.js";
import { useChangesetComparison } from "./compare/published.js";
import { compareHref, type CompareSearch } from "./compare/search.js";
import { useAutoNavigate } from "../navigation.js";
import { Review } from "./review/Review.js";

/** How often the page reads the changeset again. */
const REFRESH_MS = 30_000;

export { DIFF_PAGE_SIZE, saveIntent, takeIntent, type ApproveIntent } from "./changeset/decision.js";

export function ChangesetReview({ id, search }: { id: string; search: CompareSearch }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const navigate = useNavigate();
  const autoNavigate = useAutoNavigate();
  const searchRef = useRef(search);
  searchRef.current = search;
  const replace = useCallback((next: CompareSearch) => void navigate({ to: "/changesets/$id", params: { id }, search: next, replace: true }), [navigate, id]);

  const refetchInterval = useLivePoll(REFRESH_MS);
  // Read again every 30 seconds (seldom while the live stream says what changed) and when the tab comes back: someone may edit, approve, schedule or publish it meanwhile.
  const changeset = useQuery({
    queryKey: ["changeset", id, "get"],
    queryFn: () => api.call("changesets.get", { changeset: id }),
    staleTime: REFRESH_MS,
    refetchInterval,
    refetchIntervalInBackground: false,
    refetchOnWindowFocus: "always",
  });
  // Every page of the diff, one after another: a reviewer approves the whole changeset, so all of it is shown first.
  const { pages, loaded, complete } = useChangesetDiff(id);
  const { resume, ...stay } = search;
  const decision = useChangesetDecision({
    id,
    view: complete,
    fetching: pages.isFetching,
    resume: resume ?? null,
    onResumed: () => {
      const { resume: _done, ...rest } = searchRef.current;
      void autoNavigate({ to: "/changesets/$id", params: { id }, search: rest, replace: true });
    },
    back: compareHref(id, stay),
  });
  // The changeset's content changed (an edit, an entry added or removed, an agent's write): the diff and the validation are
  // read again for it, and the approval state comes with them. Only a change of the hash changesets.get reports counts (not
  // a difference from the diff's, which may be newer).
  const { outdateDone } = decision;
  const currentHash = changeset.data?.contentHash;
  const seenHash = useRef<string | undefined>(undefined);
  useEffect(() => {
    const before = seenHash.current;
    seenHash.current = currentHash;
    if (before === undefined || currentHash === undefined || before === currentHash) return;
    // What the last decision said ("Approved…") was about the content before.
    outdateDone(currentHash);
    if (loaded?.contentHash === currentHash) return;
    void client.invalidateQueries({ queryKey: ["changeset", id, "diff"] });
    void client.invalidateQueries({ queryKey: ["changeset", id, "validate"] });
  }, [currentHash, loaded?.contentHash, client, id, outdateDone]);
  // The other way: the changes are newer than the changeset beside them. What is ticked and approved comes from the changes
  // alone; its state, conflicts and what can be done with its entries follow. Asked once for each reading.
  const asked = useRef<string | null>(null);
  const readHash = pages.isFetching ? undefined : complete?.contentHash;
  useEffect(() => {
    if (readHash === undefined || currentHash === undefined || readHash === currentHash || asked.current === readHash) return;
    asked.current = readHash;
    void client.invalidateQueries({ queryKey: ["changeset", id, "get"] });
  }, [readHash, currentHash, client, id]);
  const state = changeset.data?.state;
  const published = state === "published";
  // Whether it would publish: nothing to say of one that has, or that never will.
  const validation = useQuery({ queryKey: ["changeset", id, "validate"], enabled: changeset.data !== undefined && !published && state !== "abandoned", queryFn: () => api.call("changesets.validate", { changeset: id }) });
  // A published changeset's entries: its diff is empty once its drafts are gone.
  const comparison = useChangesetComparison(id, published);
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => readForm(schema.data?.manifest, i18n.lang), [schema.data, i18n.lang]);

  const title = changeset.data ? changesetTitle(changeset.data, i18n) : t("nav.changesets");
  useDocumentTitle(title);
  useBreadcrumbs([{ label: t("nav.changesets"), to: "/changesets" }, { label: title }]);

  if (changeset.isError && isAroniaError(changeset.error, "not_found")) return <NotFound />;
  const error = (changeset.data === undefined ? changeset.error : null) ?? (loaded === undefined ? pages.error : null) ?? (published ? comparison.error : null);
  if (error) {
    return (
      <>
        <h1 className="visually-hidden">{title}</h1>
        <ProblemNotice error={error} />
      </>
    );
  }
  if (!changeset.data || !loaded || (published && !comparison.data?.complete)) return <Loading label={t("review.loading")} />;
  return (
    <Review
      view={changeset.data}
      published={published ? (comparison.data ?? null) : null}
      loaded={loaded}
      complete={complete !== undefined}
      fetching={pages.isFetching}
      error={pages.error}
      onRetry={() => void pages.refetch()}
      validation={{ result: validation.data, error: validation.error, pending: validation.isPending && validation.fetchStatus !== "idle" }}
      model={model}
      decision={decision}
      search={search}
      onSearch={replace}
    />
  );
}
