// Forms for the editor's stories: a scratch entry of a one-off type open as the entry editor opens one (EditorSession,
// useFormValue, FormContext), for the dialogs and panels that need an open form, and one field kind in its four states
// (empty, filled, invalid with a problem the core named, read-only), each a top field of the scratch type. Writes go to
// the fake host, which takes them. Never imported by the app.
import { useMemo, useState, useSyncExternalStore, type ReactNode } from "react";
import { useApp } from "../src/app.js";
import type { FormClaims } from "../src/editor/claims.js";
import { FormContext } from "../src/editor/context.js";
import { FormSections } from "../src/editor/Form.js";
import { EditorSession, type EditorTarget, type Entry, type PlacedProblem } from "../src/editor/session.js";
import { FormSaving } from "../src/editor/saving.js";
import { sessionOptions, useFormValue } from "../src/editor/useFormValue.js";
import { useI18n } from "../src/i18n/i18n.js";
import type { JsonValue } from "@aronia-cms/client";
import { type JsonObject } from "../src/model/diff.js";
import { readForm, type FormModel, type TypeDef } from "../src/model/form.js";
import { applyAsPatch, getAt, type Change, type ListOp } from "../src/model/patch.js";
import { leaseAnswer } from "./live.js";
import type { Answer, Call, Handler, Json } from "./fakeHost.js";
import { libraryHost } from "./fixtures.js";

const BASE = "/api/authoring/v1";
export const SAMPLE_ID = "0195f3b0-0000-7000-8000-0000000005a1";

/** A write that needs all of the form, where nobody else is in it. */
export const atOnce: FormClaims["withWhole"] = async (action) => {
  await action();
  return { done: true };
};

/** A scratch entry of a one-off type ("sample"), open in a form as the entry editor opens one. */
export interface Scratch {
  /** The type's fields, as the manifest has them. */
  fields: Json[];
  /** The draft's values. */
  values: { [key: string]: Json };
  /** Other types, objects and enums the fields name. */
  types?: Json[];
  objects?: Json[];
  enums?: Json[];
  /** The type has variants (the form is the `en` one unless `locale` says otherwise). */
  localized?: boolean;
  /** The locale the form is open in (default `en`). */
  locale?: string;
  /** The form is read-only. */
  readOnly?: boolean;
  /** The type is laid out in write mode. */
  writeMode?: boolean;
  /** Overrides of the entry's sys (its markers in `conflicts`, its status). */
  sys?: { [key: string]: Json };
  /** Problems a check found, by top field. */
  checked?: readonly { field: string; message: string }[];
  changeset?: string | null;
  /** Fields someone else has. */
  claims?: FormClaims["claims"];
  /** What the preview's page is told as the form changes (on-page editing's patch). */
  patchPage?: (path: string, previous: string, value: string) => void;
  /** Other languages of the entry, in the site's order, and what they hold (for matched lists' hints and questions). */
  otherLanguages?: string[];
  otherValues?: { [locale: string]: JsonObject };
  /** Translation mode's other locale and what it holds. */
  translation?: { locale: string; fields: JsonObject; loading?: boolean };
}

/** What a story inside the scratch form gets: the open form's parts. */
export interface ScratchView {
  session: EditorSession;
  model: FormModel;
  type: TypeDef;
  target: EditorTarget;
}

function manifestOfScratch(scratch: Scratch): Json {
  return {
    types: [{ key: "sample", kind: "entry", name: "Sample", label: "Sample", titleField: null, localized: scratch.localized ?? false, ...(scratch.writeMode ? { writeMode: true } : {}), fields: scratch.fields }, ...(scratch.types ?? [])],
    objects: scratch.objects ?? [],
    enums: scratch.enums ?? [],
    labels: {},
  };
}

function scratchEntry(scratch: Scratch): Entry {
  const entry: Json = {
    id: SAMPLE_ID,
    type: "sample",
    locale: scratch.localized ? (scratch.locale ?? "en") : null,
    sys: {
      site: "main",
      version: null,
      revision: 1,
      status: "changed",
      title: "Garden talk in April",
      url: null,
      locales: scratch.localized ? ["en", "nb"] : [],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: "2026-11-02T08:00:00Z",
      firstPublishedAt: "2026-11-02T08:00:00Z",
      parent: null,
      leases: [],
      ...scratch.sys,
    },
    fields: scratch.values,
  };
  return entry as unknown as Entry;
}

/** The scratch entry open in a form: its context around what `children` renders (by default the form's fields). */
export function ScratchForm({ scratch, children }: { scratch: Scratch; children?: (view: ScratchView) => ReactNode }) {
  const i18n = useI18n();
  const { api } = useApp();
  const model = useMemo(() => readForm(manifestOfScratch(scratch) as Parameters<typeof readForm>[0], i18n.lang), [scratch, i18n.lang]);
  const type = model.types.get("sample")!;
  const target: EditorTarget = useMemo(() => ({ entry: SAMPLE_ID, locale: scratch.localized ? (scratch.locale ?? "en") : null, changeset: scratch.changeset ?? null }), [scratch]);
  const [session] = useState(() => new EditorSession(api, target, scratchEntry(scratch), sessionOptions(model, type)));
  const [saving] = useState(() => new FormSaving(api, { session, model, type }));
  useSyncExternalStore(session.subscribe, session.getVersion, session.getVersion);
  const checked: PlacedProblem[] = (scratch.checked ?? []).map((c) => ({ path: c.field, warning: { code: "invalid", path: `/fields/${c.field}`, message: c.message } }));
  const otherValues = useMemo(() => new Map(Object.entries(scratch.otherValues ?? {})), [scratch]);
  const translation = useMemo(
    () =>
      scratch.translation
        ? {
            locale: scratch.translation.locale,
            language: i18n.languageName(scratch.translation.locale),
            loading: scratch.translation.loading ?? false,
            valueAt: (path: string) => getAt(scratch.translation!.fields, path, session.buffer.shape),
          }
        : null,
    [scratch.translation, session, i18n],
  );
  const ctx = useFormValue({
    session,
    saving,
    model,
    type,
    target,
    readOnly: scratch.readOnly ?? false,
    hold: scratch.claims ? { claims: scratch.claims, takeOver: async () => undefined, withWhole: atOnce } : null,
    announce: () => undefined,
    translation,
    checked,
    otherLanguages: scratch.otherLanguages ?? [],
    otherValues,
    readOtherValues: async () => otherValues,
    ...(scratch.patchPage ? { patchPage: scratch.patchPage } : {}),
  });
  return (
    <FormContext.Provider value={ctx}>
      {children ? (
        children({ session, model, type, target })
      ) : (
        <form className="editor-form story-form" aria-label="Sample" onSubmit={(e) => e.preventDefault()}>
          <FormSections fields={type.fields} owner={{ type: "sample" }} />
        </form>
      )}
    </FormContext.Provider>
  );
}

/**
 * The library's host, plus what a scratch form writes: entries.update applies the patch to the scratch entry (as the
 * core would, without its rules) and answers it one revision on; its lease is held. `more` answers first.
 */
export function formHost(scratch: Scratch, more?: Handler): Handler {
  const library = libraryHost();
  const entry = scratchEntry(scratch) as unknown as { sys: { [key: string]: Json }; fields: JsonObject };
  let fields: JsonObject = entry.fields;
  let revision = 1;
  let versionCount = 0;
  return async (call: Call): Promise<Answer> => {
    const answer = more ? await more(call) : undefined;
    if (answer) return answer;
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/entries/${SAMPLE_ID}` && call.method === "PATCH") {
      const body = (call.body ?? {}) as { set?: { [path: string]: JsonValue }; unset?: string[]; ops?: ListOp[]; restoreTexts?: { [locale: string]: string | null } };
      const before = JSON.parse(JSON.stringify(fields)) as JsonObject;
      const changes: Change[] = [
        ...Object.entries(body.set ?? {}).map(([at, value]): Change => ({ kind: "set", path: at, value, base: undefined })),
        ...(body.unset ?? []).map((at): Change => ({ kind: "unset", path: at, value: null, base: undefined })),
        ...(body.ops ?? []).map((op): Change => ({ kind: "op", op })),
      ];
      fields = applyAsPatch(fields, changes);
      revision++;
      const changedFields = Object.keys(fields).filter((key) => JSON.stringify(before[key]) !== JSON.stringify(fields[key]));
      const others = scratch.otherLanguages ?? [];
      const restoreTexts: { [locale: string]: string | null } = {};
      for (const locale of others) restoreTexts[locale] = changedFields.length > 0 ? `version-${locale}-${++versionCount}` : null;
      const otherLocales = others.map((locale) => ({ locale, revision, changedFields }));
      return {
        status: 200,
        body: {
          entry: { ...entry, sys: { ...entry.sys, revision }, fields },
          draft: null,
          warnings: [],
          otherLocales,
          undo: { operation: "entries.update", input: { entry: SAMPLE_ID, locale: scratch.locale ?? "en", restoreTexts, undoneRevision: revision } },
          unchanged: false,
        } as unknown as Json,
      };
    }
    if (path === `${BASE}/entries/${SAMPLE_ID}` && call.method === "GET") return { status: 200, body: { ...entry, sys: { ...entry.sys, revision }, fields } as unknown as Json };
    if (/\/leases(\/release)?$/.test(path)) return { status: 200, body: leaseAnswer(SAMPLE_ID, call) };
    if (path.endsWith("/events")) return { status: 200, body: { items: [], next: null } };
    return library(call);
  };
}

export type FieldState = "empty" | "filled" | "invalid" | "readOnly";
const STATES: readonly FieldState[] = ["empty", "filled", "invalid", "readOnly"];
const NAMES: Record<FieldState, string> = { empty: "empty", filled: "filled", invalid: "invalid", readOnly: "read-only" };

export interface FieldStatesProps {
  /** The field's definition as the manifest has it (without its key and label). */
  field: { [key: string]: Json };
  /** Its label (each state's row adds the state). */
  label: string;
  /** A value it holds when filled (invalid and read-only show it too). */
  value: Json;
  /** The core's message for the invalid one. */
  problem: string;
  /** Other types, objects and enums the field names. */
  types?: Json[];
  objects?: Json[];
  enums?: Json[];
}

function keyOf(state: FieldState): string {
  return `value${state[0]!.toUpperCase()}${state.slice(1)}`;
}

/** The four states as a scratch entry: a field per state (the read-only one marked so in the model). */
export function statesScratch({ field, label, value, problem, types, objects, enums }: FieldStatesProps): Scratch {
  const values: { [key: string]: Json } = {};
  for (const state of STATES) if (state !== "empty") values[keyOf(state)] = value;
  return {
    fields: STATES.map((state) => ({ ...field, key: keyOf(state), label: `${label} (${NAMES[state]})`, ...(state === "readOnly" ? { readOnly: true } : {}) })),
    values,
    checked: [{ field: keyOf("invalid"), message: problem }],
    ...(types ? { types } : {}),
    ...(objects ? { objects } : {}),
    ...(enums ? { enums } : {}),
  };
}

/** One kind of field in its four states, in one open form. */
export function FieldStates(props: FieldStatesProps) {
  const [scratch] = useState(() => statesScratch(props));
  return <ScratchForm scratch={scratch} />;
}

/** The host a FieldStates story needs. */
export function statesHost(props: FieldStatesProps, more?: Handler): Handler {
  return formHost(statesScratch(props), more);
}
