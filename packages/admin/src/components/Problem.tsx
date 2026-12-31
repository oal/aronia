import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { describeProblem, type ProblemView } from "../api.js";
import { mayRun, useAccess, useApp } from "../app.js";
import { CyclePages } from "./CyclePages.js";
import { useI18n } from "../i18n/i18n.js";
import { Notice } from "./ui.js";

/**
 * A problem as the page shows it: a title, the detail, the pages it names (linked in `changeset`, the layer the person works
 * in), and what to do (the problem's hint), announced to screen readers; not so where the page `says` it itself.
 */
export function ProblemNotice({ error, problem, changeset, says = false, children }: { error?: unknown; problem?: ProblemView; changeset?: string | null; says?: boolean; children?: ReactNode }) {
  const i18n = useI18n();
  const view = problem ?? describeProblem(error, i18n);
  return (
    <Notice tone={view.code === "refused" || view.code === "conflict" ? "warning" : "danger"} role={says ? undefined : "alert"} reason={view.reason ?? undefined} title={view.title}>
      <p>{view.message}</p>
      <CyclePages pages={view.pages} changeset={changeset} />
      {view.request ? <RequestLink id={view.request.id} /> : null}
      {view.hint ? <p className="notice-hint">{view.hint}</p> : null}
      {view.reason === "schemaPending" ? <WaitingPlan /> : null}
      {children}
    </Notice>
  );
}

/** The way to the scheduled request that a change would break. */
export function RequestLink({ id }: { id: string }) {
  const { t } = useI18n();
  return (
    <p>
      <Link to="/changesets/$id" params={{ id }} search={{}} className="text-link" data-testid="broken-request">
        {t("reason.breaksScheduled.open")}
      </Link>
    </p>
  );
}

/** The way to the schema plan that waits, for whoever may read it. */
function WaitingPlan() {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const plan = useQuery({ queryKey: ["schema", "plan"], enabled: access.data !== undefined && mayRun(access.data, "schema.plan"), queryFn: () => api.call("schema.plan"), retry: false });
  if (!plan.data?.planHash || plan.data.upToDate) return null;
  return (
    <p>
      <Link to="/schema/plans/$hash" params={{ hash: plan.data.planHash }} className="text-link" data-testid="waiting-plan">
        {t("reason.schemaPending.plan")}
      </Link>
    </p>
  );
}

/** A quiet "loading" line, announced politely. */
export function Loading({ label }: { label: string }) {
  return (
    <p className="loading" role="status">
      <span className="spinner" aria-hidden="true" />
      {label}
    </p>
  );
}
