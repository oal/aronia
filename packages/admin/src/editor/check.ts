// Check for problems: what would stop the entry from publishing (its publish dry run, or its changeset's validation), each
// problem placed at its field of the open form. The core finds them; this only places and words them.
import { useState } from "react";
import { isAroniaError, type ProblemError } from "@aronia-cms/client";
import { cyclePages, errorText, explainProblem, type CyclePage } from "../api.js";
import { useApp } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import type { FormModel, TypeDef } from "../model/form.js";
import { notLiveIn, type NotLive } from "../model/notLive.js";
import { pointerToPath } from "../model/problems.js";
import type { EditorSession, EditorTarget } from "./session.js";

/** A problem about the entry as a whole, when its validation problem names no field. */
export interface EntryProblem {
  /** The problem's reason when it has one, else its code; never a field error code. */
  code: string;
  title: string;
  message: string;
  hint: string | null;
  /** The pages of a loop this page is in (`treeCycle`). */
  pages?: readonly CyclePage[];
}

/** The part of a found problem that locates it in the form. */
interface FoundProblemBase {
  /** The form path in this locale, or null when the problem names no field here. */
  path: string | null;
  /** The top field (for a problem in another locale). */
  field: string | null;
  locale: string | null;
}

/** Problems a check found, for this entry: a field error, or a problem about the entry as a whole. */
export type FoundProblem =
  | (FoundProblemBase & { error: ProblemError; notice?: undefined })
  | (FoundProblemBase & { error?: undefined; notice: EntryProblem });

export type Check =
  | { state: "idle" }
  | { state: "running" }
  | { state: "done"; problems: FoundProblem[]; /** References of this entry that would lead nowhere: nothing stops it, but readers get nothing there. */ notLive?: readonly NotLive[]; other: unknown; elsewhere?: { changeset: string; count: number } | null };

export function useEntryCheck({ session, target, model, type, announce }: { session: EditorSession; target: EditorTarget; model: FormModel; type: TypeDef; announce: (message: string) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const [check, setCheck] = useState<Check>({ state: "idle" });
  /** The draft's revision the last check looked at: what is written after it isn't in its answer. */
  const [checkedAt, setCheckedAt] = useState<number | null>(null);
  const runCheck = async () => {
    setCheck({ state: "running" });
    await session.flush();
    setCheckedAt(session.sys.revision);
    try {
      let errors: ProblemError[] = [];
      const notices: EntryProblem[] = [];
      let other: unknown = null;
      let warnings: unknown = null;
      let elsewhere: { changeset: string; count: number } | null = null;
      if (target.changeset) {
        const result = await api.call("changesets.validate", { changeset: target.changeset });
        warnings = result.warnings;
        const all = result.problems ?? [];
        const items = all.length > 0 ? all : result.problem ? [{ entry: null, problem: result.problem }] : [];
        for (const item of items) {
          const listed = (item.problem.errors ?? []) as ProblemError[];
          if (item.entry === target.entry) {
            const pages = cyclePages(item.problem.reason, item.problem.extensions);
            const explained = explainProblem(item.problem.reason, item.problem.extensions, i18n);
            if (listed.length > 0 && pages.length === 0) {
              errors.push(...listed);
            } else {
              // A problem about the entry as a whole: keep the problem's own reason/code, never a made-up field error.
              const code = item.problem.reason ?? (typeof item.problem.code === "string" ? item.problem.code : "problem");
              notices.push({
                code,
                title: explained?.title ?? item.problem.title,
                message: explained?.message ?? item.problem.detail ?? item.problem.title,
                hint: explained?.hint ?? item.problem.hint ?? null,
                pages,
              });
            }
          } else if (item.entry === null) {
            errors.push(...listed.filter((e) => e.entry === target.entry));
          }
        }
        if (!result.valid && errors.length === 0 && notices.length === 0) {
          const count = result.problemCount ?? 0;
          elsewhere = { changeset: target.changeset, count: count > 0 ? count : items.length };
        }
      } else {
        try {
          // As the dialog asks: then a refusal for an approval has the entry's own problems and warnings too.
          warnings = (await api.call("entries.publish", { entry: target.entry, with: [] }, { dryRun: true })).warnings;
        } catch (error) {
          if (isAroniaError(error)) {
            errors = error.fieldErrors.filter((e) => e.code !== "approvalRequired");
            warnings = error.extensions["warnings"];
          }
          if (errors.length === 0) other = error;
        }
      }
      const mine = errors.filter((e) => e.entry === undefined || e.entry === target.entry);
      const problems: FoundProblem[] = [
        ...mine.map((error): FoundProblem => {
          const locale = error.locale ?? null;
          const here = locale === null || locale === target.locale;
          const path = here ? pointerToPath(model, type.fields, session.values, error.pointer) : null;
          const field = error.pointer.startsWith("/fields/") ? (error.pointer.split("/")[2] ?? null) : null;
          return { error, path, field, locale };
        }),
        ...notices.map((notice): FoundProblem => ({ notice, path: null, field: null, locale: null })),
      ];
      const notLive = notLiveIn(warnings).items.filter((item) => item.entry === target.entry);
      setCheck({ state: "done", problems, notLive, other, elsewhere });
      announce(problems.length === 0 && !other && notLive.length > 0 ? t("notLive.title") : problems.length === 0 && !other && !elsewhere ? t("problems.none") : problems.length === 0 && elsewhere ? t("problems.elsewhere") : t("problems.found", { count: problems.length }));
    } catch (error) {
      setCheck({ state: "done", problems: [], other: error });
    }
  };
  const problems = check.state === "done" ? check.problems : [];
  return { check, runCheck, problems, current: checkedAt === session.sys.revision };
}
