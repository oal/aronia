// What every open form shares (FormContextValue), built once for the entry editor's page and for a form in a dialog
// (the picker's Create new): the values as the session shows them, setting a value (the slug following the title while
// it is generated), the core's problems on their fields, conflicts, held changes, conflict markers and their
// resolution, translation mode's other locale, and the editor registry. Holds no rule.
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useAccess, useAdminClient, useApp } from "../app.js";
import { registryForExtensions } from "../extensions/select.js";
import { shapeOf, type FieldDef, type FieldOwner, type FormModel, type TypeDef } from "../model/form.js";
import { getAt, isWithin, reachable, topOf, type ListOp } from "../model/patch.js";
import { errorText } from "../api.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { useI18n } from "../i18n/i18n.js";
import { pointerLabel, pointerToPath } from "../model/problems.js";
import { readOnlyFieldsOf, rightsFor, writesMatchedItems } from "../model/rights.js";
import { slugify } from "../model/slug.js";
import type { JsonObject } from "../model/diff.js";
import { EMPTY_OTHER_VALUES } from "../model/matched.js";
import { builtInEditors } from "./builtins.js";
import { NO_CLAIMS, type FormClaims } from "./claims.js";
import type { ChangedFields, EntryTitle, FormContextValue, OrderHeld, TranslationView, UploadedBlob } from "./context.js";
import { FieldRow } from "./Form.js";
import { namesOf } from "./lease.js";
import type { Appearance, EditorRegistry } from "./registry.js";
import type { FormSaving } from "./saving.js";
import type { EditorSession, EditorTarget, PlacedProblem, Warning } from "./session.js";

/** A text standing for every warning on every field: equal only when the same warnings show at the same paths. */
function problemsKey(byPath: ReadonlyMap<string, readonly Warning[]>): string {
  if (byPath.size === 0) return "";
  return [...byPath].map(([path, list]) => `${path}\u001d${list.map((w) => `${w.code}\u001f${w.message}`).join("\u001e")}`).join("\u001c");
}

const EMPTY_LANGUAGES: readonly string[] = [];

let registry: EditorRegistry | null = null;

/** The built-in editors (made on first use: the registry's modules and this one import each other). */
export function editorRegistry(): EditorRegistry {
  registry ??= builtInEditors();
  return registry;
}

export function useFormValue({
  session,
  saving,
  model,
  type,
  target,
  readOnly,
  hold = null,
  takenBy = null,
  announce,
  translation = null,
  sharedHint = false,
  otherLanguages = EMPTY_LANGUAGES,
  otherValues = EMPTY_OTHER_VALUES,
  readOtherValues,
  onMatchedRemoved,
  checked = [],
  changed = null,
  patchPage,
  syncPage,
  goTo,
  onPage = null,
}: {
  session: EditorSession;
  saving: FormSaving;
  model: FormModel;
  type: TypeDef;
  target: EditorTarget;
  readOnly: boolean;
  /** Who has which of its fields; without it (a story) none is claimed. */
  hold?: Pick<FormClaims, "claims" | "takeOver" | "withWhole"> | null;
  takenBy?: string | null;
  announce: (message: string) => void;
  translation?: TranslationView | null;
  /** The entry is shown in a language other than its site's first (see FormContextValue.sharedHint). */
  sharedHint?: boolean;
  /** The entry's other languages, in the site's order, and what they hold. */
  otherLanguages?: readonly string[];
  otherValues?: ReadonlyMap<string, JsonObject>;
  readOtherValues?: () => Promise<ReadonlyMap<string, JsonObject>>;
  onMatchedRemoved?: (name: string) => void;
  /** Problems a check (the problems panel) found here, shown on their fields beside the last write's warnings. */
  checked?: readonly PlacedProblem[];
  /** Top fields changed in the working changeset, marked on their rows. */
  changed?: ChangedFields | null;
  /** The preview pane's page following a plain text field as the editor types (M17-B), when there is a pane. */
  patchPage?: (path: string, previous: string, value: string) => void;
  /** The page set back to the form's value of a plain text field (see FormContextValue.syncPage). */
  syncPage?: (path: string, value: string) => void;
  /** Goes to a field (see FormContextValue.goTo). */
  goTo?: (path: string) => void;
  /** The field the page is editing in place (M17-C). */
  onPage?: string | null;
}): FormContextValue {
  const { api, upload, config } = useApp();
  const i18n = useI18n();
  const { t } = i18n;
  const access = useAccess();
  const titles = useRef(new Map<string, EntryTitle>());
  const titlesApi = useMemo(
    () => ({
      get: (id: string) => titles.current.get(id),
      remember: (id: string, title: EntryTitle) => {
        titles.current.set(id, title);
      },
    }),
    [],
  );
  const values = session.values;
  const sys = session.sys;
  const titleField = type.titleField;
  const slugField = type.fields.find((f) => f.kind === "slug")?.key ?? null;
  const slugAuto = slugAutoOf(values, sys.firstPublishedAt, titleField, slugField);

  const set = useCallback(
    (path: string, value: JsonValue, unset = false) => {
      // What the slug was following is read now, not when the row last rendered.
      const auto = slugAutoOf(session.values, session.sys.firstPublishedAt, titleField, slugField);
      if (path === titleField && auto && slugField && typeof value === "string") {
        // The title and the slug it writes are one change: one render, one autosave timer.
        session.setMany([
          { path, value, unset },
          { path: slugField, value: slugify(value) },
        ]);
      } else session.set(path, value, unset);
    },
    [session, titleField, slugField],
  );

  // Its fields are claimed one by one, so moving an item asks for the whole part first.
  const adminClient = useAdminClient();
  const claims = hold?.claims ?? NO_CLAIMS;
  const [orderHeld, setOrderHeld] = useState<OrderHeld | null>(null);
  const latest = useRef({ hold, i18n, adminClient });
  latest.current = { hold, i18n, adminClient };
  const takeOverField = useCallback((field: string) => void latest.current.hold?.takeOver(field), []);
  const reorder = useCallback(
    (op: ListOp, done: () => void) => {
      const move = (takeOver: boolean) => {
        const act = () => {
          setOrderHeld(null);
          session.op(op);
          done();
        };
        const { hold: now } = latest.current;
        if (now === null) return act();
        void now.withWhole(act, takeOver).then((result) => {
          if (result.done) return;
          const words = latest.current;
          setOrderHeld({ path: op.path, names: namesOf(result.others, words.i18n, words.adminClient), takeOver: () => move(true) });
          // Their fields show whose they are.
          void session.reread();
        });
      };
      move(false);
    },
    [session],
  );
  // They are done: the item can be moved.
  useEffect(() => {
    if (claims.size === 0) setOrderHeld(null);
  }, [claims]);

  const valueAt = useCallback((path: string): JsonValue | undefined => getAt(session.values, path, session.buffer.shape), [session]);
  const relativeProblemPath = (base: string, path: string): string => {
    if (path === base) return "";
    if (path.startsWith(`${base}.`)) return path.slice(base.length + 1);
    if (path.startsWith(`${base}[`)) return path.slice(base.length);
    return path;
  };
  const savedAt = useCallback((path: string): JsonValue | undefined => getAt(session.buffer.server, path, session.buffer.shape), [session]);
  const canUndoAt = useCallback((path: string): boolean => session.canUndoAt(path), [session]);

  // Problems on fields: the last write's warnings, and what the last check found in this locale.
  const fieldProblems = useMemo(() => {
    const byPath = new Map<string, Warning[]>();
    const add = ({ path, warning: w }: PlacedProblem, said: (x: Warning) => boolean) => {
      // What was in an item taken out since is gone with it.
      if (!reachable(values, path, session.buffer.shape)) return;
      const list = byPath.get(path) ?? [];
      if (!list.some((x) => x.message === w.message || said(x))) list.push(w);
      byPath.set(path, list);
    };
    // One answer may have several for a place (two references of a list, a list's own and how many more items).
    for (const p of session.placedWarnings) {
      if (p.warning.code === "languagesEntered" || p.warning.code === "textsLost" || p.warning.code === "textsKept" || p.warning.code === "textsNotRestored") continue;
      const label = pointerLabel(model, type, session.buffer.server, p.warning.path, builtInLabel(t));
      add({ ...p, warning: { ...p.warning, message: errorText(p.warning, i18n, label) } }, () => false);
    }
    // The write's warning and the check's problem for the same reason say the same thing: show it once.
    const written = new Set([...byPath.values()].flat());
    for (const p of checked) add(p, (x) => written.has(x) && x.code === p.warning.code);
    return byPath;
  }, [session.placedWarnings, checked, session, values, model, type, i18n, t]);

  const services = useMemo(
    () => ({
      upload: async (file: File): Promise<UploadedBlob> => {
        const { blob } = await upload(file);
        return { sha256: blob.sha256, name: blob.name, mediaType: blob.mediaType, width: blob.width, height: blob.height, size: blob.size };
      },
    }),
    [upload],
  );

  const renderField = useCallback(
    (field: FieldDef, owner: FieldOwner, path: string, options?: { depth?: number; appearance?: Appearance; quiet?: boolean }): ReactNode => (
      <FieldRow field={field} owner={owner} path={path} depth={options?.depth ?? 0} {...(options?.appearance ? { appearance: options.appearance } : {})} quiet={options?.quiet ?? false} />
    ),
    [],
  );

  const localizedTop = useMemo(() => new Set(type.fields.filter((f) => f.localized).map((f) => f.key)), [type]);
  const matchedTop = useMemo(() => new Set(type.fields.filter((f) => f.matched).map((f) => f.key)), [type]);
  const isMatchedList = useCallback((path: string) => matchedTop.has(topOf(path)), [matchedTop]);
  const mayChangeItems = useMemo(
    () => writesMatchedItems(rightsFor(access.data, sys.site, type.key, sys.rights)),
    [access.data, sys.site, type.key, sys.rights],
  );
  const readOthers = useCallback(() => (readOtherValues ? readOtherValues() : Promise.resolve(otherValues)), [readOtherValues, otherValues]);

  // Fields whose permission the actor lacks: kept while the access and the entry are the same, so a row's memo compare
  // sees the same set.
  const readOnlyFields = useMemo(
    () => readOnlyFieldsOf(access.data, type, sys.site, sys.rights),
    [access.data, type, sys.site, sys.rights],
  );

  // What a memoised row compares besides its own value. Problems and conflicts are made text so any change changes it;
  // the rest are the identities the session replaces when they change.
  const problems = problemsKey(fieldProblems);
  const conflicts =
    session.buffer.conflicts.size === 0
      ? ""
      : JSON.stringify(session.conflictList().map((c) => [c.path, c.mine, c.theirs ?? null, c.typed !== undefined, c.gone === true, c.unset === true, c.by ?? null]));

  const resolveMarker = useCallback(
    async (field: string, take: "mine" | "theirs") => {
      await session.serverWrite(async (baseRevision) => {
        const result = await api.call("drafts.resolveConflicts", {
          entry: target.entry,
          locale: target.locale,
          ...(target.changeset ? { changeset: target.changeset } : {}),
          resolutions: [{ field, take }],
          baseRevision,
        });
        session.decided.add(field);
        return result;
      });
    },
    [api, session, target.entry, target.locale, target.changeset],
  );

  const patchPageRef = useRef(patchPage);
  patchPageRef.current = patchPage;
  const syncPageRef = useRef(syncPage);
  syncPageRef.current = syncPage;
  const goToRef = useRef(goTo);
  goToRef.current = goTo;
  const patchPageStable = useCallback((path: string, previous: string, value: string) => patchPageRef.current?.(path, previous, value), []);
  const goToStable = useCallback((path: string) => goToRef.current?.(path), []);
  const syncPageStable = useCallback((path: string, value: string) => syncPageRef.current?.(path, value), []);
  const hasPatchPage = patchPage !== undefined;
  const hasGoTo = goTo !== undefined;
  const hasSyncPage = syncPage !== undefined;

  // One context object while the form's shared state is the same: a key press changes no shared state, so context
  // consumers aren't rendered; each row's own subscription brings its value. When shared state does change, the new
  // object renders every consumer again.
  return useMemo((): FormContextValue => ({
    model,
    session,
    saving,
    registry: registryForExtensions(editorRegistry(), config.extensions),
    entryType: type.key,
    site: sys.site,
    locale: target.locale,
    changeset: target.changeset,
    localized: type.localized,
    sharedHint: type.localized && sharedHint,
    readOnly,
    mayChangeItems,
    isMatchedList,
    otherLanguages,
    otherValues,
    readOtherValues: readOthers,
    onMatchedRemoved,
    takenBy,
    goesOn: session.goesOn,
    claims,
    takeOverField,
    readOnlyFields,
    valueAt,
    savedAt,
    canUndoAt,
    set,
    op: (op) => session.op(op),
    reorder,
    orderHeld,
    flush: () => void session.flush(),
    slugAuto,
    services,
    warningsAt: (path) => fieldProblems.get(path) ?? [],
    problemsAt: (path) =>
      [...fieldProblems].flatMap(([at, warnings]) =>
        isWithin(at, path) ? warnings.map((warning) => ({ path: relativeProblemPath(path, at), warning })) : [],
      ),
    hasProblems: (path) => [...fieldProblems.keys()].some((at) => isWithin(at, path)),
    conflictAt: (path) => session.conflictAt(path),
    heldAt: (path) => session.heldAt(path),
    renderField,
    titles: titlesApi,
    announce,
    changed,
    isLocalized: (path) => type.localized && localizedTop.has(topOf(path)),
    translation,
    markerAt: (field) => session.markers.find((m) => m.field === field && (m.locale === null || target.locale === null || m.locale === target.locale)),
    resolveMarker,
    ...(hasPatchPage ? { patchPage: patchPageStable } : {}),
    ...(hasGoTo ? { goTo: goToStable } : {}),
    ...(hasSyncPage ? { syncPage: syncPageStable } : {}),
    onPage,
    reactive: { problems, conflicts, held: session.buffer.held, markers: session.markers, sys, otherValues },
  }), [
    model,
    config.extensions,
    session,
    saving,
    type,
    sys,
    target.locale,
    target.changeset,
    sharedHint,
    readOnly,
    mayChangeItems,
    isMatchedList,
    otherLanguages,
    otherValues,
    readOthers,
    takenBy,
    session.goesOn,
    claims,
    takeOverField,
    reorder,
    orderHeld,
    readOnlyFields,
    valueAt,
    savedAt,
    canUndoAt,
    set,
    slugAuto,
    services,
    announce,
    changed,
    translation,
    onPage,
    patchPageStable,
    syncPageStable,
    goToStable,
    hasGoTo,
    hasPatchPage,
    hasSyncPage,
    resolveMarker,
    renderField,
    titlesApi,
    localizedTop,
    problems,
    conflicts,
    session.buffer.held,
    session.markers,
  ]);
}

/** Whether the slug still follows the title (a new entry, its slug not edited by hand). */
function slugAutoOf(values: { [key: string]: JsonValue | undefined }, firstPublishedAt: string | null, titleField: string | null, slugField: string | null): boolean {
  if (slugField === null || firstPublishedAt !== null) return false;
  const slugValue = values[slugField];
  return typeof slugValue !== "string" || slugValue.length === 0 || (titleField !== null && typeof values[titleField] === "string" && slugValue === slugify(values[titleField] as string));
}
/** The session options a form of this type needs: its shape (single components) and where problems' pointers land. */
export function sessionOptions(model: FormModel, type: TypeDef) {
  return {
    shape: shapeOf(model, type.key),
    locate: (pointer: string, values: Parameters<typeof pointerToPath>[2]) => pointerToPath(model, type.fields, values, pointer),
  };
}
