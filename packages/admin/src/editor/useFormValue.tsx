// What every open form shares (FormContextValue), built once for the entry editor's page and for a form in a dialog
// (the picker's Create new): the values as the session shows them, setting a value (the slug following the title while
// it is generated), the core's problems on their fields, conflicts, held changes, conflict markers and their
// resolution, translation mode's other locale, and the editor registry. Holds no rule.
import { useCallback, useMemo, useRef, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useAccess, useApp } from "../app.js";
import { shapeOf, type FieldDef, type FieldOwner, type FormModel, type TypeDef } from "../model/form.js";
import { getAt, isWithin, topOf } from "../model/patch.js";
import { pointerToPath } from "../model/problems.js";
import { rightsFor, writesShared } from "../model/rights.js";
import { slugify } from "../model/slug.js";
import { builtInEditors } from "./builtins.js";
import type { ChangedFields, EntryTitle, FormContextValue, TranslationView, UploadedBlob } from "./context.js";
import { FieldRow } from "./Form.js";
import type { Appearance, EditorRegistry } from "./registry.js";
import type { EditorSession, EditorTarget, Warning } from "./session.js";

let registry: EditorRegistry | null = null;

/** The built-in editors (made on first use: the registry's modules and this one import each other). */
export function editorRegistry(): EditorRegistry {
  registry ??= builtInEditors();
  return registry;
}

/** A problem a check found, placed on a field of this locale's form. */
export interface PlacedProblem {
  path: string;
  warning: Warning;
}

export function useFormValue({
  session,
  model,
  type,
  target,
  readOnly,
  announce,
  translation = null,
  sharedHint = false,
  checked = [],
  changed = null,
  patchPage,
  syncPage,
  onPage = null,
}: {
  session: EditorSession;
  model: FormModel;
  type: TypeDef;
  target: EditorTarget;
  readOnly: boolean;
  announce: (message: string) => void;
  translation?: TranslationView | null;
  /** The entry is shown in a language other than its site's first (see FormContextValue.sharedHint). */
  sharedHint?: boolean;
  /** Problems a check (the problems panel) found here, shown on their fields beside the last write's warnings. */
  checked?: readonly PlacedProblem[];
  /** Top fields changed in the working changeset, marked on their rows. */
  changed?: ChangedFields | null;
  /** The preview pane's page following a plain text field as the editor types (M17-B), when there is a pane. */
  patchPage?: (path: string, previous: string, value: string) => void;
  /** The page set back to the form's value of a plain text field (see FormContextValue.syncPage). */
  syncPage?: (path: string, value: string) => void;
  /** The field the page is editing in place (M17-C). */
  onPage?: string | null;
}): FormContextValue {
  const { api, upload } = useApp();
  const access = useAccess();
  const titles = useRef(new Map<string, EntryTitle>());
  const values = session.values;
  const sys = session.sys;
  const titleField = type.titleField;
  const slugField = type.fields.find((f) => f.kind === "slug")?.key ?? null;
  const slugValue = slugField ? values[slugField] : undefined;
  const slugAuto =
    slugField !== null &&
    sys.firstPublishedAt === null &&
    (typeof slugValue !== "string" || slugValue.length === 0 || (titleField !== null && typeof values[titleField] === "string" && slugValue === slugify(values[titleField] as string)));

  const set = useCallback(
    (path: string, value: JsonValue, unset = false) => {
      session.set(path, value, unset);
      if (path === titleField && slugAuto && slugField && typeof value === "string") session.set(slugField, slugify(value));
    },
    [session, titleField, slugAuto, slugField],
  );

  // Problems on fields: the last write's warnings, and what the last check found in this locale.
  const fieldProblems = useMemo(() => {
    const byPath = new Map<string, Warning[]>();
    const add = (path: string | null, w: Warning, said: (x: Warning) => boolean) => {
      if (path === null) return;
      const list = byPath.get(path) ?? [];
      if (!list.some((x) => x.message === w.message || said(x))) list.push(w);
      byPath.set(path, list);
    };
    // One answer may have several for a place (two references of a list, a list's own and how many more items).
    for (const w of session.warnings) add(pointerToPath(model, type.fields, values, w.path), w, () => false);
    // The write's warning and the check's problem for the same reason say the same thing: show it once.
    const written = new Set([...byPath.values()].flat());
    for (const p of checked) add(p.path, p.warning, (x) => written.has(x) && x.code === p.warning.code);
    return byPath;
  }, [session.warnings, checked, model, type, values]);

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

  const resolveMarker = useCallback(
    async (field: string, take: "mine" | "theirs") => {
      await session.serverWrite((baseRevision) =>
        api.call("drafts.resolveConflicts", {
          entry: target.entry,
          locale: target.locale,
          ...(target.changeset ? { changeset: target.changeset } : {}),
          resolutions: [{ field, take }],
          baseRevision,
        }),
      );
    },
    [api, session, target.entry, target.locale, target.changeset],
  );

  return {
    model,
    session,
    registry: editorRegistry(),
    entryType: type.key,
    site: sys.site,
    locale: target.locale,
    changeset: target.changeset,
    localized: type.localized,
    sharedHint: type.localized && sharedHint,
    readOnly,
    readOnlyFields: new Set([
      ...(access.data?.sites.find((s) => s.site === sys.site)?.types.find((ty) => ty.type === type.key)?.readOnlyFields ?? []),
      // A grant limited to locales writes the variant, not the fields every locale shares.
      ...(type.localized && !writesShared(rightsFor(access.data, sys.site, type.key, sys.rights)) ? type.fields.filter((f) => !f.localized).map((f) => f.key) : []),
    ]),
    valueAt: (path) => getAt(values, path, session.buffer.shape),
    set,
    op: (op) => session.op(op),
    flush: () => void session.flush(),
    slugAuto,
    services,
    warningsAt: (path) => fieldProblems.get(path) ?? [],
    hasProblems: (path) => [...fieldProblems.keys()].some((at) => isWithin(at, path)),
    conflictAt: (path) => session.conflictAt(path),
    heldAt: (path) => session.heldAt(path),
    renderField,
    titles: {
      get: (id) => titles.current.get(id),
      remember: (id, title) => {
        titles.current.set(id, title);
      },
    },
    announce,
    changed,
    isLocalized: (path) => type.localized && localizedTop.has(topOf(path)),
    translation,
    markerAt: (field) => session.markers.find((m) => m.field === field && (m.locale === null || target.locale === null || m.locale === target.locale)),
    resolveMarker,
    ...(patchPage ? { patchPage } : {}),
    ...(syncPage ? { syncPage } : {}),
    onPage,
  };
}

/** The session options a form of this type needs: its shape (single components) and where problems' pointers land. */
export function sessionOptions(model: FormModel, type: TypeDef) {
  return {
    shape: shapeOf(model, type.key),
    locate: (pointer: string, values: Parameters<typeof pointerToPath>[2]) => pointerToPath(model, type.fields, values, pointer),
  };
}
