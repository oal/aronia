// The picker's Create new (docs/spec/13-admin.md#field-editors), step one, which the Content section uses too: an entry of
// one of the allowed types, made with entries.create where the form's edits go (the shared draft, or the working
// changeset), with an idempotency key per attempt. It asks what creating needs: the title (and the slug that follows it)
// when the type has them, and for a page in the site's tree its parent, searched among the pages the manifest's tree
// rules allow (the core checks them again; a refusal shows as it comes). Step two, the picker's alone, is CreatedForm.tsx:
// it needs every field editor, which the admin's main script leaves out, so nothing here may import them.
import { useQuery } from "@tanstack/react-query";
import { useContext, useEffect, useId, useMemo, useRef, useState } from "react";
import { Label, Radio, RadioGroup } from "react-aria-components";
import type { JsonValue } from "@aronia-cms/client";
import { mayRun, useAccess, useApp, useSite } from "../app.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, SelectField, TextInputField } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { creatableSites, fieldLabel, needsSite, parentTypesFor, referenceTargetAllowed, typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { siteLabelOf } from "../model/site.js";
import { isValidSlug, slugify } from "../model/slug.js";
import { FormContext } from "./context.js";
import type { Entry } from "./session.js";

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

/** Where a reference that may create its target sits: the open entry's site (null for a shared entry) and whether the reference is required. */
export interface ReferenceScope {
  site: string | null;
  required: boolean;
}

/**
 * The types Create new offers: the field's (every type when it names none), when this person may create entries at all,
 * and only those the reference may point at (see `referenceTargetAllowed`); the core decides the rest.
 */
export function creatableTypes(
  model: FormModel,
  targets: readonly string[],
  access: ReturnType<typeof useAccess>["data"],
  reference?: ReferenceScope,
  siteIds: readonly string[] = [],
): TypeDef[] {
  if (!mayRun(access, "entries.create")) return [];
  const keys = targets.length > 0 ? targets : [...model.types.keys()];
  return keys.flatMap((key) => {
    const type = model.types.get(key);
    if (!type) return [];
    if (reference) {
      if (!referenceTargetAllowed(type, reference.site, reference.required)) return [];
      if (type.sites != null && siteIds.length > 0 && creatableSites(type, siteIds, reference.site).length === 0) return [];
    }
    return [type];
  });
}

/**
 * The locale a new entry starts in: the form's locale when the entry's site has it, or always for a shared entry;
 * otherwise the site's default locale (for a shared entry, the form's site's default, as on main).
 */
function creationLocale(
  type: TypeDef,
  entrySite: string | null,
  formSite: string | null,
  formLocale: string | null,
  sites: readonly { id: string; locales: readonly string[]; defaultLocale: string }[],
): string | null {
  if (!type.localized) return null;
  if (entrySite !== null) {
    const target = sites.find((s) => s.id === entrySite);
    const kept = formLocale !== null && (target === undefined || target.locales.includes(formLocale)) ? formLocale : null;
    return kept ?? target?.defaultLocale ?? formLocale ?? null;
  }
  return formLocale ?? sites.find((s) => s.id === formSite)?.defaultLocale ?? null;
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
  const i18n = useI18n();
  const { t } = i18n;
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
  const [pickedSite, setPickedSite] = useState<string | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  /** The entry made, once entries.create answered (a failed read after it doesn't make another). */
  const [made, setMade] = useState<{ id: string; locale: string | null; type: TypeDef } | null>(null);
  const attempt = useRef<{ key: string; input: string } | null>(null);
  // Which site the entry goes in: a type with [AllowedIn], a page, a singleton or a redirect always needs one. The
  // only possible site is used; else the open entry's or switcher's site when the type allows it; else the site is
  // chosen in the dialog.
  const siteIds = type ? creatableSites(type, sites.map((s) => s.id), form.site) : [];
  const oneSite = type && needsSite(type) && siteIds.length === 1 ? (siteIds[0] ?? null) : null;
  const currentSite = form.site !== null && siteIds.includes(form.site) ? form.site : null;
  const askSite = type !== undefined && needsSite(type) && oneSite === null && currentSite === null && siteIds.length > 1;
  const chosenSite = askSite ? (pickedSite !== null && siteIds.includes(pickedSite) ? pickedSite : (siteIds[0] ?? null)) : null;
  const entrySite = !type || !needsSite(type) ? null : (oneSite ?? currentSite ?? chosenSite);
  const titleDef = type?.titleField ? type.fields.find((f) => f.key === type.titleField && f.kind === "text") : undefined;
  const slugDef = type?.fields.find((f) => f.kind === "slug");
  const slugValue = slug ?? slugify(title);
  const slugInvalid = slugValue.length > 0 && !isValidSlug(slugValue);
  const locale = type ? creationLocale(type, entrySite, form.site, form.locale, sites) : null;
  const parentTypes = useMemo(() => (type ? parentTypesFor(model, type) : []), [model, type]);
  const rootAllowed = type ? type.tree && type.parentTypes === null : false;
  useEffect(() => {
    setPickedSite(null);
    setError(null);
  }, [typeKey]);
  useEffect(() => {
    setParent(null);
  }, [typeKey, entrySite]);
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
          ...(entrySite ? { site: entrySite } : {}),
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
        if (!busy && (locked || (!needsParent && !slugInvalid))) void create();
      }}
    >
      <fieldset className="create-fields" disabled={locked}>
        {types.length > 1 ? (
          <SelectField label={t("picker.create.type")} value={type.key} onChange={setTypeKey} options={types.map((ty) => ({ id: ty.key, label: typeLabel(model, ty.key) }))} />
        ) : (
          <p className="muted">{t("picker.create.of", { type: typeLabel(model, type.key) })}</p>
        )}
        {askSite && entrySite !== null ? (
          <SelectField
            label={t("picker.create.site")}
            value={entrySite}
            onChange={(value) => {
              setPickedSite(value);
              setError(null);
            }}
            options={siteIds.map((id) => ({ id, label: siteLabelOf(sites, id, i18n.lang) }))}
          />
        ) : null}
        {titleDef ? <TextInputField label={fieldLabel(model, { type: type.key }, titleDef)} value={title} onChange={setTitle} /> : null}
        {slugDef ? (
          <TextInputField label={t("field.slug")} value={slugValue} onChange={(v) => setSlug(v)} {...(slugInvalid ? { errorMessage: t("editor.slug.invalid") } : {})} />
        ) : null}
        {type.tree && fixed ? (
          <p className="muted" data-testid="create-fixed-parent">
            {t("picker.create.under", { parent: fixed.label })}
          </p>
        ) : type.tree ? (
          <ParentPicker parentTypes={parentTypes} rootAllowed={rootAllowed} value={parent} onChange={setParent} disabled={locked} scope={{ ...form, site: entrySite }} />
        ) : null}
      </fieldset>
      <p className="muted">{form.changeset ? t("picker.create.whereChangeset") : t("picker.create.whereShared")}</p>
      {locked ? <p className="muted">{t("picker.create.made")}</p> : null}
      {error ? <ProblemNotice error={error} /> : null}
      <div className="dialog-actions">
        {locked ? null : <Button onPress={onBack}>{t("picker.create.back")}</Button>}
        <Button type="submit" variant="primary" isDisabled={busy || (!locked && (needsParent || slugInvalid))}>
          {locked ? t("picker.create.openMade") : t("picker.create.confirm")}
        </Button>
      </div>
    </form>
  );
}
