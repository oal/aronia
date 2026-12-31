// What a refused publish (or its dry run, or a review request) says, placed (docs/spec/13-admin.md#publishing): the
// problem in the page's words, then each of its errors with the entry and field it is about (linked to the field in
// the form, in its locale and layer), and for a required reference that isn't live, the entry that must publish first.
// The errors are the core's; nothing here decides what is allowed.
import { useQueries, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useMemo, useState } from "react";
import { isAroniaError, type ProblemError, type ProblemFix } from "@aronia-cms/client";
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { aboutFields, cyclePages, describeProblem, errorHint, errorText } from "../../api.js";
import { useApp } from "../../app.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { ProblemNotice } from "../../components/Problem.js";
import { Button } from "../../components/ui.js";
import { captureDryRun, confirmed } from "../../confirmation.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { useI18n } from "../../i18n/i18n.js";
import { humanizeKey } from "../../model/diff.js";
import { fieldLabel, readForm, type FormModel } from "../../model/form.js";
import { mayPass } from "../../editor/publish/sharedMove.js";
import type { FieldName } from "../../model/problems.js";

/** Titles and types of entries by id, as a layer has them (read once each). One never published and not in the changeset has a title only in the shared draft. */
export function useEntryTitles(ids: readonly string[], changeset: string | null): Map<string, EntryTitle> {
  const reads = useEntryReads(ids, changeset);
  return new Map([...reads].flatMap(([entry, read]): [string, EntryTitle][] => (read === null ? [] : [[entry, read]])));
}

export interface EntryTitle {
  title: string | null;
  type: string;
}

/** The same, with null for an entry the person can't read. One that isn't read yet, or got no answer, is left out. */
export function useEntryReads(ids: readonly string[], changeset: string | null): Map<string, EntryTitle | null> {
  const { api } = useApp();
  const sorted = useMemo(() => [...new Set(ids)].sort(), [ids]);
  const reads = useQueries({
    queries: sorted.map((entry) => ({
      queryKey: ["entry-title", entry, changeset],
      queryFn: async () => {
        try {
          const read = await api.call("entries.get", { entry, ...(changeset ? { changeset } : {}) });
          const title = read.sys.title ?? (changeset ? (await api.call("entries.get", { entry })).sys.title : null);
          return { title, type: read.type };
        } catch (error) {
          if (mayPass(error)) throw error;
          return null;
        }
      },
      retry: false,
      staleTime: 60_000,
    })),
  });
  return new Map(
    sorted.flatMap((entry, i): [string, EntryTitle | null][] => {
      const data = reads[i]?.data;
      return data === undefined ? [] : [[entry, data]];
    }),
  );
}

/** The model's form, for field labels (the schema is read once and cached). */
export function useFormModel(): FormModel {
  const i18n = useI18n();
  const { api } = useApp();
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  return useMemo(() => readForm(schema.data?.manifest, i18n.lang), [schema.data, i18n.lang]);
}

/** The top field a problem's pointer is in (`/fields/heading/…`) by its label, with the field it names (`own`), else null. */
export function fieldOf(model: FormModel, type: string | undefined, pointer: string, t: ReturnType<typeof useI18n>["t"]): (FieldName & { own: FieldName }) | null {
  if (!pointer.startsWith("/fields/")) return null;
  const key = pointer.split("/")[2];
  if (!key) return null;
  const def = type ? model.types.get(type)?.fields.find((f) => f.key === key) : undefined;
  const label = def && type ? fieldLabel(model, { type }, def, builtInLabel(t)) : humanizeKey(key);
  // Inside a list or a component: which type an item has isn't known here, so its field is its key made readable.
  const inner = pointer.split("/").at(-1)!;
  return { key, label, own: pointer.split("/").length === 3 || /^\d+$/.test(inner) ? { key, label } : { key: inner, label: humanizeKey(inner) } };
}

export function PublishProblems({ error, changeset, entry, onFixDone }: { error: unknown; changeset: string | null; entry?: string | undefined; onFixDone?: () => void }) {
  // The notice lists a loop's pages itself; its one error says no more.
  const errors: readonly ProblemError[] = isAroniaError(error) && cyclePages(error.reason, error.extensions).length === 0 ? error.fieldErrors : [];
  const i18n = useI18n();
  // The fields listed say what the core's own sentence says with their keys.
  const problem = isAroniaError(error) && errors.length > 0 && aboutFields(error.reason) ? { ...describeProblem(error, i18n), message: i18n.t("problem.fields.text"), hint: null } : undefined;
  return (
    <ProblemNotice {...(problem ? { problem } : { error })} changeset={changeset}>
      <ProblemList errors={errors} changeset={changeset} entry={entry} />
      {isAroniaError(error) ? <ProblemFixButton fix={error.fix} changeset={changeset} onDone={onFixDone} /> : null}
    </ProblemNotice>
  );
}

/**
 * The next step the core itself gave for a problem (a problem's `fix`), when it is taking a language out of a
 * changeset. The input is the core's, unchanged; the dry run before it is the operation's own.
 */
export function ProblemFixButton({ fix, changeset, onDone, inChangeset = false }: { fix: ProblemFix | null | undefined; changeset?: string | null; onDone?: (() => void) | undefined; inChangeset?: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const parts = fix && fix.operation === "changesets.removeEntry" && Array.isArray(fix.input["parts"]) ? fix.input["parts"].filter((part): part is string => typeof part === "string") : [];
  if (!fix || fix.operation !== "changesets.removeEntry" || parts.length === 0) return null;
  const names = parts.map((part) => (part === "invariant" ? t("review.part.invariant") : i18n.languageName(part)));
  const label = inChangeset
    ? names.length === 1
      ? t("changeset.fix.takeOutOneChangeset", { language: names[0]! })
      : t("changeset.fix.takeOutManyChangeset", { languages: i18n.list(names) })
    : names.length === 1
      ? t("changeset.fix.takeOutOne", { language: names[0]! })
      : t("changeset.fix.takeOutMany", { languages: i18n.list(names) });
  const takeOut = async () => {
    setBusy(true);
    setError(null);
    try {
      const input = fix.input as unknown as AuthoringInput<"changesets.removeEntry">;
      const { token } = await captureDryRun((options) => api.call("changesets.removeEntry", input, options));
      await api.call("changesets.removeEntry", input, confirmed(token));
      const id = changeset ?? (typeof fix.input["changeset"] === "string" ? fix.input["changeset"] : null);
      await refreshAfterChange(client, id);
      onDone?.();
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
    }
  };
  return (
    <div className="problem-fix" data-testid="problem-fix">
      <Button size="sm" onPress={() => void takeOut()} isDisabled={busy} data-testid="problem-fix-button">
        {busy ? t("changeset.fix.working") : label}
      </Button>
      {error ? <ProblemNotice error={error} /> : null}
    </div>
  );
}

/** A problem's errors, each with the entry and field it is about; `inRow` where the entry is named beside them already. */
export function ProblemList({ errors, changeset, entry, inRow = false }: { errors: readonly ProblemError[]; changeset: string | null; entry?: string | undefined; inRow?: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const model = useFormModel();
  const ids = useMemo(() => errors.flatMap((e) => [e.entry ?? entry, e.target].filter((id): id is string => typeof id === "string")), [errors, entry]);
  const titles = useEntryTitles(ids, changeset);
  const untitled = t("entry.untitled");
  if (errors.length === 0) return null;
  return (
    <ul className="problem-list publish-problems" data-testid="publish-problems">
      {errors.map((e, i) => {
        const about = e.entry ?? entry ?? null;
        const known = about ? titles.get(about) : undefined;
        const field = fieldOf(model, known?.type, e.pointer, t);
        const target = e.target ? titles.get(e.target) : undefined;
        return (
          <li key={i} className="problem-entry" data-code={e.code}>
            <div className="problem-summary">
              {about ? (
                <Link
                  to="/entries/$id"
                  params={{ id: about }}
                  search={{ ...(e.locale ? { locale: e.locale } : {}), ...(changeset ? { changeset } : {}), ...(field ? { field: field.key } : {}) }}
                  className="text-link"
                >
                  {inRow && field ? field.label : `${known?.title ?? untitled}${field ? ` · ${field.label}` : ""}`}
                </Link>
              ) : null}
              {e.locale ? <span className="chip">{i18n.languageName(e.locale)}</span> : null}
              {e.code === "requiredRefNotLive" && e.target ? (
                <span>
                  {i18n.rich("publish.mustPublishFirst", {
                    entry: (
                      <Link to="/entries/$id" params={{ id: e.target }} search={changeset ? { changeset } : {}} className="text-link">
                        {target?.title ?? untitled}
                      </Link>
                    ),
                  })}
                </span>
              ) : (
                <span>{errorText(e, i18n, field?.own ?? null)}</span>
              )}
            </div>
            {errorHint(e) ? <p className="notice-hint">{errorHint(e)}</p> : null}
          </li>
        );
      })}
    </ul>
  );
}
