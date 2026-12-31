// Nested forms (docs/spec/13-admin.md#field-editors): a component list (add from the allowed types, reorder, collapse,
// remove), a list of plain objects, one object, and one component. Items are written by key (`sections[k:7Hq2]`): an
// added item is an `insert` op with a key the form makes, a move a `move` op, a removal a `remove` op, and a value
// inside an item a set at its path, so two people editing different items of one list don't collide. An item goes in
// anywhere: before or after any other one, from the item's menu or an insert point between two items.
import { memo, useEffect, useRef, useState, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { Menu, MenuItem, MenuTrigger, Popover } from "react-aria-components";
import { Button, ConfirmDialog } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { ItemCard, type ItemKind } from "./ItemCard.js";
export type { ItemKind };
import { isObject, type JsonObject } from "../model/diff.js";
import { emptyValue, fieldShown, ordered, typeLabel, type FieldDef, type FieldOwner, type FieldView } from "../model/form.js";
import { languagesToAskAbout } from "../model/matched.js";
import { childPath, getAt, itemPath, topOf } from "../model/patch.js";
import { WholeHeld } from "./ClaimNote.js";
import { FormContext, sameFieldOwner, sameFormShared, useForm, useShownTargetless, type FormContextValue } from "./context.js";
import type { Appearance, FieldEditorProps } from "./registry.js";
import { ListLine } from "./write/ListLine.js";
import { focusInto, whenDrawn, writable } from "./write/focus.js";
import { allowedComponents } from "../model/writeMode.js";

/** Dispatched on `document` with a field path (`detail`): the collapsed items around it open. */
export const REVEAL_EVENT = "aronia:reveal-field";

const KEY_CHARS = "abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

/** A new item key: 8 letters and digits, as the core's item keys allow (1 to 16, starting with a letter or digit). */
export function newItemKey(): string {
  const bytes = new Uint8Array(8);
  crypto.getRandomValues(bytes);
  return [...bytes].map((b) => KEY_CHARS[b % KEY_CHARS.length]).join("");
}

/** Where an inserted item goes: after an item, before one, or (neither) at the end. */
export type Anchor = { after: string } | { before: string } | Record<string, never>;

interface Item {
  key: string;
  type: string | null;
  fields: JsonObject;
  /** The stored item, whose identity changes only when the item does (the form's lists share what didn't change). */
  source: JsonValue;
}

function itemsOf(value: JsonValue | undefined): Item[] {
  if (!Array.isArray(value)) return [];
  return value.flatMap((v) =>
    isObject(v) && typeof v["key"] === "string" ? [{ key: v["key"], type: typeof v["type"] === "string" ? v["type"] : null, fields: isObject(v["fields"]) ? v["fields"] : {}, source: v }] : [],
  );
}

/** The fields an item shows (hidden ones left out, and references without a target while they have no value), in the form's order. */
export function visible(fields: readonly FieldDef[], at = "", view?: FieldView): FieldDef[] {
  return ordered(fields).filter((f) => fieldShown(f, childPath(at, f.key), view));
}

/** An item's summary in its header: its title field's text (or its first short text field's), else nothing. */
export function summaryOf(fields: readonly FieldDef[], values: JsonObject, titleField: string | null): string | null {
  const candidates = titleField ? [titleField] : fields.filter((f) => f.kind === "text" || f.kind === "slug").map((f) => f.key);
  for (const key of candidates) {
    const v = values[key];
    if (typeof v === "string" && v.trim().length > 0) return v.length > 80 ? `${v.slice(0, 77)}…` : v;
  }
  return null;
}

/** Where an object's fields are labelled from: under its type's field (`article.seo`), else its own name. */
export function objectOwner(owner: FieldOwner, field: FieldDef): FieldOwner {
  const usedIn = "type" in owner ? `${owner.type}.${field.key}` : owner.usedIn ? `${owner.usedIn}.${field.key}` : null;
  return { object: field.object ?? "", usedIn };
}

/** Keeps focus on a moved item's control (its new place may disable the one that was pressed). */
function refocus(list: HTMLElement | null, itemId: string, button: "up" | "down") {
  requestAnimationFrame(() => {
    const item = list?.querySelector(`[data-item="${CSS.escape(itemId)}"]`);
    const pressed = item?.querySelector<HTMLButtonElement>(`[data-move="${button}"]`);
    const other = item?.querySelector<HTMLButtonElement>(`[data-move]:not([disabled])`);
    (pressed && !pressed.disabled ? pressed : other)?.focus();
  });
}

/** After a removal: focus on the next item's toggle (or the previous one's), else on the list's Add control. */
function refocusAfterRemove(root: HTMLElement | null, itemId: string | null) {
  requestAnimationFrame(() => {
    const toggle = itemId ? root?.querySelector<HTMLElement>(`[data-item="${CSS.escape(itemId)}"] .item-toggle`) : null;
    const add = root?.querySelector<HTMLElement>(":scope > .keyed-list-add button");
    (toggle ?? add)?.focus();
  });
}

/**
 * The fields of an item, each its own row (and its own editor). As a block of a list written in place, an item with one
 * field shows it without its label (the block's head names the type).
 */
function ItemFields({ fields, owner, path, depth, appearance }: { fields: readonly FieldDef[]; owner: FieldOwner; path: string; depth: number; appearance?: Appearance }) {
  const ctx = useForm();
  useShownTargetless(fields, path);
  const shown = visible(fields, path, ctx);
  const quiet = appearance === "block" && shown.length === 1;
  return <div className="form-fields">{shown.map((f) => <div key={f.key}>{ctx.renderField(f, owner, childPath(path, f.key), { depth, ...(appearance ? { appearance } : {}), quiet })}</div>)}</div>;
}

/** What an item's controls do, kept current by the list: read when a control is pressed, so a memoised item acts on the list as it is now. */
interface RowActions {
  toggle: (item: Item) => void;
  move: (from: number, to: number, button: "up" | "down") => void;
  remove: (index: number) => void;
  insert: (kind: string | null, anchor: Anchor) => void;
}

interface ListItemProps {
  ctx: FormContextValue;
  item: Item;
  p: FieldEditorProps;
  index: number;
  count: number;
  open: boolean;
  depth: number;
  lang: string;
  title: string;
  subtitle: string | null;
  kinds: readonly ItemKind[] | null;
  fields: readonly FieldDef[];
  owner: FieldOwner;
  actions: { readonly current: RowActions };
  itemsLocked: boolean;
  lockedReasonId: string;
}

function sameKinds(a: readonly ItemKind[] | null, b: readonly ItemKind[] | null): boolean {
  if (a === b) return true;
  if (a === null || b === null || a.length !== b.length) return false;
  return a.every((k, i) => k.id === b[i]!.id && k.label === b[i]!.label);
}

/**
 * One item of a keyed list. Memoised on its own stored value, its place and the form's shared state: a key press in
 * another item leaves it untouched (its provider keeps the context it rendered with, which is equivalent because the
 * shared state compared equal). The fields inside a folded item stay mounted, hidden: they may hold text that isn't a value yet.
 */
const ListItem = memo(function ListItem({ ctx, item, p, index, count, open, depth, title, subtitle, kinds, fields, owner, actions, itemsLocked, lockedReasonId }: ListItemProps) {
  const path = itemPath(p.path, item.key);
  return (
    <FormContext.Provider value={ctx}>
      <ItemCard
        id={`${p.id}-${item.key}`}
        path={path}
        title={title}
        subtitle={subtitle}
        position={index + 1}
        count={count}
        readOnly={p.readOnly}
        open={open}
        onToggle={() => actions.current.toggle(item)}
        onMove={(to, button) => actions.current.move(index, to, button)}
        kinds={kinds}
        onInsert={(where, kind) => actions.current.insert(kind, where === "before" ? { before: item.key } : { after: item.key })}
        onRemove={() => actions.current.remove(index)}
        itemsLocked={itemsLocked}
        lockedReasonId={lockedReasonId}
      >
        <ItemFields fields={fields} owner={owner} path={path} depth={depth} {...(p.appearance === "place" ? { appearance: "block" as const } : {})} />
      </ItemCard>
    </FormContext.Provider>
  );
}, function sameListItem(a: ListItemProps, b: ListItemProps): boolean {
  return (
    a.item.key === b.item.key &&
    a.item.source === b.item.source &&
    a.index === b.index &&
    a.count === b.count &&
    a.open === b.open &&
    a.depth === b.depth &&
    a.lang === b.lang &&
    a.title === b.title &&
    a.subtitle === b.subtitle &&
    a.fields === b.fields &&
    sameFieldOwner(a.owner, b.owner) &&
    sameKinds(a.kinds, b.kinds) &&
    a.p.id === b.p.id &&
    a.p.path === b.p.path &&
    a.p.label === b.p.label &&
    a.p.readOnly === b.p.readOnly &&
    a.p.appearance === b.p.appearance &&
    a.p.field === b.p.field &&
    a.itemsLocked === b.itemsLocked &&
    a.lockedReasonId === b.lockedReasonId &&
    sameFormShared(a.ctx, b.ctx)
  );
});

/** Shared by component lists and object lists: the items, and what adding one does. */
function KeyedList({
  p,
  items,
  describe,
  fieldsOf,
  ownerOf,
  addControl,
  emptyText,
  kinds,
  insert,
}: {
  p: FieldEditorProps;
  items: Item[];
  describe: (item: Item) => { title: string; subtitle: string | null };
  fieldsOf: (item: Item) => readonly FieldDef[];
  ownerOf: (item: Item) => FieldOwner;
  addControl: ReactNode;
  emptyText: string;
  kinds: readonly ItemKind[] | null;
  /** Inserts a new item of a kind (null: the one kind) at an anchor. */
  insert: (kind: string | null, anchor: Anchor) => void;
}) {
  const i18n = useI18n();
  const { t, lang } = i18n;
  const ctx = useForm();
  const list = useRef<HTMLOListElement>(null);
  const root = useRef<HTMLDivElement>(null);
  const depth = (p.path.match(/\[k:/g)?.length ?? 0) + 1;
  const matched = ctx.isMatchedList(p.path);
  const itemsLocked = matched && !ctx.mayChangeItems;
  const limitId = matchedLimitId(p.id);
  // Items start open; the keys collapsed here (a new item is open). One control collapses or expands them all.
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(() => new Set());
  // A removal that other languages' texts in the item make worth asking about first.
  const [removing, setRemoving] = useState<{ key: string; name: string; languages: readonly string[] } | null>(null);
  const anyOpen = items.some((item) => !collapsed.has(item.key));
  // A field inside a collapsed item that the preview or the Problems tab goes to: its item opens.
  useEffect(() => {
    const onReveal = (event: Event) => {
      const target = (event as CustomEvent<unknown>).detail;
      if (typeof target !== "string") return;
      const hit = items.find((item) => {
        const at = itemPath(p.path, item.key);
        return target === at || target.startsWith(`${at}.`) || target.startsWith(`${at}[`);
      });
      if (hit) setCollapsed((was) => (was.has(hit.key) ? new Set([...was].filter((k) => k !== hit.key)) : was));
    };
    document.addEventListener(REVEAL_EVENT, onReveal);
    return () => document.removeEventListener(REVEAL_EVENT, onReveal);
  }, [items, p.path]);
  const toggleAll = () => {
    setCollapsed(anyOpen ? new Set(items.map((item) => item.key)) : new Set());
    ctx.announce(t(anyOpen ? "editor.list.collapsedAll" : "editor.list.expandedAll", { count: items.length }));
  };
  const nameOf = (item: Item) => {
    const { title, subtitle } = describe(item);
    return subtitle ? `${title}: ${subtitle}` : title;
  };
  const move = (from: number, to: number, button: "up" | "down") => {
    const item = items[from]!;
    const others = items.filter((_, i) => i !== from);
    const anchor = to === 0 ? { before: others[0]!.key } : { after: others[to - 1]!.key };
    ctx.reorder({ op: "move", path: p.path, key: item.key, ...anchor }, () => {
      ctx.announce(t("editor.list.moved", { name: nameOf(item), position: to + 1, count: items.length }));
      refocus(list.current, `${p.id}-${item.key}`, button);
    });
  };
  // Focus goes to the next item (or the one before, or Add), not to the page.
  const removeItem = (key: string, name?: string) => {
    const at = items.findIndex((item) => item.key === key);
    if (at < 0) return;
    const item = items[at]!;
    const next = items[at + 1] ?? items[at - 1];
    const label = name ?? nameOf(item);
    if (matched && isObject(item.source) && ctx.session.trackRemoval(itemPath(p.path, item.key), item.source, p.path, item.key)) {
      ctx.onMatchedRemoved?.(label);
    }
    ctx.op({ op: "remove", path: p.path, key: item.key });
    ctx.announce(t("editor.list.removed", { name: label }));
    refocusAfterRemove(root.current, next ? `${p.id}-${next.key}` : null);
  };
  const askRemove = (index: number) => {
    if (itemsLocked) return;
    const item = items[index]!;
    if (!matched) {
      removeItem(item.key);
      return;
    }
    void (async () => {
      const others = await ctx.readOtherValues();
      const languages = languagesToAskAbout(
        ctx.model,
        p.field.kind === "objects" ? "objects" : "components",
        p.field.object,
        itemPath(p.path, item.key),
        others,
        ctx.otherLanguages,
        (fields, path) => getAt(fields, path, ctx.session.buffer.shape),
      );
      if (languages.length > 0) setRemoving({ key: item.key, name: nameOf(item), languages });
      else removeItem(item.key, nameOf(item));
    })();
  };
  // The item's controls always see the list as it is now, even from an item that wasn't rendered again.
  const actions = useRef<RowActions>(null!);
  actions.current = {
    move,
    insert,
    toggle: (item) =>
      setCollapsed((was) => {
        const next = new Set(was);
        if (!next.delete(item.key)) next.add(item.key);
        return next;
      }),
    remove: (i) => askRemove(i),
  };
  return (
    <div className={`keyed-list${p.appearance === "place" ? " keyed-list-place" : ""}`} id={p.id} ref={root}>
      {lockedHint(itemsLocked, limitId, t("matched.limited"), p.path === topOf(p.path))}
      {ctx.orderHeld?.path === p.path ? <WholeHeld text={t("claim.order", { names: ctx.orderHeld.names })} onTakeOver={ctx.orderHeld.takeOver} /> : null}
      {items.length === 0 && emptyText ? <p className="muted">{emptyText}</p> : null}
      {items.length > 1 ? (
        <div className="keyed-list-tools">
          <Button size="sm" variant="quiet" icon={anyOpen ? "chevronUp" : "chevronDown"} aria-expanded={anyOpen} onPress={toggleAll}>
            {anyOpen ? t("editor.list.collapseAll") : t("editor.list.expandAll")}
          </Button>
        </div>
      ) : null}
      {items.length > 0 ? (
        <ol className="item-list" ref={list} aria-label={p.label}>
          {items.map((item, i) => {
            const { title, subtitle } = describe(item);
            return (
              <ListItem
                key={item.key}
                ctx={ctx}
                item={item}
                p={p}
                index={i}
                count={items.length}
                open={!collapsed.has(item.key)}
                depth={depth}
                lang={lang}
                title={title}
                subtitle={subtitle}
                kinds={kinds}
                fields={fieldsOf(item)}
                owner={ownerOf(item)}
                actions={actions}
                itemsLocked={itemsLocked}
                lockedReasonId={limitId}
              />
            );
          })}
        </ol>
      ) : null}
      {p.readOnly ? null : <div className="keyed-list-add">{addControl}</div>}
      <ConfirmDialog
        isOpen={removing !== null}
        onOpenChange={(open) => (open ? undefined : setRemoving(null))}
        title={removing === null ? "" : t("matched.removeTitle", { name: removing.name })}
        confirmLabel={t("matched.removeConfirm")}
        onConfirm={() => {
          if (removing === null) return;
          removeItem(removing.key, removing.name);
          setRemoving(null);
        }}
      >
        {removing === null ? null : (
          <p data-testid="matched-remove-question">
            {t("matched.removeQuestion", { languages: i18n.list(removing.languages.map((locale) => i18n.languageName(locale))) })}
          </p>
        )}
      </ConfirmDialog>
    </div>
  );
}

/** The id of a matched list's line that says why its item controls are disabled. */
export function matchedLimitId(id: string): string {
  return `${id}-matched-limit`;
}

function lockedHint(locked: boolean, id: string, words: string, visible: boolean): ReactNode {
  if (!locked) return null;
  return visible ? (
    <p className="field-hint matched-limit" id={id} data-testid="matched-limit">
      {words}
    </p>
  ) : (
    <p className="visually-hidden" id={id}>
      {words}
    </p>
  );
}

/** After an insert: focus on the new item's first control, once it is drawn. */
function focusNewItem(listId: string, key: string) {
  requestAnimationFrame(() => {
    const first = document.querySelector<HTMLElement>(`[data-item="${CSS.escape(`${listId}-${key}`)}"] .item-body :is(input, textarea, select, button, [contenteditable="true"])`);
    first?.focus();
  });
}

/** A new item's fields: each field's default (or empty for its kind), leaving out what has neither. */
export function defaultsOf(fields: readonly FieldDef[]): JsonObject {
  const out: JsonObject = {};
  for (const f of fields) {
    if (f.computed || f.retired) continue;
    const v = emptyValue(f);
    if (v !== null && !(Array.isArray(v) && v.length === 0)) out[f.key] = v;
  }
  return out;
}

/** A component list: add from the allowed types, reorder, collapse, remove; each component its type's form. */
export function ComponentsEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const ctx = useForm();
  const items = itemsOf(p.value);
  const allowed = allowedComponents(ctx.model, p.field);
  const locked = ctx.isMatchedList(p.path) && !ctx.mayChangeItems;
  const limitId = matchedLimitId(p.id);
  const insert = (type: string, anchor: Anchor) => {
    if (locked) return;
    const def = ctx.model.types.get(type);
    const key = newItemKey();
    ctx.op({ op: "insert", path: p.path, value: { key, type, fields: defaultsOf(def?.fields ?? []) }, ...anchor });
    ctx.announce(t("editor.components.added", { type: typeLabel(ctx.model, type) }));
    focusNewItem(p.id, key);
  };
  const add = (type: string) => {
    const last = items[items.length - 1];
    insert(type, last ? { after: last.key } : {});
  };
  // Written in place (write mode), the list ends in a line that adds by `/` or by typing.
  const addControl =
    p.appearance === "place" ? (
      <ListLine
        path={p.path}
        label={p.label}
        allowed={allowed}
        disabled={locked}
        describedBy={locked ? limitId : undefined}
        onInsert={(type, text) => {
          const def = ctx.model.types.get(type);
          const key = newItemKey();
          const last = items[items.length - 1];
          const fields = { ...defaultsOf(def?.fields ?? []), ...(text ? { [text.field.key]: text.value } : {}) };
          ctx.op({ op: "insert", path: p.path, value: { key, type, fields }, ...(last ? { after: last.key } : {}) });
          ctx.announce(t("write.added", { type: typeLabel(ctx.model, type), label: p.label }));
          const at = itemPath(p.path, key);
          whenDrawn(
            () => {
              const row = document.querySelector(`[data-item-path="${CSS.escape(at)}"] .item-body`);
              return row && writable(row) ? row : null;
            },
            (row) => focusInto(row, text ? "end" : "start"),
          );
          // What is typed before the caret reaches the item goes on into its text field.
          return text ? (value: JsonValue) => ctx.set(childPath(at, text.field.key), value) : undefined;
        }}
      />
    ) : allowed.length === 1 ? (
      <Button size="sm" icon="plus" isDisabled={locked} {...(locked ? { "aria-describedby": limitId } : {})} onPress={() => add(allowed[0]!)}>
        {t("editor.components.add", { type: typeLabel(ctx.model, allowed[0]!) })}
      </Button>
    ) : (
      <MenuTrigger>
        <Button
          size="sm"
          icon="plus"
          aria-label={t("editor.components.addMenu", { label: p.label })}
          isDisabled={locked}
          {...(locked ? { "aria-describedby": limitId } : {})}
        >
          {t("editor.list.add")}
        </Button>
        <Popover className="popover" placement="bottom start" offset={6}>
          <Menu className="menu" aria-label={t("editor.components.addMenu", { label: p.label })} onAction={(key) => add(String(key))}>
            {allowed.map((type) => (
              <MenuItem key={type} id={type} className="menu-item" textValue={typeLabel(ctx.model, type)}>
                {typeLabel(ctx.model, type)}
              </MenuItem>
            ))}
          </Menu>
        </Popover>
      </MenuTrigger>
    );
  return (
    <KeyedList
      p={p}
      items={items}
      emptyText={p.appearance === "place" ? "" : t("editor.components.none")}
      describe={(item) => {
        const def = item.type ? ctx.model.types.get(item.type) : undefined;
        return { title: item.type ? typeLabel(ctx.model, item.type) : t("editor.item.unknown"), subtitle: summaryOf(def?.fields ?? [], item.fields, def?.titleField ?? null) };
      }}
      fieldsOf={(item) => (item.type ? (ctx.model.types.get(item.type)?.fields ?? []) : [])}
      ownerOf={(item) => ({ type: item.type ?? "" })}
      addControl={addControl}
      kinds={allowed.map((type) => ({ id: type, label: typeLabel(ctx.model, type) }))}
      insert={(type, anchor) => insert(type ?? allowed[0]!, anchor)}
    />
  );
}

/** A list of plain objects: add, reorder and remove; each item the object's form. */
export function ObjectsEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const ctx = useForm();
  const items = itemsOf(p.value);
  const fields = ctx.model.objects.get(p.field.object ?? "")?.fields ?? [];
  const owner = objectOwner(p.owner, p.field);
  const locked = ctx.isMatchedList(p.path) && !ctx.mayChangeItems;
  const limitId = matchedLimitId(p.id);
  const insert = (anchor: Anchor) => {
    if (locked) return;
    const key = newItemKey();
    ctx.op({ op: "insert", path: p.path, value: { key, fields: defaultsOf(fields) }, ...anchor });
    ctx.announce(t("editor.objects.added"));
    focusNewItem(p.id, key);
  };
  return (
    <KeyedList
      p={p}
      items={items}
      emptyText={t("editor.objects.none")}
      describe={(item) => {
        const position = items.indexOf(item) + 1;
        return { title: t("editor.item.numbered", { position }), subtitle: summaryOf(fields, item.fields, null) };
      }}
      fieldsOf={() => fields}
      ownerOf={() => owner}
      kinds={null}
      insert={(_, anchor) => insert(anchor)}
      addControl={
        <Button
          size="sm"
          icon="plus"
          isDisabled={locked}
          {...(locked ? { "aria-describedby": limitId } : {})}
          onPress={() => {
            const last = items[items.length - 1];
            insert(last ? { after: last.key } : {});
          }}
        >
          {t("editor.objects.add")}
        </Button>
      }
    />
  );
}

/** One plain object: its fields, each written at its own path (`seo.title`). */
export function ObjectEditor(p: FieldEditorProps) {
  const ctx = useForm();
  const fields = ctx.model.objects.get(p.field.object ?? "")?.fields ?? [];
  const depth = (p.path.match(/\[k:/g)?.length ?? 0) + 1;
  return (
    <div className="object-editor" id={p.id}>
      <ItemFields fields={fields} owner={objectOwner(p.owner, p.field)} path={p.path} depth={depth} />
    </div>
  );
}

/**
 * One component (a `component` field): its type's form. Its fields are written at their own paths inside it
 * (`factBox.title`, `factBox.facts[k:f1].text`, list operations on `factBox.facts`), as the core addresses a single
 * component's fields; choosing a type sets the component whole, Remove clears it.
 */
export function ComponentEditor(p: FieldEditorProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  const value = isObject(p.value) ? p.value : null;
  const type = value && typeof value["type"] === "string" ? value["type"] : null;
  const allowed = p.field.components;
  const def = type ? ctx.model.types.get(type) : undefined;
  const depth = (p.path.match(/\[k:/g)?.length ?? 0) + 1;
  const matched = ctx.isMatchedList(p.path);
  const locked = matched && !ctx.mayChangeItems;
  const limitId = matchedLimitId(p.id);
  const [removing, setRemoving] = useState<readonly string[] | null>(null);
  const remove = () => {
    if (matched && value !== null && ctx.session.trackRemoval(p.path, value)) {
      ctx.onMatchedRemoved?.(p.label);
    }
    p.onChange(null);
    p.onBlur();
  };
  const askRemove = () => {
    if (locked) return;
    if (!matched) {
      remove();
      return;
    }
    void (async () => {
      const others = await ctx.readOtherValues();
      const languages = languagesToAskAbout(
        ctx.model,
        "components",
        null,
        p.path,
        others,
        ctx.otherLanguages,
        (fields, path) => getAt(fields, path, ctx.session.buffer.shape),
      );
      if (languages.length > 0) setRemoving(languages);
      else remove();
    })();
  };
  const dialog = (
    <ConfirmDialog
      isOpen={removing !== null}
      onOpenChange={(open) => (open ? undefined : setRemoving(null))}
      title={t("matched.removeTitle", { name: p.label })}
      confirmLabel={t("matched.removeConfirm")}
      onConfirm={() => {
        remove();
        setRemoving(null);
      }}
    >
      <p data-testid="matched-remove-question">
        {t("matched.removeQuestion", { languages: i18n.list((removing ?? []).map((locale) => i18n.languageName(locale))) })}
      </p>
    </ConfirmDialog>
  );
  if (!value || !type) {
    if (p.readOnly) return <p className="muted">{t("editor.empty")}</p>;
    return (
      <>
        {lockedHint(locked, limitId, t("matched.limited"), false)}
        <div className="buttons" id={p.id}>
          {allowed.map((ty) => (
            <Button
              key={ty}
              size="sm"
              icon="plus"
              isDisabled={locked}
              {...(locked ? { "aria-describedby": limitId } : {})}
              onPress={() => {
                if (locked) return;
                p.onChange({ key: newItemKey(), type: ty, fields: defaultsOf(ctx.model.types.get(ty)?.fields ?? []) });
                p.onBlur();
              }}
            >
              {t("editor.components.add", { type: typeLabel(ctx.model, ty) })}
            </Button>
          ))}
        </div>
        {dialog}
      </>
    );
  }
  return (
    <div className="object-editor" id={p.id}>
      <p className="item-title">
        <strong>{typeLabel(ctx.model, type)}</strong>
      </p>
      <ItemFields fields={def?.fields ?? []} owner={{ type }} path={p.path} depth={depth} />
      {p.readOnly ? null : (
        <>
          {lockedHint(locked, limitId, t("matched.limited"), false)}
          <Button size="sm" variant="quiet" isDisabled={locked} {...(locked ? { "aria-describedby": limitId } : {})} onPress={askRemove}>
            {t("editor.remove")}
          </Button>
          {dialog}
        </>
      )}
    </div>
  );
}
