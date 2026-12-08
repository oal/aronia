// A component inside rich text (docs/spec/13-admin.md#rich-text): a TipTap node view at the top level of the document
// that draws its component type's form with the entry form's own field editors (nested fields, lists, references,
// assets). The rich-text field is written whole, so the component's form edits the node: a value set or a list operation
// at a path inside the component (`body[k:7Hq2].text`, the path a field of a component list item would have) becomes
// the node's new `fields`, one editor step (undoable with the rest of the field). A shared component shows the entry it
// comes from, read-only, and opens it. Moving (the drag handle, or Move up and Move down from the keyboard) keeps its key.
import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { NodeViewWrapper, type ReactNodeViewProps } from "@tiptap/react";
import { createContext, useContext, useMemo, useState } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useApp } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { Badge } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { isObject, type JsonObject } from "../../model/diff.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import { applyChanges, childPath, getAt, isWithin, itemPath, setAt, type ListOp, type Shape } from "../../model/patch.js";
import { FormContext, useForm, type FormContextValue } from "../context.js";
import { summaryOf, visible } from "../lists.js";
import { moveComponent, removeComponent } from "./commands.js";
import { RichIcon } from "./icons.js";
import type { ComponentAttrs } from "./schema.js";

/** What a rich-text field's node views need from the field around them. */
export interface RichTextFieldInfo {
  path: string;
  label: string;
  readOnly: boolean;
}

export const RichTextFieldContext = createContext<RichTextFieldInfo | null>(null);

/** The list a component's paths are read in: the component as the one item of a component list. */
const LIST = "items";

function shapeFor(model: FormModel): Shape {
  return {
    root: { type: "" },
    field: (scope, key) => {
      if ("type" in scope && scope.type === "") return key === LIST ? { kind: "components", object: null } : undefined;
      const fields = "type" in scope ? model.types.get(scope.type)?.fields : model.objects.get(scope.object)?.fields;
      const f = fields?.find((x) => x.key === key);
      return f ? { kind: f.kind, object: f.object } : undefined;
    },
  };
}

/**
 * The form context a component's fields get: values read from the node and written to it (as `fields`), at the paths a
 * component list item's fields have. Problems the core placed inside the component show on its fields; conflicts, held
 * changes and markers are the rich-text field's own.
 */
function useComponentForm(parent: FormContextValue, base: string, item: { key: string; type: string; fields: JsonObject }, write: (fields: JsonObject) => void, readOnly: boolean): FormContextValue {
  const shape = useMemo(() => shapeFor(parent.model), [parent.model]);
  const local: JsonObject = { [LIST]: [{ key: item.key, type: item.type, fields: item.fields }] };
  // `body[k:7Hq2].text` → `items[k:7Hq2].text`: the same path read against the one-item list.
  const toLocal = (path: string): string | null => (isWithin(path, itemPath(base, item.key)) ? LIST + path.slice(base.length) : null);
  const save = (next: JsonObject) => {
    const list = next[LIST];
    const updated = Array.isArray(list) && isObject(list[0]) && isObject(list[0]["fields"]) ? list[0]["fields"] : null;
    if (updated) write(updated);
  };
  return {
    ...parent,
    readOnly: parent.readOnly || readOnly,
    valueAt: (path) => {
      const at = toLocal(path);
      return at ? getAt(local, at, shape) : parent.valueAt(path);
    },
    set: (path: string, value: JsonValue) => {
      const at = toLocal(path);
      if (at) save(setAt(local, at, value, shape));
      else parent.set(path, value);
    },
    op: (op: ListOp) => {
      const at = toLocal(op.path);
      if (at) save(applyChanges(local, [{ kind: "op", op: { ...op, path: at } }], shape));
      else parent.op(op);
    },
    conflictAt: () => undefined,
    heldAt: () => [],
    markerAt: () => undefined,
    translation: null,
    isLocalized: () => false,
    slugAuto: false,
  };
}

/** Focus on a component's control after it was moved (its node view is drawn again in its new place). */
function refocus(root: HTMLElement | null, key: string, control: "up" | "down") {
  requestAnimationFrame(() => {
    const view = root?.querySelector(`[data-component-key="${CSS.escape(key)}"]`);
    const pressed = view?.querySelector<HTMLButtonElement>(`[data-move="${control}"]:not([disabled])`);
    (pressed ?? view?.querySelector<HTMLButtonElement>("[data-move]:not([disabled])"))?.focus();
  });
}

/** An entry's title as the form's layer has it (known to the form, else read once), or null while unknown or untitled. */
export function useEntryTitle(id: string | null): string | null {
  const { api } = useApp();
  const ctx = useForm();
  const known = id === null ? undefined : ctx.titles.get(id);
  const entry = useQuery({
    queryKey: ["entry-title", id, null, ctx.changeset],
    enabled: id !== null && known === undefined,
    staleTime: 60_000,
    queryFn: async () => {
      const read = await api.call("entries.get", { entry: id!, changeset: ctx.changeset });
      ctx.titles.remember(id!, { title: read.sys.title, type: read.type });
      return read.sys.title;
    },
  });
  return known?.title ?? entry.data ?? null;
}

/** A shared component's entry: its title (a read in the form's layer), and a link that opens it. */
function SharedEntry({ id }: { id: string }) {
  const { t } = useI18n();
  const ctx = useForm();
  const title = useEntryTitle(id);
  return (
    <p className="rt-shared">
      <Badge tone="accent">{t("rt.component.shared")}</Badge>
      <span>{title ?? t("entry.untitled")}</span>
      <Link className="rt-shared-open" to="/entries/$id" params={{ id }} search={ctx.changeset ? { changeset: ctx.changeset } : {}}>
        <RichIcon name="open" />
        {t("rt.component.openShared", { title: title ?? t("entry.untitled") })}
      </Link>
    </p>
  );
}

export function ComponentView({ node, editor, getPos, updateAttributes, selected }: ReactNodeViewProps) {
  const { t } = useI18n();
  const parent = useForm();
  const field = useContext(RichTextFieldContext);
  const attrs = node.attrs as ComponentAttrs;
  const key = attrs.key ?? "";
  const type = attrs.componentType ?? "";
  const def = parent.model.types.get(type);
  const stored = (isObject(attrs.fields as JsonValue) ? attrs.fields : {}) as JsonObject;
  // The fields as the form last wrote them, shown at once: the node view is drawn again with the new node only a
  // microtask later (TipTap's portals), and a controlled input drawn with the old value meanwhile loses its caret. A
  // node that changed otherwise (undo, a value from outside) is taken as it comes.
  // `seen` is the node's value last drawn: when the node brings another, it is the form's own write arriving or is taken.
  const [written, setWritten] = useState<{ fields: JsonObject; seen: unknown }>({ fields: stored, seen: attrs.fields });
  let fields = written.fields;
  if (written.seen !== attrs.fields) {
    if (attrs.fields !== written.fields) fields = stored;
    setWritten({ fields, seen: attrs.fields });
  }
  const shared = typeof attrs.ref === "string" ? attrs.ref : typeof attrs.sys?.ref === "string" ? attrs.sys.ref : null;
  const base = field?.path ?? "";
  const readOnly = (field?.readOnly ?? true) || shared !== null || !editor.isEditable;
  const ctx = useComponentForm(
    parent,
    base,
    { key, type, fields },
    (next) => {
      setWritten((w) => ({ fields: next, seen: w.seen }));
      updateAttributes({ fields: next });
    },
    readOnly,
  );
  const label = def ? typeLabel(parent.model, type) : t("editor.item.unknown");
  const summary = summaryOf(def?.fields ?? [], fields, def?.titleField ?? null);
  const name = summary ? `${label}: ${summary}` : label;
  const pos = typeof getPos === "function" ? getPos() : undefined;
  const index = typeof pos === "number" ? editor.state.doc.resolve(pos).index(0) : 0;
  const count = editor.state.doc.childCount;
  const root = editor.view.dom as HTMLElement;
  const move = (direction: -1 | 1) => {
    const at = getPos();
    if (typeof at !== "number") return;
    const to = moveComponent(editor, at, direction);
    if (to === null) return;
    parent.announce(t("rt.component.moved", { name, position: editor.state.doc.resolve(to).index(0) + 1, count: editor.state.doc.childCount }));
    refocus(root, key, direction < 0 ? "up" : "down");
  };
  const itemBase = itemPath(base, key);
  return (
    <NodeViewWrapper
      className={`rt-component${selected ? " rt-component-selected" : ""}`}
      data-component-key={key}
      data-component-type={type}
      role="group"
      aria-label={t("rt.component.label", { name })}
    >
      <div className="rt-component-head">
        {readOnly || !field || field.readOnly ? null : (
          <span className="rt-drag" data-drag-handle="" draggable="true" title={t("rt.component.drag")} aria-hidden="true">
            <RichIcon name="grip" />
          </span>
        )}
        <span className="item-title">
          <strong>{label}</strong>
          {summary ? <span className="item-subtitle">{summary}</span> : null}
        </span>
        {field?.readOnly || !editor.isEditable ? null : (
          <span className="item-controls">
            <button type="button" className="button button-quiet button-sm" data-move="up" disabled={index === 0} aria-label={t("editor.list.moveUp", { name })} onClick={() => move(-1)}>
              <Icon name="arrowUp" />
            </button>
            <button type="button" className="button button-quiet button-sm" data-move="down" disabled={index >= count - 1} aria-label={t("editor.list.moveDown", { name })} onClick={() => move(1)}>
              <Icon name="arrowDown" />
            </button>
            <button
              type="button"
              className="button button-quiet button-sm"
              aria-label={t("editor.list.remove", { name })}
              onClick={() => {
                const at = getPos();
                if (typeof at !== "number") return;
                removeComponent(editor, at);
                parent.announce(t("editor.list.removed", { name }));
                editor.commands.focus();
              }}
            >
              <Icon name="trash" />
            </button>
          </span>
        )}
      </div>
      <div className="rt-component-body" data-rt-form="">
        {shared ? <SharedEntry id={shared} /> : null}
        <FormContext.Provider value={ctx}>
          <div className="form-fields">
            {visible(def?.fields ?? []).map((f) => (
              <div key={f.key}>{ctx.renderField(f, { type }, childPath(itemBase, f.key), { depth: 1 })}</div>
            ))}
          </div>
        </FormContext.Provider>
      </div>
    </NodeViewWrapper>
  );
}
