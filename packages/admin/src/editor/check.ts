// Check for problems: what would stop the entry from publishing (its own validation, or its changeset's), each
// problem placed at its field of the open form. The core finds them; this only places and words them.
import { useEffect, useMemo, useRef, useState } from "react";
import type { JsonValue, ProblemError } from "@aronia-cms/client";
import { cyclePages, errorText, explainProblem, type CyclePage } from "../api.js";
import { useApp } from "../app.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { useI18n } from "../i18n/i18n.js";
import type { FormModel, TypeDef } from "../model/form.js";
import { notLiveIn, type NotLive } from "../model/notLive.js";
import { getAt, same } from "../model/patch.js";
import { pointerLabel, pointerToPath, type FieldName } from "../model/problems.js";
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
  | (FoundProblemBase & { error: ProblemError; notice?: undefined; /** The field's label, for the core's words with its key. */ label: FieldName | null; /** The saved value the core was asked about. */ was: JsonValue | undefined })
  | (FoundProblemBase & { error?: undefined; notice: EntryProblem });

export type Check =
  | { state: "idle" }
  | { state: "running" }
  | { state: "done"; problems: FoundProblem[]; /** References of this entry that would lead nowhere: nothing stops it, but readers get nothing there. */ notLive?: readonly NotLive[]; other: unknown; elsewhere?: { changeset: string; count: number } | null; /** A problem's value changed since: the core is being asked again, or that couldn't be done. */ recheck?: "running" | "failed" };

const NONE: FoundProblem[] = [];

export function useEntryCheck({ session, target, model, type, announce }: { session: EditorSession; target: EditorTarget; model: FormModel; type: TypeDef; announce: (message: string) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const [check, setCheck] = useState<Check>({ state: "idle" });
  /** The draft's revision the last check looked at: what is written after it isn't in its answer. */
  const [checkedAt, setCheckedAt] = useState<number | null>(null);
  /** The revision a check after a change got no answer for. */
  const [failedAt, setFailedAt] = useState<number | null>(null);
  const latest = useRef(0);
  /** `quietly`: the answer takes the last one's place when it comes, without a word. */
  const runCheck = async (quietly = false) => {
    const run = ++latest.current;
    const set = (next: Check) => {
      if (run === latest.current) setCheck(next);
    };
    if (!quietly) set({ state: "running" });
    await session.flush();
    if (run !== latest.current) return;
    const revision = session.sys.revision;
    // What the core has and answers about, whatever is typed before the answer comes.
    const sent = session.buffer.server;
    setCheckedAt(revision);
    setFailedAt(null);
    try {
      const errors: ProblemError[] = [];
      const notices: EntryProblem[] = [];
      let other: unknown = null;
      let elsewhere: { changeset: string; count: number } | null = null;
      // A read, both of them: what a writer who may not publish can ask too.
      const result = target.changeset
        ? await api.call("changesets.validate", { changeset: target.changeset })
        : await api.call("entries.validate", { entry: target.entry });
      const { warnings } = result;
      const all = result.problems ?? [];
      const items = all.length > 0 ? all : result.problem ? [{ entry: target.changeset ? null : target.entry, problem: result.problem }] : [];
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
        if (target.changeset) {
          const count = result.problemCount ?? 0;
          elsewhere = { changeset: target.changeset, count: count > 0 ? count : items.length };
        } else {
          other = new Error(result.problem?.detail ?? result.problem?.title ?? t("problem.generic"));
        }
      }
      const mine = errors.filter((e) => e.entry === undefined || e.entry === target.entry);
      const problems: FoundProblem[] = [
        ...mine.map((error): FoundProblem => {
          const locale = error.locale ?? null;
          const here = locale === null || locale === target.locale;
          const path = here ? pointerToPath(model, type.fields, sent, error.pointer) : null;
          const field = error.pointer.startsWith("/fields/") ? (error.pointer.split("/")[2] ?? null) : null;
          return { error, path, field, locale, label: pointerLabel(model, type, sent, error.pointer, builtInLabel(t)), was: path === null ? undefined : getAt(sent, path, session.buffer.shape) };
        }),
        ...notices.map((notice): FoundProblem => ({ notice, path: null, field: null, locale: null })),
      ];
      const notLive = notLiveIn(warnings).items.filter((item) => item.entry === target.entry);
      set({ state: "done", problems, notLive, other, elsewhere });
      if (!quietly && run === latest.current) announce(problems.length === 0 && !other && notLive.length > 0 ? t("notLive.title") : problems.length === 0 && !other && !elsewhere ? t("problems.none") : problems.length === 0 && elsewhere ? t("problems.elsewhere") : t("problems.found", { count: problems.length }));
    } catch (error) {
      if (!quietly) set({ state: "done", problems: [], other: error });
      else if (run === latest.current) setFailedAt(revision);
    }
  };
  // A problem is about the value the check saw. Once that is another, it is gone from the field at once, and after the save the
  // core is asked again: what still holds is back.
  const found = check.state === "done" ? check.problems : NONE;
  const [, setChanged] = useState(0);
  useEffect(() => {
    const paths = [...new Set(found.flatMap((p) => (p.path === null ? [] : [p.path])))];
    const stops = paths.map((path) => session.subscribeValue(path, () => setChanged((n) => n + 1)));
    return () => stops.forEach((stop) => stop());
  }, [found, session]);
  const holds = found.map((p) => p.error === undefined || p.path === null || same(p.was, getAt(session.values, p.path, session.buffer.shape)));
  const gone = holds.map((h) => (h ? "1" : "0")).join("");
  const revision = session.sys.revision;
  const changed = gone.includes("0");
  // What isn't saved can't be checked either: refused, in conflict or not sent.
  const recheck = !changed ? undefined : failedAt === revision || session.state === "unsaved" || session.state === "attention" ? ("failed" as const) : ("running" as const);
  const shown = useMemo((): Check => (check.state !== "done" || recheck === undefined ? check : { ...check, problems: check.problems.filter((_, i) => gone[i] === "1"), recheck }), [check, gone, recheck]);
  const again = changed && session.state === "saved" && !session.unsaved && checkedAt !== null && checkedAt < revision;
  const ask = useRef(runCheck);
  ask.current = runCheck;
  useEffect(() => {
    if (again) void ask.current(true);
  }, [again, revision]);
  return { check: shown, runCheck: () => runCheck(), problems: shown.state === "done" ? shown.problems : NONE, current: checkedAt === revision };
}
