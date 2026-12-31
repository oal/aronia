// What stops a changeset from publishing, by the names of its entries: the fields in conflict and what changesets.validate
// found. Holds no rule: both are the core's.
import { Link } from "@tanstack/react-router";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { aboutFields, brokenRequest, cyclePages, errorHint, errorsToShow, errorText, explainProblem } from "../../api.js";
import { CyclePages } from "../../components/CyclePages.js";
import { Icon } from "../../components/icons.js";
import { NotLiveNotice, WithoutTextNotice } from "../../components/NotLiveList.js";
import { Loading, ProblemNotice, RequestLink } from "../../components/Problem.js";
import { Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { isObject } from "../../model/diff.js";
import { notLiveIn, withoutTextIn } from "../../model/notLive.js";
import type { FormModel } from "../../model/form.js";
import { fieldOf, ProblemFixButton, useEntryTitles, useFormModel } from "../changeset/PublishProblems.js";
import type { HeldEntry, ReviewRow } from "./entries.js";

type Validation = AuthoringResult<"changesets.validate">;
type Problem = NonNullable<Validation["problem"]>;

/** Where the bar's "See what stops it" goes. */
export const PROBLEMS_ID = "review-problems";

/** Whether the core found something that stops it, or a field has a conflict. */
export function isStopped(conflicts: number, validation: Validation | undefined): boolean {
  return conflicts > 0 || (validation !== undefined && !validation.valid);
}

/** Where a part's first conflict is decided: its field, in Edit, over the entry's page where the page shows it. */
export function conflictSearch(changeset: string, part: HeldEntry["parts"][number]): { changeset: string; locale?: string; mode: "edit"; field?: string } {
  const first = part.conflicts.find(isObject);
  const field = first?.["field"];
  return { changeset, ...(part.locale ? { locale: part.locale } : {}), mode: "edit", ...(typeof field === "string" ? { field } : {}) };
}

export function ReviewProblems({ changeset, rows, conflicts, result, error, pending }: { changeset: string; rows: readonly ReviewRow[]; conflicts: number; result: Validation | undefined; error: Error | null; pending: boolean }) {
  const { t } = useI18n();
  const nameOf = (id: string) => rows.find((r) => r.id === id)?.name ?? id;
  const isUnreadable = (id: string) => rows.some((r) => r.id === id && r.unreadable);
  const typeOf = (id: string | null) => rows.find((r) => r.id === id)?.type;
  const inConflict = rows.flatMap((row) => {
    const parts = (row.held?.parts ?? []).filter((p) => p.conflicts.length > 0);
    return parts.length > 0 ? [{ row, count: parts.reduce((n, p) => n + p.conflicts.length, 0), search: conflictSearch(changeset, parts[0]!) }] : [];
  });
  const listed = result?.problems ?? [];
  const total = result?.problemCount ?? listed.length;
  const groups = new Map<string | null, typeof listed>();
  for (const item of listed) {
    const entry = item.entry ?? null;
    groups.set(entry, [...(groups.get(entry) ?? []), item]);
  }
  const problem = groups.size === 0 && result !== undefined && !result.valid ? (result.problem ?? null) : null;
  const notLive = notLiveIn(result?.warnings);
  const withoutText = withoutTextIn(result?.warnings);
  const model = useFormModel();
  const titles = useEntryTitles([...notLive.items, ...withoutText.items].flatMap((item) => [item.entry, item.target]).filter((id) => !isUnreadable(id)), changeset);
  const named = (entry: string) => (isUnreadable(entry) ? { title: nameOf(entry), type: typeOf(entry) ?? null } : { title: titles.get(entry)?.title ?? t("entry.untitled"), type: titles.get(entry)?.type ?? null });
  return (
    <section className="review-problems" id={PROBLEMS_ID} tabIndex={-1} aria-label={t("review.validation")}>
      {conflicts > 0 ? (
        <Notice tone="warning" role="alert" testId="changeset-conflicts" title={t("csEntries.conflictsTitle", { count: conflicts })}>
          <p>{t("csEntries.conflictsText")}</p>
          <ul className="problem-list">
            {inConflict.map(({ row, count, search }) => (
              <li key={row.id}>
                {row.unreadable ? (
                  row.name
                ) : (
                  <Link to="/entries/$id" params={{ id: row.id }} search={search} className="text-link" data-testid="problem-conflict">
                    {row.name}
                  </Link>
                )}
                {count > 1 ? ` (${count})` : null}
              </li>
            ))}
          </ul>
        </Notice>
      ) : null}
      {pending ? (
        <Loading label={t("review.validating")} />
      ) : error ? (
        <ProblemNotice error={error} />
      ) : result?.valid ? (
        conflicts > 0 || notLive.items.length > 0 ? null : (
          <p className="review-valid">
            <Icon name="check" />
            {t("review.valid")}
          </p>
        )
      ) : groups.size > 0 ? (
        <Notice tone="warning" role="alert" title={t("review.problemsTitle")}>
          <ul className="problem-list validation-problems" data-testid="validation-problems">
            {[...groups].map(([entry, items]) => (
              <li key={entry ?? "other"} data-entry={entry ?? undefined}>
                {entry && isUnreadable(entry) ? (
                  nameOf(entry)
                ) : entry ? (
                  <Link to="/entries/$id" params={{ id: entry }} search={{ changeset }} className="text-link">
                    {nameOf(entry)}
                  </Link>
                ) : (
                  t("review.problemsNoEntry")
                )}
                <ul className="problem-list">
                  {items.map((item, i) => (
                    <li key={i}>
                      <ProblemText problem={item.problem} changeset={changeset} model={model} type={typeOf(entry)} />
                    </li>
                  ))}
                </ul>
              </li>
            ))}
          </ul>
          {total > listed.length ? <p className="muted">{t("review.problemsMore", { count: total, shown: listed.length })}</p> : null}
        </Notice>
      ) : problem ? (
        <Notice tone="warning" role="alert" title={t("review.problemsTitle")}>
          <ProblemText problem={problem} changeset={changeset} model={model} type={undefined} />
        </Notice>
      ) : null}
      <NotLiveNotice items={notLive.items} more={notLive.more} named={named} model={model} changeset={changeset}>
        <p className="notice-hint">{t("notLive.addToChangeset")}</p>
      </NotLiveNotice>
      <WithoutTextNotice items={withoutText.items} more={withoutText.more} named={named} model={model} changeset={changeset} />
    </section>
  );
}

function ProblemText({ problem, changeset, model, type }: { problem: Problem; changeset: string; model: FormModel; type: string | undefined }) {
  const i18n = useI18n();
  const said = explainProblem(problem.reason, problem.extensions, i18n) ?? { title: problem.title, message: problem.detail, hint: problem.hint };
  const pages = cyclePages(problem.reason, problem.extensions);
  const errors = errorsToShow(problem.reason, problem.errors ?? []);
  const broken = brokenRequest(problem.reason, problem.extensions);
  // The fields listed say it with their labels.
  const message = errors.length > 0 && aboutFields(problem.reason) ? i18n.t("problem.fields.text") : said.message;
  return (
    <>
      <strong>{said.title}</strong>
      {message ? <span> {message}</span> : null}
      <CyclePages pages={pages} changeset={changeset} />
      {broken ? <RequestLink id={broken.id} /> : null}
      {/* What is wrong in another request isn't about this entry: that request's page says it. */}
      {pages.length === 0 && broken === null && errors.length > 0 ? (
        <ul className="problem-list">
          {errors.map((e, i) => {
            const field = fieldOf(model, type, e.pointer, i18n.t);
            return (
              <li key={i} className="problem-entry">
                <span className="problem-summary">
                  {e.locale ? <span className="chip">{i18n.languageName(e.locale)}</span> : null} {field ? null : <code>{e.pointer}</code>} {errorText(e, i18n, field?.own ?? null)}
                </span>
                {errorHint(e) ? <p className="notice-hint">{errorHint(e)}</p> : null}
              </li>
            );
          })}
        </ul>
      ) : null}
      {said.hint && message === said.message ? <p className="notice-hint">{said.hint}</p> : null}
      <ProblemFixButton fix={problem.fix} changeset={changeset} />
    </>
  );
}
