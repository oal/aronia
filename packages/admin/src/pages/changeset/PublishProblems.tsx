// What a refused publish (or its dry run, or a review request) says, placed (docs/spec/13-admin.md#publishing): the
// problem in the page's words, then each of its errors with the entry and field it is about (linked to the field in
// the form, in its locale and layer), and for a required reference that isn't live, the entry that must publish first.
// The errors are the core's; nothing here decides what is allowed.
import { useQueries, useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useMemo } from "react";
import { isAroniaError, type ProblemError } from "@aronia-cms/client";
import { cyclePages, errorText } from "../../api.js";
import { useApp } from "../../app.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { ProblemNotice } from "../../components/Problem.js";
import { useI18n } from "../../i18n/i18n.js";
import { fieldLabel, readForm, type FormModel } from "../../model/form.js";

/** Titles and types of entries by id, as a layer has them (read once each). One never published and not in the changeset has a title only in the shared draft. */
export function useEntryTitles(ids: readonly string[], changeset: string | null): Map<string, { title: string | null; type: string }> {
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
        } catch {
          return null;
        }
      },
      staleTime: 60_000,
    })),
  });
  return new Map(
    sorted.flatMap((entry, i): [string, { title: string | null; type: string }][] => {
      const data = reads[i]?.data;
      return data ? [[entry, data]] : [];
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

/** A field's label from a problem's pointer (`/fields/heading/…`), else null. */
function fieldOf(model: FormModel, type: string | undefined, pointer: string, t: ReturnType<typeof useI18n>["t"]): { key: string; label: string } | null {
  if (!pointer.startsWith("/fields/")) return null;
  const key = pointer.split("/")[2];
  if (!key) return null;
  const def = type ? model.types.get(type)?.fields.find((f) => f.key === key) : undefined;
  return { key, label: def && type ? fieldLabel(model, { type }, def, builtInLabel(t)) : key };
}

export function PublishProblems({ error, changeset, entry }: { error: unknown; changeset: string | null; entry?: string | undefined }) {
  // The notice lists a loop's pages itself; its one error says no more.
  const errors: readonly ProblemError[] = isAroniaError(error) && cyclePages(error.reason, error.extensions).length === 0 ? error.fieldErrors : [];
  return (
    <ProblemNotice error={error} changeset={changeset}>
      <ProblemList errors={errors} changeset={changeset} entry={entry} />
    </ProblemNotice>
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
          <li key={i} data-code={e.code}>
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
            {e.locale ? <span className="chip">{i18n.languageName(e.locale)}</span> : null}{" "}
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
              <span>{errorText(e, i18n)}</span>
            )}
          </li>
        );
      })}
    </ul>
  );
}
