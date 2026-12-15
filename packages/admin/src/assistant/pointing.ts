// Pointing for the assistant (M22-C, docs/spec/13-admin.md#the-assistant-m22, 08-agents.md#context-from-the-admin): a
// page with a preview (the full-screen preview, the editor's pane) offers the panel a pointer; the panel's Point turns
// it on (`aronia:point` through the preview channel, M22-A), and the region the person then clicks on the page comes
// back as the pointed element. The next turn's context carries only where it is (its entry, locale, field path and the
// layer shown): the host reads the value, as the person's assistant, and decides what of it the model gets. The chip
// names the field (its label from the model) and the entry (its title, from the page's editor session when it is that
// entry, else `entries.get`); a page's own session is saved before the turn, so what is typed is what the host reads.
// Holds no rule.
import type { JsonValue } from "@aronia-cms/client";
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useRef, useState } from "react";
import { useApp } from "../app.js";
import { isObject, type JsonObject } from "../model/diff.js";
import { fieldLabel, readForm, type FieldDef, type FieldOwner, type FormModel, type TypeDef } from "../model/form.js";
import { formatPath, parsePath } from "../model/patch.js";
import { titleOf } from "../model/title.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { useI18n } from "../i18n/i18n.js";
import type { FocusRequest, PreviewChannel } from "../editor/preview/link.js";
import { useAssistantIfAny } from "./AssistantProvider.js";

/** What the person pointed at, as the panel shows it; the next turn's context carries its reference only. */
export interface Pointed {
  entry: string;
  locale: string | null;
  /** The field's path in the entry (`heading`, `sections[k:7Hq2].headline`). */
  path: string;
  /** The field's label in the admin's language (the last step's field), or null when the model doesn't know the path. */
  field: string | null;
  /** The entry's title, for the chip. */
  title: string | null;
  /** The layer the page showed (a changeset, or null for the shared drafts): where the host reads the value. */
  changeset: string | null;
  /** Saves what is typed in the page's own session for that entry, before the turn (not sent): false when it didn't all save. */
  flush?: () => Promise<boolean>;
}

/** What a page with a preview offers the panel: whether its page can be pointed at, whether it points now, and the switch. */
export interface Pointer {
  /** The overlay in the page names `point` (07: features). */
  can: boolean;
  pointing: boolean;
  start: () => void;
  stop: () => void;
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** Whether the overlay's region is one the host can read: an entry's id and a field path in the patch paths' form. */
export function pointable(focus: FocusRequest): boolean {
  if (!UUID.test(focus.entry) || focus.path.length === 0 || focus.path.length > 300) return false;
  const steps = parsePath(focus.path);
  return steps.length > 0 && "field" in steps[0]! && formatPath(steps) === focus.path;
}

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

/** The pointed element as the turn's context carries it (08: `pointed`): where, never what. */
export function pointedContext(pointed: Pointed): JsonObject {
  return { entry: pointed.entry, locale: pointed.locale, path: pointed.path, changeset: pointed.changeset };
}

/** What a page's own editor session gives a pointer at its entry. */
export interface PointedSession {
  type: string;
  values: JsonObject;
  title: string | null;
  /** Saves what is typed; false when something stays unsaved (refused, in conflict, or not written). */
  flush: () => Promise<boolean>;
}

export interface PointingOptions {
  channel: PreviewChannel;
  /** The frame's overlay is listening (it said `aronia:ready`): `channel.has("point")` is known then. */
  ready: boolean;
  /** The page shown, so a new page's features are read again. */
  showing: string | null;
  /** The layer the page shows. */
  changeset: string | null;
  /** Whether the frame is on screen (the editor's narrow sheet hides it while closed): nothing is offered while it isn't. */
  visible?: boolean;
  /** The entry the page edits (its editor session's): its type, values and title for the chip, and its save. */
  sessionOf?: (entry: string, locale: string | null) => PointedSession | null;
}

/**
 * Offers the panel a pointer over the page's preview while the page is shown, and turns the region pointed at into the
 * assistant's pointed element. Returns what `usePreviewFrame` takes as `onPoint`.
 */
export function usePointing({ channel, ready, showing, changeset, sessionOf, visible = true }: PointingOptions): (focus: FocusRequest | null) => void {
  const assistant = useAssistantIfAny();
  const { api } = useApp();
  const queries = useQueryClient();
  const i18n = useI18n();
  const [pointing, setPointing] = useState(false);
  const setPointer = assistant?.setPointer;
  const setPointed = assistant?.setPointed;
  const pointedEpoch = assistant?.pointedEpoch;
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
    if (!visible) {
      channel.point(false);
      setPointing(false);
      setPointer(null);
      return;
    }
    setPointer({ can, pointing: pointing && can, start, stop });
  }, [setPointer, available, can, pointing, start, stop, showing, visible, channel]);
  useEffect(() => {
    if (!setPointer) return;
    return () => setPointer(null);
  }, [setPointer]);
  // Pointing ends with the page that offered it.
  useEffect(() => () => void channel.point(false), [channel]);
  const latest = useRef({ changeset, sessionOf, lang: i18n.lang });
  latest.current = { changeset, sessionOf, lang: i18n.lang };
  const asked = useRef(0);
  return useCallback(
    (focus: FocusRequest | null) => {
      setPointing(false);
      if (focus === null || !setPointed || !pointable(focus)) return;
      const turn = ++asked.current;
      const epoch = pointedEpoch?.() ?? 0;
      const { changeset: layer, sessionOf: own, lang } = latest.current;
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
        // Pointed again meanwhile, or a chip sent or removed since: this read is too late to show.
        if (turn !== asked.current || (pointedEpoch?.() ?? 0) !== epoch) return;
        const found = type ? fieldAtPath(model, type, values, focus.path) : null;
        const pointed: Pointed = {
          entry: focus.entry,
          locale,
          path: focus.path,
          field: found ? fieldLabel(model, found.owner, found.field, builtInLabel(i18n.t)) : null,
          title,
          changeset: layer,
          ...(kept ? { flush: kept.flush } : {}),
        };
        setPointed(pointed);
      })().catch(() => undefined);
    },
    [api, queries, setPointed, pointedEpoch, i18n.t],
  );
}
