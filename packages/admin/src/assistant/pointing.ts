// Pointing for the assistant (M22-C, docs/spec/13-admin.md#the-assistant-m22, 08-agents.md#context-from-the-admin): a
// page with a preview (the full-screen preview, the editor's pane) offers the panel a pointer; the panel's Point turns
// it on (`aronia:point` through the preview channel, M22-A), and the region the person then clicks on the page comes
// back as the pointed element: its entry, locale and field path, with the field's label, the entry's title and the
// field's current value (from the page's editor session when it is that entry, else `entries.get` at the layer). The
// value goes with the next turn's context as structured data, never an image, and is left out for a field the manifest
// marks `personalData` unless the host sends personal data. Holds no rule.
import type { JsonValue } from "@aronia-cms/client";
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useRef, useState } from "react";
import { useApp } from "../app.js";
import { isObject, type JsonObject } from "../model/diff.js";
import { fieldLabel, readForm, type FieldDef, type FieldOwner, type FormModel, type TypeDef } from "../model/form.js";
import { parsePath } from "../model/patch.js";
import { titleOf } from "../model/title.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { useI18n } from "../i18n/i18n.js";
import type { FocusRequest, PreviewChannel } from "../editor/preview/link.js";
import { useAssistantIfAny } from "./AssistantProvider.js";

/** What the person pointed at, as the panel shows it and the next turn's context carries it. */
export interface Pointed {
  entry: string;
  locale: string | null;
  /** The field's path in the entry (`heading`, `sections[k:7Hq2].headline`). */
  path: string;
  /** The field's label in the admin's language (the last step's field), or null when the model doesn't know the path. */
  field: string | null;
  /** The entry's title. */
  title: string | null;
  /** The field's value as structured data (undefined: none, or left out). */
  value?: JsonValue;
  /** The value was left out: the field holds personal data and the host doesn't send it. */
  withheld?: boolean;
  /** The layer it was read in (a changeset, or null for the shared drafts). */
  changeset: string | null;
}

/** What a page with a preview offers the panel: whether its page can be pointed at, whether it points now, and the switch. */
export interface Pointer {
  /** The overlay in the page names `point` (07: features). */
  can: boolean;
  pointing: boolean;
  start: () => void;
  stop: () => void;
}

/** A value longer than this (as JSON) isn't sent: the context has a limit of its own (16 000 characters, 08). */
export const MAX_POINTED_VALUE = 8_000;

/** The field a path names in an entry of `type`, its owner (for its label) and its value; null where the model doesn't follow. */
export function fieldAtPath(model: FormModel, type: string, fields: JsonObject, path: string): { field: FieldDef; owner: FieldOwner; value: JsonValue | undefined } | null {
  let scope: { fields: readonly FieldDef[]; owner: FieldOwner } | null = model.types.get(type) ? { fields: model.types.get(type)!.fields, owner: { type } } : null;
  let holder: JsonValue | undefined = fields;
  let last: { field: FieldDef; owner: FieldOwner; value: JsonValue | undefined } | null = null;
  for (const step of parsePath(path)) {
    if ("key" in step) {
      if (last === null || !Array.isArray(last.value)) return null;
      const item: JsonValue | undefined = last.value.find((i) => isObject(i) && i["key"] === step.key);
      if (!isObject(item)) return null;
      const def: FieldDef = last.field;
      if (def.kind === "objects") {
        const object = model.objects.get(def.object ?? "");
        scope = object ? { fields: object.fields, owner: { object: def.object ?? "", usedIn: null } } : null;
      } else {
        const itemType = typeof item["type"] === "string" ? model.types.get(item["type"]) : undefined;
        scope = itemType ? { fields: itemType.fields, owner: { type: itemType.key } } : null;
      }
      holder = isObject(item["fields"]) ? item["fields"] : undefined;
      last = null;
      continue;
    }
    if (last !== null) {
      // A step into a single object or component.
      const def: FieldDef = last.field;
      if (def.kind === "object") {
        const object = model.objects.get(def.object ?? "");
        scope = object ? { fields: object.fields, owner: { object: def.object ?? "", usedIn: null } } : null;
        holder = last.value;
      } else if (def.kind === "component" && isObject(last.value)) {
        const componentType: TypeDef | undefined = typeof last.value["type"] === "string" ? model.types.get(last.value["type"]) : undefined;
        scope = componentType ? { fields: componentType.fields, owner: { type: componentType.key } } : null;
        holder = last.value["fields"];
      } else return null;
    }
    if (scope === null || !isObject(holder)) return null;
    const field: FieldDef | undefined = scope.fields.find((f) => f.key === step.field);
    if (!field) return null;
    last = { field, owner: scope.owner, value: holder[step.field] };
  }
  return last;
}

/** The pointed element as the turn's context carries it (08: `pointed`). */
export function pointedContext(pointed: Pointed): JsonObject {
  const out: JsonObject = { entry: pointed.entry, locale: pointed.locale, path: pointed.path };
  if (pointed.field) out["field"] = pointed.field;
  if (pointed.title) out["title"] = pointed.title;
  if (pointed.withheld) out["withheld"] = true;
  else if (pointed.value !== undefined) {
    if (JSON.stringify(pointed.value).length <= MAX_POINTED_VALUE) out["value"] = pointed.value;
    else out["valueTooLong"] = true;
  }
  return out;
}

export interface PointingOptions {
  channel: PreviewChannel;
  /** The frame's overlay is listening (it said `aronia:ready`): `channel.has("point")` is known then. */
  ready: boolean;
  /** The page shown, so a new page's features are read again. */
  showing: string | null;
  /** The layer the page shows. */
  changeset: string | null;
  /** The fields of an entry the page edits (its editor session's), to read a pointed value from first. */
  valuesOf?: (entry: string, locale: string | null) => { type: string; values: JsonObject; title: string | null } | null;
}

/**
 * Offers the panel a pointer over the page's preview while the page is shown, and turns the region pointed at into the
 * assistant's pointed element. Returns what `usePreviewFrame` takes as `onPoint`.
 */
export function usePointing({ channel, ready, showing, changeset, valuesOf }: PointingOptions): (focus: FocusRequest | null) => void {
  const assistant = useAssistantIfAny();
  const { api } = useApp();
  const queries = useQueryClient();
  const i18n = useI18n();
  const [pointing, setPointing] = useState(false);
  const setPointer = assistant?.setPointer;
  const setPointed = assistant?.setPointed;
  const available = assistant?.available ?? false;
  const can = ready && channel.has("point");
  const start = useCallback(() => setPointing(channel.point(true)), [channel]);
  const stop = useCallback(() => {
    channel.point(false);
    setPointing(false);
  }, [channel]);
  // The page's state: the overlay may say another set of features on the next page.
  useEffect(() => {
    if (!setPointer || !available) return;
    setPointer({ can, pointing: pointing && can, start, stop });
  }, [setPointer, available, can, pointing, start, stop, showing]);
  useEffect(() => {
    if (!setPointer) return;
    return () => setPointer(null);
  }, [setPointer]);
  // Pointing ends with the page that offered it.
  useEffect(() => () => void channel.point(false), [channel]);
  const latest = useRef({ changeset, valuesOf, lang: i18n.lang, personal: assistant?.config?.personalData === true });
  latest.current = { changeset, valuesOf, lang: i18n.lang, personal: assistant?.config?.personalData === true };
  const asked = useRef(0);
  return useCallback(
    (focus: FocusRequest | null) => {
      setPointing(false);
      if (focus === null || !setPointed) return;
      const turn = ++asked.current;
      const { changeset: layer, valuesOf: own, lang, personal } = latest.current;
      const locale = focus.locale.length > 0 ? focus.locale : null;
      void (async () => {
        const schema = await queries.fetchQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
        const model = readForm(schema.manifest, lang);
        const kept = own?.(focus.entry, locale) ?? null;
        let type: string | null;
        let values: JsonObject;
        let title: string | null;
        if (kept) {
          type = kept.type;
          values = kept.values;
          title = kept.title;
        } else {
          const read = await api.call("entries.get", { entry: focus.entry, locale, changeset: layer }).catch(() => null);
          type = read?.type ?? null;
          values = read && isObject(read.fields as JsonValue) ? (read.fields as JsonObject) : {};
          const typeDef = type ? model.types.get(type) : undefined;
          const typed = typeDef ? titleOf(typeDef, values) : null;
          title = typed !== null && typed.trim().length > 0 ? typed : (read?.sys.title ?? null);
        }
        if (turn !== asked.current) return;
        const found = type ? fieldAtPath(model, type, values, focus.path) : null;
        const withheld = found?.field.personalData === true && !personal;
        const pointed: Pointed = {
          entry: focus.entry,
          locale,
          path: focus.path,
          field: found ? fieldLabel(model, found.owner, found.field, builtInLabel(i18n.t)) : null,
          title,
          changeset: layer,
          ...(withheld ? { withheld: true } : found && found.value !== undefined ? { value: found.value } : {}),
        };
        setPointed(pointed);
      })().catch(() => undefined);
    },
    [api, queries, setPointed, i18n.t],
  );
}
