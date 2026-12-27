import type { ReactNode } from "react";
import { describeProblem, type ProblemView } from "../api.js";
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
      {view.hint ? <p className="notice-hint">{view.hint}</p> : null}
      {children}
    </Notice>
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
