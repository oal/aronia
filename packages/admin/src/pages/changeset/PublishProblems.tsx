// What a refused publish (or its dry run, or a review request) says, placed (docs/spec/13-admin.md#publishing): the
// problem in the page's words, then each of its errors with the entry and field it is about (linked to the field in
// the form, in its locale and layer), and for a required reference that isn't live, the entry that must publish first.
// The errors are the core's; nothing here decides what is allowed.
import { useQueries, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState } from "react";
import { isAroniaError, type ProblemError, type ProblemFix } from "@aronia-cms/client";
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { aboutFields, brokenRequest, cyclePages, describeAdding, describeProblem, errorHint, errorsToShow, errorText, type ProblemView } from "../../api.js";
import { mayRun, useAccess, useApp, useSite } from "../../app.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { ProblemNotice } from "../../components/Problem.js";
import { Button, Notice } from "../../components/ui.js";
import { captureDryRun, confirmed } from "../../confirmation.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { useI18n } from "../../i18n/i18n.js";
import { sameReaders, widerReaders, WiderReadersText, type WiderReaders } from "./EditsGo.js";
import { humanizeKey } from "../../model/diff.js";
import { fieldLabel, readForm, type FormModel } from "../../model/form.js";
import { rightsFor, writes } from "../../model/rights.js";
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

/**
 * The refusal of a missing target language in the editor's words, naming each target and its language. Returns null
 * for any other error.
 */
export function useTargetLanguageProblem(error: unknown, changeset: string | null): ProblemView | null {
  const i18n = useI18n();
  const missing = useMemo(() => {
    if (!isAroniaError(error) || error.reason !== "targetLanguageMissing") return [];
    return error.fieldErrors.filter((e) => e.code === "targetLanguageMissing" && e.target !== undefined && e.locale !== undefined).map((e) => ({ target: e.target!, locale: e.locale! }));
  }, [error]);
  const titles = useEntryTitles(
    missing.map((m) => m.target),
    changeset,
  );
  if (missing.length === 0) return null;
  const base = describeProblem(error, i18n);
  const untitled = i18n.t("entry.untitled");
  const sentences = [...new Map(missing.map((m) => [`${m.target}|${m.locale}`, m])).values()].map((m) =>
    i18n.t("reason.targetLanguageMissing.each", { target: titles.get(m.target)?.title ?? untitled, language: i18n.languageName(m.locale, true) }),
  );
  return { ...base, message: sentences.join(" "), hint: isAroniaError(error) && error.fix ? i18n.t("reason.targetLanguageMissing.hint") : null };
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

export function PublishProblems({
  error,
  changeset,
  entry,
  onFixDone,
  onLanguageAdded,
}: {
  error: unknown;
  changeset: string | null;
  entry?: string | undefined;
  onFixDone?: () => void;
  onLanguageAdded?: (added: AddedLanguage) => void;
}) {
  // The notice lists a loop's pages itself; its one error says no more.
  const errors: readonly ProblemError[] = isAroniaError(error) && cyclePages(error.reason, error.extensions).length === 0 ? errorsToShow(error.reason, error.fieldErrors) : [];
  // What is wrong is in the scheduled request, which has titles and fields the open layer may not.
  const broken = isAroniaError(error) ? brokenRequest(error.reason, error.extensions) : null;
  const i18n = useI18n();
  const targetLanguage = useTargetLanguageProblem(error, changeset);
  // The fields listed say what the core's own sentence says with their keys.
  const problem =
    targetLanguage ??
    (isAroniaError(error) && errors.length > 0 && aboutFields(error.reason) ? { ...describeProblem(error, i18n), message: i18n.t("problem.fields.text"), hint: null } : undefined);
  const added = onLanguageAdded === undefined && onFixDone === undefined ? undefined : (info: AddedLanguage) => {
    onLanguageAdded?.(info);
    onFixDone?.();
  };
  return (
    <ProblemNotice {...(problem ? { problem } : { error })} changeset={changeset}>
      <ProblemList errors={errors} changeset={broken?.id ?? changeset} entry={broken ? undefined : entry} onLanguageAdded={added} />
      {isAroniaError(error) && broken === null ? <ProblemFixButton fix={error.fix} changeset={changeset} onDone={onFixDone} /> : null}
    </ProblemNotice>
  );
}

/**
 * The next step the core itself gave for a problem (a problem's `fix`), when it is taking a language out of a
 * changeset. The language's texts move into the shared draft (`move`): without it the core throws them away for good. When more
 * people could read them there, the person is told first and presses again.
 */
export function ProblemFixButton({ fix, changeset, onDone }: { fix: ProblemFix | null | undefined; changeset?: string | null; onDone?: (() => void) | undefined }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  /** Who could read the texts in the shared draft, once the person was told. */
  const [wider, setWider] = useState<WiderReaders | null>(null);
  const model = useFormModel();
  const parts = fix && fix.operation === "changesets.removeEntry" && Array.isArray(fix.input["parts"]) ? fix.input["parts"].filter((part): part is string => typeof part === "string") : [];
  if (!fix || fix.operation !== "changesets.removeEntry" || parts.length === 0) return null;
  const label = parts.includes("invariant") ? t("changeset.fix.takeOutShared") : t("changeset.fix.takeOut", { languages: i18n.list(parts.map((part) => i18n.languageName(part))) });
  const takeOut = async () => {
    setBusy(true);
    setError(null);
    try {
      const input = { ...(fix.input as unknown as AuthoringInput<"changesets.removeEntry">), move: true };
      const { result, token } = await captureDryRun((options) => api.call("changesets.removeEntry", input, options));
      const readers = widerReaders(result.warnings);
      if (readers !== null && !sameReaders(readers, wider)) {
        setWider(readers);
        return;
      }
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
      <p className="notice-hint">{t("changeset.fix.text")}</p>
      {wider !== null ? (
        <Notice tone="warning" testId="problem-fix-widens">
          <WiderReadersText readers={wider} model={model} />
        </Notice>
      ) : null}
      <Button size="sm" onPress={() => void takeOut()} isDisabled={busy} data-testid="problem-fix-button">
        {busy ? t("changeset.fix.working") : label}
      </Button>
      {isAroniaError(error) && error.reason === "badInput" ? (
        <Notice tone="warning" role="alert" testId="problem-fix-created">
          <p>{t("changeset.fix.created")}</p>
        </Notice>
      ) : error ? (
        <ProblemNotice error={error} />
      ) : null}
    </div>
  );
}

/** A language added to a referenced entry from the publish refusal, for the notice that offers to open it. */
export interface AddedLanguage {
  target: string;
  locale: string;
  title: string;
  changeset: string | null;
}

/** The notice after a language was added: it stays after the refusal goes, with a button to open the entry there. */
export function LanguageAddedNotice({ added }: { added: AddedLanguage }) {
  const i18n = useI18n();
  const { t } = i18n;
  const navigate = useNavigate();
  const open = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    open.current?.focus();
  }, []);
  const language = i18n.languageName(added.locale);
  return (
    <Notice tone="success" role="status" testId={`language-added-${added.target}-${added.locale}`}>
      <p>{t("publish.targetLanguage.added", { language, target: added.title })}</p>
      <p>{t("publish.targetLanguage.empty", { language })}</p>
      <Button
        ref={open}
        size="sm"
        data-testid={`open-language-${added.target}-${added.locale}`}
        onPress={() => void navigate({ to: "/entries/$id", params: { id: added.target }, search: { locale: added.locale, ...(added.changeset ? { changeset: added.changeset } : {}) } })}
      >
        {t("publish.targetLanguage.open", { language, target: added.title })}
      </Button>
    </Notice>
  );
}

/** A problem's errors, each with the entry and field it is about; `inRow` where the entry is named beside them already. */
export function ProblemList({
  errors,
  changeset,
  entry,
  inRow = false,
  onLanguageAdded,
}: {
  errors: readonly ProblemError[];
  changeset: string | null;
  entry?: string | undefined;
  inRow?: boolean;
  onLanguageAdded?: ((added: AddedLanguage) => void) | undefined;
}) {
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
        const targetTitle = target?.title ?? untitled;
        const missingLanguage = e.code === "targetLanguageMissing" && e.target !== undefined && e.locale !== undefined;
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
              {e.locale && !missingLanguage ? <span className="chip">{i18n.languageName(e.locale)}</span> : null}
              {e.code === "requiredRefNotLive" && e.target ? (
                <span>
                  {i18n.rich("publish.mustPublishFirst", {
                    entry: (
                      <Link to="/entries/$id" params={{ id: e.target }} search={changeset ? { changeset } : {}} className="text-link">
                        {targetTitle}
                      </Link>
                    ),
                  })}
                </span>
              ) : missingLanguage ? null : (
                <span>{errorText(e, i18n, field?.own ?? null)}</span>
              )}
            </div>
            {missingLanguage ? (
              <TargetLanguageFix key={`${e.target}|${e.locale}`} target={e.target!} locale={e.locale!} changeset={changeset} targetTitle={targetTitle} onAdded={onLanguageAdded} />
            ) : null}
            {errorHint(e) ? <p className="notice-hint">{errorHint(e)}</p> : null}
          </li>
        );
      })}
    </ul>
  );
}

/** A fix for each target and language in the errors, for a list that says what is missing in words of its own. */
export function TargetLanguageFixes({ errors, onLanguageAdded }: { errors: readonly ProblemError[]; onLanguageAdded: (added: AddedLanguage) => void }) {
  const { t } = useI18n();
  const missing = [...new Map(errors.flatMap((e) => (e.code === "targetLanguageMissing" && e.target && e.locale ? [[`${e.target}|${e.locale}`, { target: e.target, locale: e.locale }] as const] : [])))];
  const titles = useEntryTitles(missing.map(([, m]) => m.target), null);
  return (
    <>
      {missing.map(([key, m]) => (
        <TargetLanguageFix key={key} target={m.target} locale={m.locale} changeset={null} targetTitle={titles.get(m.target)?.title ?? t("entry.untitled")} onAdded={onLanguageAdded} />
      ))}
    </>
  );
}

/**
 * The button that adds a missing language to a referenced entry, from the publish refusal: it reads the target entry's
 * rights for that language from the core (`sys.rights`), adds the language in the same layer (entries.addLocale, empty,
 * so a matched list keeps its items with empty texts) and then offers to open the entry there. Someone whose rights
 * don't cover that language, or a target whose site doesn't have it, gets the reason and no button. A target that is only
 * in the shared draft gets it there: a changeset with that language alone couldn't be published.
 */
function TargetLanguageFix({
  target,
  locale,
  changeset,
  targetTitle,
  onAdded,
}: {
  target: string;
  locale: string;
  changeset: string | null;
  targetTitle: string;
  onAdded?: ((added: AddedLanguage) => void) | undefined;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess().data;
  const { sites } = useSite();
  const [busy, setBusy] = useState(false);
  const [added, setAdded] = useState<AddedLanguage | null>(null);
  const [error, setError] = useState<unknown>(null);
  const read = useQuery({
    queryKey: ["target-language", target, locale, changeset],
    queryFn: () => api.call("entries.get", { entry: target, locale, ...(changeset ? { changeset } : {}) }),
    retry: false,
    staleTime: 60_000,
  });
  const language = i18n.languageName(locale, true);
  if (added !== null) return onAdded === undefined ? <LanguageAddedNotice added={added} /> : null;
  if (read.isError) return <ProblemNotice error={read.error} />;
  if (!read.data) return null;
  const site = read.data.sys.site;
  if (sites.some((s) => s.id === site && !s.locales.includes(locale))) {
    return (
      <p className="field-hint" data-testid={`add-language-not-on-site-${target}-${locale}`}>
        {t("publish.targetLanguage.notOnSite", { language, target: targetTitle })}
      </p>
    );
  }
  const layer = changeset !== null && (read.data.sys.locales?.length ?? 1) > 0 ? changeset : null;
  const mayAdd = mayRun(access, "entries.addLocale") && writes(rightsFor(access, read.data.sys.site, read.data.type, read.data.sys.rights));
  if (!mayAdd) {
    return (
      <p className="field-hint" data-testid={`add-language-no-permission-${target}-${locale}`}>
        {t("publish.targetLanguage.noPermission", { language, target: targetTitle })}
      </p>
    );
  }
  const add = async () => {
    setBusy(true);
    setError(null);
    try {
      await api.call("entries.addLocale", { entry: target, locale, ...(layer ? { changeset: layer } : { target: "shared" }) });
      const info = { target, locale, title: targetTitle, changeset: layer };
      setAdded(info);
      onAdded?.(info);
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
    }
  };
  return (
    <div className="target-language-fix" data-testid={`target-language-fix-${target}-${locale}`}>
      <Button size="sm" onPress={() => void add()} isDisabled={busy} data-testid={`add-language-${target}-${locale}`}>
        {busy ? t("publish.targetLanguage.adding") : t("publish.targetLanguage.add", { language, target: targetTitle })}
      </Button>
      {error ? <ProblemNotice problem={describeAdding(error, i18n)} /> : null}
    </div>
  );
}
