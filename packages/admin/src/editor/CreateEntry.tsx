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
import type { MadeEntry } from "@aronia-cms/admin-extensions";
import { mayRun, useAccess, useAccessIn, useApp, useSite } from "../app.js";
import { describeAdding } from "../api.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, CheckboxField, Notice, SelectField, TextInputField } from "../components/ui.js";
import { useNewLayer, type NewLayer } from "../components/WorkingIn.js";
import { useI18n } from "../i18n/i18n.js";
import { creationTarget, type CreationPlace, type CreationSite, type ReferenceScope } from "../model/create.js";
import { allowedIn, fieldLabel, parentTypesFor, typeLabel, type FieldDef, type FormModel, type TypeDef } from "../model/form.js";
import { changesetTitle } from "../model/review.js";
import { createPlace, mayCreate as mayCreateIn } from "../model/rights.js";
import { siteLabelOf } from "../model/site.js";
import { isValidSlug, slugify } from "../model/slug.js";
import { noteCreated } from "./created.js";
import { FormContext } from "./context.js";
import type { Entry } from "./session.js";

const ROOT = "-root";

/**
 * Where a new entry is made when no form is open (the Content section, the tree, statistics, the palette): the model,
 * the site the switcher is on (null under All sites), the layer, and the locale the place carries. creationTarget
 * decides whether that locale is kept for an entry in a site, and which site it is created in.
 */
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

/** A parent to begin with, which the person can change: used for the types that may go under a page of its type. */
export interface SuggestedParent {
  id: string;
  type: string;
  label: string;
  /** The pages above it. */
  above: readonly string[];
}

/**
 * The types Create new offers: the field's (every type when it names none), when this person may create entries at all,
 * and only those a reference in `reference` may point at (creationTarget decides); the core decides the rest.
 */
export function creatableTypes(
  model: FormModel,
  targets: readonly string[],
  access: ReturnType<typeof useAccess>["data"],
  reference?: ReferenceScope,
  sites: readonly CreationSite[] = [],
  sitesLoaded = true,
): TypeDef[] {
  if (!mayRun(access, "entries.create")) return [];
  const keys = targets.length > 0 ? targets : [...model.types.keys()];
  const place: CreationPlace = reference
    ? { from: "reference", site: reference.site, locale: null, required: reference.required }
    : { from: "typeList", site: null, locale: null };
  return keys.flatMap((key) => {
    const type = model.types.get(key);
    if (!type) return [];
    return creationTarget({ type, place, sites, sitesLoaded, may: (of, at) => mayCreateIn(access, at, of) }).offered ? [type] : [];
  });
}

/** A page a new one can go under: its id and how it is named in the list. */
interface ParentChoice {
  id: string;
  label: string;
}

/** How long typing pauses before the parent search asks. */
const SEARCH_DELAY_MS = 250;
/** How many pages `entries.find` looks under, and how many of a person's own sections come first in the list. */
const WITHIN_LIMIT = 50;
const OWN_FIRST = 5;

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
 * the type may sit at the site's root. A person who may make pages only `under` some is shown those first, then what is under
 * them, and no root. The core checks the rules again when the entry is made.
 */
function ParentPicker({
  parentTypes,
  rootAllowed,
  under,
  value,
  onChange,
  disabled,
  scope: form,
}: {
  parentTypes: readonly string[];
  rootAllowed: boolean;
  /** The pages this person may make new ones under, at any depth; null: anywhere. */
  under: readonly string[] | null;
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
    queryKey: ["create-parents", parentTypes, site, form.changeset, q, under],
    enabled: parentTypes.length > 0,
    queryFn: async (): Promise<ParentChoice[]> => {
      const choice = (id: string, type: string, title: string | null): ParentChoice => ({ id, label: `${title ?? t("entry.untitled")} · ${typeLabel(model, type)}` });
      if (under !== null) {
        const [own, below] = await Promise.all([
          // One that is gone in this layer isn't offered.
          q.length > 0 ? [] : Promise.all(under.slice(0, OWN_FIRST).map((id) => api.call("entries.get", { entry: id, ...layer }).catch(() => null))),
          api.call("entries.find", { type: [...parentTypes], within: under.slice(0, WITHIN_LIMIT), ...layer, limit: 20, ...(q.length > 0 ? { q } : { sort: "-updatedAt" }) }),
        ]);
        const first = own.flatMap((e) => (e !== null && parentTypes.includes(e.type) ? [choice(e.id, e.type, e.sys.title ?? null)] : []));
        return [...first, ...below.items.filter((p) => !first.some((f) => f.id === p.id)).map((p) => choice(p.id, p.type, p.title))];
      }
      const scope = { type: [...parentTypes], ...(site ? { site } : {}), ...layer, limit: 20 };
      const found = q.length > 0 ? (await api.call("entries.search", { q, ...scope })).items.map((i) => i.entry) : (await api.call("entries.find", { ...scope, sort: "-updatedAt" })).items;
      return found.map((p) => choice(p.id, p.type, p.title));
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
  suggested,
  title: given = "",
  from = "typeList",
  reference,
  languages,
  onBusy,
  onMade,
}: {
  types: readonly TypeDef[];
  /** `changeset`: where it was made, and the languages that couldn't be added after it. */
  onCreated: (entry: Entry, type: TypeDef, changeset: string | null, missingLanguages: readonly string[]) => void;
  /** Told as entries.create answers, before the entry is read. */
  onMade?: ((made: MadeEntry) => void) | undefined;
  onBack: () => void;
  /** Where to create when no form is open. */
  scope?: CreateScope | undefined;
  /** The parent chosen already (a tree page's New child page): no parent picker. */
  parent?: FixedParent | undefined;
  /** The parent the picker begins with (New page's: the page on the stage). */
  suggested?: SuggestedParent | undefined;
  /** The title to begin with (a search that found nothing). */
  title?: string | undefined;
  /** Where a scope outside a form comes from: a type list or the palette. */
  from?: "typeList" | "palette" | undefined;
  /** Where a reference field that opened this sits: its entry's site and the reference's requiredness. */
  reference?: ReferenceScope | undefined;
  /** For a [RequiresTargetLanguage] reference: the languages the new entry gets, the edited one first. */
  languages?: readonly string[] | undefined;
  /** Told when creating starts and when it has an answer, so a dialog can stay open meanwhile. */
  onBusy?: ((busy: boolean) => void) | undefined;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const form = useCreateScope(scope);
  const access = useAccessIn(form.changeset);
  const { sites, ready } = useSite();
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
  const submitButton = useRef<HTMLButtonElement | null>(null);
  /** The entry made, once entries.create answered (a failed read after it doesn't make another). */
  const [made, setMade] = useState<{ id: string; locale: string | null; type: TypeDef; changeset: string | null; missingLanguages: readonly string[] } | null>(null);
  const attempt = useRef<{ key: string; input: string } | null>(null);
  /** Languages chosen when creating on its own; null until the person changes the defaults. */
  const [chosenLanguages, setChosenLanguages] = useState<readonly string[] | null>(null);
  // Where it goes depends on the page it goes under, in a changeset that was sent. It is read as the dialog shows, for its
  // words, and again as the entry is made: what was only then found out is said before anything is made.
  const newLayer = useNewLayer();
  const within = useContext(FormContext)?.session.target.entry ?? null;
  const under = parent !== null && parent.id !== ROOT ? parent.id : null;
  const layerNow = () => newLayer(form.changeset, under, scope === undefined ? within : null);
  const [into, setInto] = useState<(NewLayer & { under: string | null }) | null>(null);
  useEffect(() => {
    let live = true;
    // (Not read: it is read again as the entry is made, and says so then.)
    layerNow().then((next) => (live ? setInto({ ...next, under }) : undefined), () => undefined);
    return () => {
      live = false;
    };
  }, [form.changeset, under, newLayer]);
  const joins = into !== null && into.under === under ? into.joins : null;
  const place: CreationPlace =
    scope !== undefined
      ? { from, site: form.site, locale: form.locale }
      : { from: "reference", site: form.site, locale: form.locale, required: reference?.required ?? false };
  // Where the entry goes and in which locale: creationTarget decides for every way in (a type list, the palette, or a
  // reference field on an entry); the core is still the judge.
  const target = type ? creationTarget({ type, place, sites, sitesLoaded: ready, pickedSite, may: (of, at) => mayCreateIn(access.data, at, of) }) : null;
  const entrySite = target?.offered ? target.site : null;
  const locale = target?.offered ? target.locale : null;
  const titleDef = type?.titleField ? type.fields.find((f) => f.key === type.titleField && f.kind === "text") : undefined;
  const slugDef = type?.fields.find((f) => f.kind === "slug");
  const slugValue = slug ?? slugify(title);
  const slugInvalid = slugValue.length > 0 && !isValidSlug(slugValue);
  const parentTypes = useMemo(() => (type ? parentTypesFor(model, type).filter((key) => allowedIn(model.types.get(key)!, entrySite)) : []), [model, type, entrySite]);
  const where = type ? createPlace(access.data, entrySite, type) : null;
  const only = where === null || where.anywhere ? null : where.under;
  const rootAllowed = type ? type.tree && type.parentTypes === null && only === null : false;
  // A field marked [RequiresTargetLanguage] gives the new entry every language of the entry it sits on. One made on its
  // own lets the person choose among its site's languages only when the site has several and a marked field can refer
  // to its type; every other type is created as it was before.
  const markedTargets = useMemo(() => {
    const keys = new Set<string>();
    const collect = (fields: readonly FieldDef[]) => {
      for (const field of fields) if (field.requiresTargetLanguage) for (const key of field.targets) keys.add(key);
    };
    for (const entryType of model.types.values()) collect(entryType.fields);
    for (const object of model.objects.values()) collect(object.fields);
    return keys;
  }, [model]);
  const siteLocales = useMemo(() => {
    const here = sites.find((s) => s.id === entrySite) ?? sites.find((s) => s.id === form.site);
    const initial = locale ?? form.locale;
    return here && here.locales.length > 0 ? here.locales : initial ? [initial] : [];
  }, [sites, entrySite, form.site, locale, form.locale]);
  const ownLanguages = scope !== undefined && type?.localized === true && siteLocales.length > 1 && markedTargets.has(type.key);
  const siteNow = sites.find((s) => s.id === entrySite) ?? sites.find((s) => s.id === form.site);
  // An entry without languages of its own is live in all of its site's, so its target needs them all.
  const wanted = languages?.length === 0 ? [...siteLocales].sort((a, b) => Number(b === siteNow?.defaultLocale) - Number(a === siteNow?.defaultLocale)) : languages;
  // A site that is chosen here may have other languages than the open entry.
  const onSite = wanted?.filter((l) => !siteNow || siteLocales.includes(l));
  const fixedLanguages = !type?.localized ? undefined : onSite?.length === 0 && locale !== null ? [locale] : onSite;
  const defaultLanguage = locale ?? (siteNow ? siteLocales.find((l) => l === siteNow.defaultLocale) : undefined) ?? siteLocales[0] ?? null;
  const pickedLanguages = ownLanguages ? (chosenLanguages ?? (defaultLanguage ? [defaultLanguage] : [])).filter((l) => siteLocales.includes(l)) : (fixedLanguages ?? []);
  const choosesLanguages = ownLanguages || fixedLanguages !== undefined;
  const primaryLocale = type?.localized ? (locale !== null && pickedLanguages.includes(locale) ? locale : (pickedLanguages[0] ?? locale)) : locale;
  const needsLanguage = choosesLanguages && type?.localized === true && pickedLanguages.length === 0;
  useEffect(() => {
    setPickedSite(null);
    setChosenLanguages(null);
    setError(null);
  }, [typeKey]);
  useEffect(() => {
    if (pickedSite !== null && target && !target.possibleSites.includes(pickedSite)) setPickedSite(null);
  }, [pickedSite, target]);
  const begin = suggested && parentTypes.includes(suggested.type) && (only === null || [suggested.id, ...suggested.above].some((id) => only.includes(id))) && (scope === undefined || entrySite === scope.site) ? { id: suggested.id, label: `${suggested.label} · ${typeLabel(model, suggested.type)}` } : null;
  const beginWith = useRef(begin);
  beginWith.current = begin;
  useEffect(() => {
    setParent(beginWith.current);
  }, [typeKey, entrySite]);
  // Enter in a field that is disabled once the entry exists drops the focus to the body. When the error shows and the
  // focus is gone, give it to Create, so the error is where the person is and Escape still closes the dialog.
  useEffect(() => {
    if (error === null) return;
    const active = document.activeElement;
    const lostFocus =
      active === null ||
      active === document.body ||
      (active instanceof HTMLElement && (active.hasAttribute("disabled") || active.closest("fieldset")?.hasAttribute("disabled") === true));
    if (lostFocus) submitButton.current?.focus();
  }, [error]);
  if (!type || !target?.offered) return <p className="muted">{t("picker.create.noTypes")}</p>;
  const needsParent = type.tree && parent === null;
  const locked = made !== null;

  const create = async () => {
    setBusy(true);
    onBusy?.(true);
    setError(null);
    try {
      let created = made;
      if (created === null) {
        const layer = await layerNow();
        setInto({ ...layer, under });
        if (layer.joins !== null && joins === null) {
          setBusy(false);
          onBusy?.(false);
          return;
        }
        const { changeset } = layer;
        const fields: Record<string, JsonValue> = {};
        if (titleDef && title.trim().length > 0) fields[titleDef.key] = title.trim();
        if (slugDef && slugValue.length > 0) fields[slugDef.key] = slugValue;
        const input = {
          type: type.key,
          ...(entrySite ? { site: entrySite } : {}),
          ...(type.tree && parent && parent.id !== ROOT ? { parent: parent.id } : {}),
          ...(primaryLocale ? { locale: primaryLocale } : {}),
          ...(changeset ? { changeset } : { target: "shared" }),
          fields,
        };
        const signature = JSON.stringify(input);
        if (attempt.current?.input !== signature) attempt.current = { key: crypto.randomUUID(), input: signature };
        const answer = await api.call("entries.create", input, { idempotencyKey: attempt.current.key });
        const missingLanguages: string[] = [];
        for (const language of pickedLanguages) {
          if (language === primaryLocale) continue;
          try {
            await api.call("entries.addLocale", { entry: answer.entry.id, locale: language, ...(changeset ? { changeset } : { target: "shared" }) });
          } catch {
            missingLanguages.push(language);
          }
        }
        created = { id: answer.entry.id, locale: answer.entry.locale, type, changeset, missingLanguages };
        setMade(created);
        noteCreated(created.id);
        onMade?.({ id: created.id, type: created.type.key, locale: created.locale, changeset: created.changeset });
      }
      // The form reads the entry as the editor would (its draft in the layer, with leases and conflicts).
      const entry = await api.call("entries.get", { entry: created.id, locale: created.locale, changeset: created.changeset });
      onBusy?.(false);
      onCreated(entry, created.type, created.changeset, created.missingLanguages);
    } catch (err) {
      setError(err);
      setBusy(false);
      onBusy?.(false);
    }
  };

  return (
    <form
      className="create-step"
      data-testid="create-step"
      onSubmit={(e) => {
        e.preventDefault();
        if (!busy && (locked || (!needsParent && !slugInvalid && !needsLanguage))) void create();
      }}
    >
      <fieldset className="create-fields" disabled={locked}>
        {types.length > 1 ? (
          <SelectField label={t("picker.create.type")} value={type.key} onChange={setTypeKey} options={types.map((ty) => ({ id: ty.key, label: typeLabel(model, ty.key) }))} />
        ) : (
          <p className="muted">{t("picker.create.of", { type: typeLabel(model, type.key) })}</p>
        )}
        {target.ask && entrySite !== null ? (
          <SelectField
            label={t("picker.create.site")}
            value={entrySite}
            onChange={(value) => {
              setPickedSite(value);
              setChosenLanguages(null);
              setError(null);
            }}
            options={target.possibleSites.map((id) => ({ id, label: siteLabelOf(sites, id, i18n.lang) }))}
          />
        ) : null}
        {fixedLanguages !== undefined && fixedLanguages.length > 0 ? (
          <p className="field-hint" data-testid="create-languages">
            {t("picker.create.getsLanguages", { languages: i18n.list(fixedLanguages.map((l) => i18n.languageName(l, true))) })}
          </p>
        ) : null}
        {ownLanguages && siteLocales.length > 0 ? (
          <fieldset className="create-languages" data-testid="create-languages">
            <legend className="field-label">{t("picker.create.languages")}</legend>
            {siteLocales.map((l) => (
              <CheckboxField
                key={l}
                isSelected={pickedLanguages.includes(l)}
                onChange={(on) => {
                  setChosenLanguages(on ? [...pickedLanguages.filter((x) => x !== l), l] : pickedLanguages.filter((x) => x !== l));
                  setError(null);
                }}
              >
                {i18n.languageName(l)}
              </CheckboxField>
            ))}
            {needsLanguage ? (
              <p className="field-local-error" role="alert">
                {t("picker.create.chooseLanguage")}
              </p>
            ) : null}
          </fieldset>
        ) : null}
        {titleDef ? <TextInputField autoFocus label={fieldLabel(model, { type: type.key }, titleDef)} value={title} onChange={setTitle} /> : null}
        {slugDef ? (
          <TextInputField label={t("field.slug")} value={slugValue} onChange={(v) => setSlug(v)} {...(slugInvalid ? { errorMessage: t("editor.slug.invalid") } : {})} />
        ) : null}
        {fixed ? (
          <p className="muted" data-testid="create-fixed-parent">
            {t("picker.create.under", { parent: fixed.label })}
          </p>
        ) : type.tree ? (
          <ParentPicker parentTypes={parentTypes} rootAllowed={rootAllowed} under={only} value={parent} onChange={setParent} disabled={locked} scope={{ ...form, site: entrySite }} />
        ) : null}
      </fieldset>
      {joins !== null ? (
        <Notice tone="warning" testId="joins-sent">
          <p>{t("picker.create.joinsSent", { changeset: changesetTitle(joins, i18n) })}</p>
        </Notice>
      ) : (
        <p className="muted">{(into === null ? form.changeset : into.changeset) ? t("picker.create.whereChangeset") : t("picker.create.whereShared")}</p>
      )}
      {locked ? <p className="muted">{t("picker.create.made")}</p> : null}
      {error ? <ProblemNotice problem={describeAdding(error, i18n)} /> : null}
      <div className="dialog-actions">
        {locked ? null : <Button onPress={onBack} isDisabled={busy}>{t("picker.create.back")}</Button>}
        <Button ref={submitButton} type="submit" variant="primary" isPending={busy} isDisabled={!locked && (needsParent || slugInvalid || needsLanguage)}>
          {locked ? t("picker.create.openMade") : t("picker.create.confirm")}
        </Button>
      </div>
    </form>
  );
}
