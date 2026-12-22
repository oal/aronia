// The picker's Create new (docs/spec/13-admin.md#field-editors): an entry of one of the field's allowed types, made with
// entries.create where the form's edits go (the shared draft, or the working changeset), with an idempotency key per
// attempt, then filled in with the same form the editor uses (lease, autosave, held refusals, the leave check), and
// picked when the dialog closes. What it asks first is what creating needs: the title (and the slug that follows it)
// when the type has them, and for a page in the site's tree its parent, searched among the pages the manifest's tree
// rules allow (the core checks them again; a refusal shows as it comes).
import { useQuery } from "@tanstack/react-query";
import { useCallback, useContext, useEffect, useId, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { Label, Radio, RadioGroup } from "react-aria-components";
import type { JsonValue } from "@aronia-cms/client";
import { releaseLeaseOnExit } from "../api.js";
import { mayRun, useAccess, useApp, useSite } from "../app.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, Notice, SelectField, TextInputField } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { actorName } from "../model/review.js";
import { fieldLabel, parentTypesFor, typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { slugify } from "../model/slug.js";
import { FormContext, useForm } from "./context.js";
import { FormSections } from "./Form.js";
import { UnsavedNotice, useLeaveCheck } from "./leave.js";
import { useLease } from "./lease.js";
import type { Picked } from "./Picker.js";
import { EditorSession, type Entry, type EditorTarget } from "./session.js";
import { sessionOptions, useFormValue } from "./useFormValue.js";

const ROOT = "-root";

/** Where a new entry is made when no form is open (the Content section): the model, the site, the layer and the locale. */
export interface CreateScope {
  model: FormModel;
  site: string | null;
  changeset: string | null;
  locale: string | null;
}

/** The open form's scope, or the one given (a form's context wins only when none is given). */
function useCreateScope(given: CreateScope | undefined): CreateScope {
  const form = useContext(FormContext);
  const scope = given ?? form;
  if (scope === null) throw new Error("Creating an entry needs a form or a scope.");
  return scope;
}

/** A parent fixed in advance (New child page): its id, or null for the site's top level, and how it is named. */
export interface FixedParent {
  id: string | null;
  label: string;
}

/** The types Create new offers: the field's (every type when it names none), when this person may create entries at all; the core decides the rest. */
export function creatableTypes(model: FormModel, targets: readonly string[], access: ReturnType<typeof useAccess>["data"]): TypeDef[] {
  if (!mayRun(access, "entries.create")) return [];
  const keys = targets.length > 0 ? targets : [...model.types.keys()];
  return keys.flatMap((key) => {
    const type = model.types.get(key);
    return type ? [type] : [];
  });
}

/** A page a new one can go under: its id and how it is named in the list. */
interface ParentChoice {
  id: string;
  label: string;
}

/** How long typing pauses before the parent search asks. */
const SEARCH_DELAY_MS = 250;

function useDebounced(value: string, ms: number): string {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return debounced;
}

/**
 * The parent of a new tree page: a search over the pages of the types the manifest's tree rules allow, in the form's
 * site and layer (`entries.search` with a query, else the latest edited through `entries.find`), and "No parent" when
 * the type may sit at the site's root. The core checks the rules again when the entry is made.
 */
function ParentPicker({
  parentTypes,
  rootAllowed,
  value,
  onChange,
  disabled,
  scope: form,
}: {
  parentTypes: readonly string[];
  rootAllowed: boolean;
  value: ParentChoice | null;
  onChange: (choice: ParentChoice) => void;
  disabled: boolean;
  scope: CreateScope;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const model = form.model;
  const site = form.site;
  const [text, setText] = useState("");
  const q = useDebounced(text.trim(), SEARCH_DELAY_MS);
  const searchId = useId();
  const layer = form.changeset ? { changeset: form.changeset } : {};
  const results = useQuery({
    queryKey: ["create-parents", parentTypes, site, form.changeset, q],
    enabled: parentTypes.length > 0,
    queryFn: async (): Promise<ParentChoice[]> => {
      const scope = { type: [...parentTypes], ...(site ? { site } : {}), ...layer, limit: 20 };
      const found = q.length > 0 ? (await api.call("entries.search", { q, ...scope })).items.map((i) => i.entry) : (await api.call("entries.find", { ...scope, sort: "-updatedAt" })).items;
      return found.map((p) => ({ id: p.id, label: `${p.title ?? t("entry.untitled")} · ${typeLabel(model, p.type)}` }));
    },
  });
  // The first page of the plain list is chosen until the person picks: searching doesn't change the choice.
  const first = q.length === 0 ? results.data?.[0] : undefined;
  useEffect(() => {
    if (value === null && first) onChange(first);
  }, [value, first, onChange]);
  const root: ParentChoice = { id: ROOT, label: t("picker.create.root") };
  const found = results.data ?? [];
  const options = [...(value && value.id !== ROOT && !found.some((f) => f.id === value.id) ? [value] : []), ...found, ...(rootAllowed ? [root] : [])];
  return (
    <div className="parent-picker" data-testid="create-parent">
      {parentTypes.length > 0 ? (
        <div className="field">
          <label className="field-label" htmlFor={searchId}>
            {t("picker.create.parentSearch")}
          </label>
          <input
            id={searchId}
            className="input"
            type="search"
            value={text}
            disabled={disabled}
            placeholder={i18n.list(parentTypes.map((p) => typeLabel(model, p)))}
            onChange={(e) => setText(e.target.value)}
          />
        </div>
      ) : null}
      <div aria-live="polite" aria-busy={results.isFetching}>
        {results.isPending && parentTypes.length > 0 ? <Loading label={t("common.loading")} /> : null}
        {results.isError ? <ProblemNotice error={results.error} /> : null}
        {!results.isPending && options.length === 0 ? (
          <p className="muted" data-testid="create-no-parent">
            {q.length > 0 ? t("picker.create.parentNone") : t("picker.create.noParent", { types: i18n.list(parentTypes.map((p) => typeLabel(model, p))) })}
          </p>
        ) : null}
        {options.length > 0 ? (
          <RadioGroup
            className="radio-group parent-options"
            value={value?.id ?? null}
            isDisabled={disabled}
            onChange={(id) => {
              const choice = options.find((o) => o.id === id);
              if (choice) onChange(choice);
            }}
          >
            <Label className="field-label">{t("picker.create.parent")}</Label>
            {options.map((o) => (
              <Radio key={o.id} value={o.id} className="radio-card radio-compact">
                <span className="radio-dot" aria-hidden="true" />
                <span className="radio-text">
                  <span className="radio-label">{o.label}</span>
                </span>
              </Radio>
            ))}
          </RadioGroup>
        ) : null}
      </div>
    </div>
  );
}

/**
 * Step one: the type, title, slug and parent; creates the entry and hands it on. Each attempt carries an idempotency
 * key, sent again when the same input is tried again, so an answer lost on the way never makes a second entry; once
 * the entry exists, trying again only reads it.
 */
export function CreateStep({
  types,
  onCreated,
  onBack,
  scope,
  parent: fixedParent,
  title: given = "",
}: {
  types: readonly TypeDef[];
  onCreated: (entry: Entry, type: TypeDef) => void;
  onBack: () => void;
  /** Where to create when no form is open. */
  scope?: CreateScope | undefined;
  /** The parent chosen already (a tree page's New child page): no parent picker. */
  parent?: FixedParent | undefined;
  /** The title to begin with (a search that found nothing). */
  title?: string | undefined;
}) {
  const { t } = useI18n();
  const { api } = useApp();
  const form = useCreateScope(scope);
  const { sites } = useSite();
  const model = form.model;
  const [typeKey, setTypeKey] = useState(types[0]?.key ?? "");
  const type = model.types.get(typeKey) ?? types[0];
  const [title, setTitle] = useState(given);
  const [slug, setSlug] = useState<string | null>(null);
  const fixed: ParentChoice | null = fixedParent ? { id: fixedParent.id ?? ROOT, label: fixedParent.label } : null;
  const [picked, setParent] = useState<ParentChoice | null>(null);
  const parent = fixed ?? picked;
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  /** The entry made, once entries.create answered (a failed read after it doesn't make another). */
  const [made, setMade] = useState<{ id: string; locale: string | null; type: TypeDef } | null>(null);
  const attempt = useRef<{ key: string; input: string } | null>(null);
  const site = form.site;
  const siteScoped = type ? type.hasRoute || type.singleton : false;
  const titleDef = type?.titleField ? type.fields.find((f) => f.key === type.titleField && f.kind === "text") : undefined;
  const slugDef = type?.fields.find((f) => f.kind === "slug");
  const slugValue = slug ?? slugify(title);
  const locale = type?.localized ? (form.locale ?? sites.find((s) => s.id === site)?.defaultLocale ?? null) : null;
  const parentTypes = useMemo(() => (type ? parentTypesFor(model, type) : []), [model, type]);
  const rootAllowed = type ? type.tree && type.parentTypes === null : false;
  useEffect(() => {
    setParent(null);
    setError(null);
  }, [typeKey]);
  if (!type) return <p className="muted">{t("picker.create.noTypes")}</p>;
  const needsParent = type.tree && parent === null;
  const locked = made !== null;

  const create = async () => {
    setBusy(true);
    setError(null);
    try {
      let created = made;
      if (created === null) {
        const fields: Record<string, JsonValue> = {};
        if (titleDef && title.trim().length > 0) fields[titleDef.key] = title.trim();
        if (slugDef && slugValue.length > 0) fields[slugDef.key] = slugValue;
        const input = {
          type: type.key,
          ...(siteScoped && site ? { site } : {}),
          ...(type.tree && parent && parent.id !== ROOT ? { parent: parent.id } : {}),
          ...(locale ? { locale } : {}),
          ...(form.changeset ? { changeset: form.changeset } : { target: "shared" }),
          fields,
        };
        const signature = JSON.stringify(input);
        if (attempt.current?.input !== signature) attempt.current = { key: crypto.randomUUID(), input: signature };
        const answer = await api.call("entries.create", input, { idempotencyKey: attempt.current.key });
        created = { id: answer.entry.id, locale: answer.entry.locale, type };
        setMade(created);
      }
      // The form reads the entry as the editor would (its draft in the layer, with leases and conflicts).
      const entry = await api.call("entries.get", { entry: created.id, locale: created.locale, changeset: form.changeset });
      onCreated(entry, created.type);
    } catch (err) {
      setError(err);
      setBusy(false);
    }
  };

  return (
    <form
      className="create-step"
      data-testid="create-step"
      onSubmit={(e) => {
        e.preventDefault();
        if (!busy && (locked || !needsParent)) void create();
      }}
    >
      <fieldset className="create-fields" disabled={locked}>
        {types.length > 1 ? (
          <SelectField label={t("picker.create.type")} value={type.key} onChange={setTypeKey} options={types.map((ty) => ({ id: ty.key, label: typeLabel(model, ty.key) }))} />
        ) : (
          <p className="muted">{t("picker.create.of", { type: typeLabel(model, type.key) })}</p>
        )}
        {titleDef ? <TextInputField label={fieldLabel(model, { type: type.key }, titleDef)} value={title} onChange={setTitle} /> : null}
        {slugDef ? <TextInputField label={t("field.slug")} value={slugValue} onChange={(v) => setSlug(v)} /> : null}
        {type.tree && fixed ? (
          <p className="muted" data-testid="create-fixed-parent">
            {t("picker.create.under", { parent: fixed.label })}
          </p>
        ) : type.tree ? (
          <ParentPicker parentTypes={parentTypes} rootAllowed={rootAllowed} value={parent} onChange={setParent} disabled={locked} scope={form} />
        ) : null}
      </fieldset>
      <p className="muted">{form.changeset ? t("picker.create.whereChangeset") : t("picker.create.whereShared")}</p>
      {locked ? <p className="muted">{t("picker.create.made")}</p> : null}
      {error ? <ProblemNotice error={error} /> : null}
      <div className="dialog-actions">
        {locked ? null : <Button onPress={onBack}>{t("picker.create.back")}</Button>}
        <Button type="submit" variant="primary" isDisabled={busy || (!locked && needsParent)}>
          {locked ? t("picker.create.openMade") : t("picker.create.confirm")}
        </Button>
      </div>
    </form>
  );
}

/**
 * Step two: the new entry's form, as the editor has it: its lease, autosave, refused values held with the core's
 * message, and the same leave check before anything closes it (navigating away, switching where edits go). Done
 * writes what is left and picks it; while something isn't saved, Done stays and the notice says what.
 */
export function CreatedForm({ entry, type, onDone }: { entry: Entry; type: TypeDef; onDone: (picked: Picked) => void }) {
  const { t } = useI18n();
  const { api, session: auth } = useApp();
  const parent = useForm();
  const model = parent.model;
  const target: EditorTarget = useMemo(() => ({ entry: entry.id, locale: type.localized ? entry.locale : null, changeset: parent.changeset }), [entry, type, parent.changeset]);
  const [session] = useState(() => new EditorSession(api, target, entry, sessionOptions(model, type)));
  useSyncExternalStore(session.subscribe, session.getVersion, session.getVersion);
  const release = useCallback((tgt: EditorTarget) => releaseLeaseOnExit(auth, tgt), [auth]);
  const lease = useLease(api, target, release);
  const readOnly = lease.status === "other" || lease.status === "takenOver";
  const [busy, setBusy] = useState(false);
  useEffect(() => session.setReadOnly(readOnly), [session, readOnly]);
  // Closing writes what is left first (Done already has; anything else that closes the form waits for it).
  useEffect(
    () => () => {
      void session.flush().finally(() => session.dispose());
    },
    [session],
  );
  const leaving = useLeaveCheck(session, target, model, type);
  const ctx = useFormValue({ session, model, type, target, readOnly, announce: parent.announce });
  const done = useCallback(async () => {
    setBusy(true);
    await session.flush();
    if (session.unsaved) {
      setBusy(false);
      return;
    }
    const titleField = type.titleField;
    const value = titleField ? session.values[titleField] : undefined;
    onDone({ id: entry.id, type: type.key, title: typeof value === "string" && value.length > 0 ? value : session.sys.title, status: session.sys.status });
  }, [session, type, entry.id, onDone]);
  return (
    <FormContext.Provider value={ctx}>
      <div className="create-form" data-testid="create-form">
        <p className="muted">{t("picker.create.created", { type: typeLabel(model, type.key) })}</p>
        {readOnly ? (
          <Notice tone="warning" role="alert" testId="create-lease" title={t(lease.status === "other" ? "lease.other.title" : "lease.taken.title", { name: lease.holder ? actorName({ ...lease.holder.actor, name: lease.holder.name ?? null }, { t }) : t("lease.someone") })}>
            <div className="buttons">
              <Button variant="primary" onPress={() => void lease.takeOver()}>
                {t(lease.status === "other" ? "lease.takeOver" : "lease.takeBack")}
              </Button>
            </div>
          </Notice>
        ) : null}
        <UnsavedNotice session={session} model={model} type={type} />
        <div className="create-form-fields" tabIndex={0} role="region" aria-label={t("picker.create.fields", { type: typeLabel(model, type.key) })}>
          <FormSections fields={type.fields} owner={{ type: type.key }} />
        </div>
        {session.state === "unsaved" || session.state === "attention" ? (
          <p className="field-local-error" role="alert">
            {t(session.state === "unsaved" ? "editor.save.unsaved" : "editor.save.attention")}
          </p>
        ) : null}
        <div className="dialog-actions">
          <Button variant="primary" isDisabled={busy} onPress={() => void done()} data-testid="create-done">
            {t("picker.create.done")}
          </Button>
        </div>
      </div>
      {leaving}
    </FormContext.Provider>
  );
}
