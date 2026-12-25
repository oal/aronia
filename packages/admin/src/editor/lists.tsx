// Nested forms (docs/spec/13-admin.md#field-editors): a component list (add from the allowed types, reorder, collapse,
// remove), a list of plain objects, one object, and one component. Items are written by key (`sections[k:7Hq2]`): an
// added item is an `insert` op with a key the form makes, a move a `move` op, a removal a `remove` op, and a value
// inside an item a set at its path, so two people editing different items of one list don't collide. An item goes in
// anywhere: before or after any other one, from the item's menu or an insert point between two items.
import { memo, useEffect, useRef, useState, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { Menu, MenuItem, MenuTrigger, Popover, SubmenuTrigger, type Key } from "react-aria-components";
import { Icon } from "../components/icons.js";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { isObject, type JsonObject } from "../model/diff.js";
import { emptyValue, ordered, typeLabel, type FieldDef, type FieldOwner } from "../model/form.js";
import { childPath, itemPath } from "../model/patch.js";
import { FormContext, sameFieldOwner, sameFormShared, useForm, type FormContextValue } from "./context.js";
import { FieldProblems } from "./FieldProblems.js";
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

/** What an inserted item can be: a component list's allowed types, or (null) a plain object list's one shape. */
export interface ItemKind {
  id: string;
  label: string;
}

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

/** The fields an item shows (hidden ones left out), in the form's order. */
export function visible(fields: readonly FieldDef[]): FieldDef[] {
  return ordered(fields).filter((f) => !f.hidden);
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

function ItemCard({
  id,
  path,
  title,
  subtitle,
  position,
  count,
  readOnly,
  open,
  onToggle,
  onMove,
  onRemove,
  kinds,
  onInsert,
  children,
}: {
  id: string;
  /** The item's form path (`sections[k:KEY]`): what focusing its controls outlines in the preview. */
  path: string;
  title: string;
  subtitle: string | null;
  position: number;
  count: number;
  readOnly: boolean;
  open: boolean;
  onToggle: () => void;
  onMove: (to: number, button: "up" | "down") => void;
  onRemove: () => void;
  /** What can be inserted beside this item (null: one kind, inserted at once). */
  kinds: readonly ItemKind[] | null;
  onInsert: (where: "before" | "after", kind: string | null) => void;
  children: ReactNode;
}) {
  const { t } = useI18n();
  const name = subtitle ? `${title}: ${subtitle}` : title;
  const bodyId = `${id}-body`;
  // The item's own problems (a type its list doesn't take): in sight also while it is collapsed.
  const problems = useForm().warningsAt(path);
  const problemsId = problems.length > 0 ? `${id}-problems` : undefined;
  return (
    <li className={`item-card${problems.length > 0 ? " item-card-invalid" : ""}`} data-item={id} data-item-path={path}>
      {readOnly ? null : <InsertPoint kinds={kinds} label={t("editor.list.addAbove", { name })} onInsert={(kind) => onInsert("before", kind)} />}
      <div className="item-head">
        <button type="button" className="item-toggle" aria-expanded={open} aria-controls={bodyId} aria-describedby={problemsId} onClick={onToggle} aria-label={open ? t("editor.item.collapse", { name }) : t("editor.item.expand", { name })}>
          <Icon name={open ? "chevronDown" : "chevronRight"} />
        </button>
        <span className="item-title">
          <span className="item-position" aria-hidden="true">
            {position}
          </span>
          <strong>{title}</strong>
          {subtitle ? <span className="item-subtitle">{subtitle}</span> : null}
        </span>
        {readOnly ? null : (
          <span className="item-controls">
            <Button size="sm" variant="quiet" isDisabled={position === 1} aria-label={t("editor.list.moveUp", { name })} onPress={() => onMove(position - 2, "up")} {...{ "data-move": "up" }}>
              <Icon name="arrowUp" />
            </Button>
            <Button size="sm" variant="quiet" isDisabled={position === count} aria-label={t("editor.list.moveDown", { name })} onPress={() => onMove(position, "down")} {...{ "data-move": "down" }}>
              <Icon name="arrowDown" />
            </Button>
            <Button size="sm" variant="quiet" aria-label={t("editor.list.remove", { name })} onPress={onRemove}>
              <Icon name="trash" />
            </Button>
            <ItemMenu name={name} kinds={kinds} onInsert={onInsert} />
          </span>
        )}
      </div>
      <FieldProblems id={problemsId} problems={problems} />
      <div className="item-body" id={bodyId} hidden={!open}>
        {/* A folded item renders no fields: folding it takes them out of the tree, not just out of sight. */}
        {open ? children : null}
      </div>
    </li>
  );
}

/** An item's menu: add another one above or below it (by type, for a component list of several). */
function ItemMenu({ name, kinds, onInsert }: { name: string; kinds: readonly ItemKind[] | null; onInsert: (where: "before" | "after", kind: string | null) => void }) {
  const { t } = useI18n();
  const label = t("editor.list.itemMenu", { name });
  const many = kinds !== null && kinds.length > 1;
  const one = kinds && kinds.length === 1 ? kinds[0]!.id : null;
  return (
    <MenuTrigger>
      <Button size="sm" variant="quiet" aria-label={label} {...{ "data-item-menu": "" }}>
        <Icon name="more" />
      </Button>
      <Popover className="popover" placement="bottom end" offset={6}>
        <Menu className="menu" aria-label={label} {...(many ? {} : { onAction: (key: Key) => onInsert(key === "before" ? "before" : "after", one) })}>
          {(["before", "after"] as const).map((where) => {
            const text = where === "before" ? t("editor.list.addBefore") : t("editor.list.addAfter");
            return many ? (
              <SubmenuTrigger key={where}>
                <MenuItem id={where} className="menu-item" textValue={text}>
                  {text}
                  <Icon name="chevronRight" />
                </MenuItem>
                <Popover className="popover" offset={-2}>
                  <Menu className="menu" aria-label={text} onAction={(key) => onInsert(where, String(key))}>
                    {kinds.map((k) => (
                      <MenuItem key={k.id} id={k.id} className="menu-item" textValue={k.label}>
                        {k.label}
                      </MenuItem>
                    ))}
                  </Menu>
                </Popover>
              </SubmenuTrigger>
            ) : (
              <MenuItem key={where} id={where} className="menu-item" textValue={text}>
                {text}
              </MenuItem>
            );
          })}
        </Menu>
      </Popover>
    </MenuTrigger>
  );
}

/**
 * The line above an item that a pointer adds one at. Keyboard and screen reader users have the same in the item's menu,
 * so it stays out of the tab order and the accessibility tree; with several types it opens a menu of them.
 */
function InsertPoint({ kinds, label, onInsert }: { kinds: readonly ItemKind[] | null; label: string; onInsert: (kind: string | null) => void }) {
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLButtonElement>(null);
  const many = kinds !== null && kinds.length > 1;
  return (
    <div className="item-insert" aria-hidden="true">
      <button
        type="button"
        tabIndex={-1}
        ref={ref}
        className="item-insert-button"
        title={label}
        data-insert-point=""
        onClick={() => (many ? setOpen(true) : onInsert(kinds?.[0]?.id ?? null))}
      >
        <Icon name="plus" />
      </button>
      {many ? (
        <Popover className="popover" triggerRef={ref} isOpen={open} onOpenChange={setOpen} placement="bottom" offset={4}>
          <Menu
            className="menu"
            aria-label={label}
            autoFocus="first"
            onAction={(key) => {
              setOpen(false);
              onInsert(String(key));
            }}
          >
            {kinds.map((k) => (
              <MenuItem key={k.id} id={k.id} className="menu-item" textValue={k.label}>
                {k.label}
              </MenuItem>
            ))}
          </Menu>
        </Popover>
      ) : null}
    </div>
  );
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
  const shown = visible(fields);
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
}

function sameKinds(a: readonly ItemKind[] | null, b: readonly ItemKind[] | null): boolean {
  if (a === b) return true;
  if (a === null || b === null || a.length !== b.length) return false;
  return a.every((k, i) => k.id === b[i]!.id && k.label === b[i]!.label);
}

/**
 * One item of a keyed list. Memoised on its own stored value, its place and the form's shared state: a key press in
 * another item leaves it untouched (its provider keeps the context it rendered with, which is equivalent because the
 * shared state compared equal). The fields inside a folded item aren't rendered at all.
 */
const ListItem = memo(function ListItem({ ctx, item, p, index, count, open, depth, title, subtitle, kinds, fields, owner, actions }: ListItemProps) {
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
  const { t, lang } = useI18n();
  const ctx = useForm();
  const list = useRef<HTMLOListElement>(null);
  const root = useRef<HTMLDivElement>(null);
  const depth = (p.path.match(/\[k:/g)?.length ?? 0) + 1;
  // Items start open; the keys collapsed here (a new item is open). One control collapses or expands them all.
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(() => new Set());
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
    ctx.op({ op: "move", path: p.path, key: item.key, ...anchor });
    ctx.announce(t("editor.list.moved", { name: nameOf(item), position: to + 1, count: items.length }));
    refocus(list.current, `${p.id}-${item.key}`, button);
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
    remove: (i) => {
      // Focus goes to the next item (or the one before, or Add), not to the page.
      const item = items[i]!;
      const next = items[i + 1] ?? items[i - 1];
      ctx.op({ op: "remove", path: p.path, key: item.key });
      ctx.announce(t("editor.list.removed", { name: nameOf(item) }));
      refocusAfterRemove(root.current, next ? `${p.id}-${next.key}` : null);
    },
  };
  return (
    <div className={`keyed-list${p.appearance === "place" ? " keyed-list-place" : ""}`} id={p.id} ref={root}>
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
              />
            );
          })}
        </ol>
      ) : null}
      {p.readOnly ? null : <div className="keyed-list-add">{addControl}</div>}
    </div>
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
  const insert = (type: string, anchor: Anchor) => {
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
      <Button size="sm" icon="plus" onPress={() => add(allowed[0]!)}>
        {t("editor.components.add", { type: typeLabel(ctx.model, allowed[0]!) })}
      </Button>
    ) : (
      <MenuTrigger>
        <Button size="sm" icon="plus">
          {t("editor.components.addMenu")}
        </Button>
        <Popover className="popover" placement="bottom start" offset={6}>
          <Menu className="menu" aria-label={t("editor.components.addMenu")} onAction={(key) => add(String(key))}>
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
  const insert = (anchor: Anchor) => {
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
  const { t } = useI18n();
  const ctx = useForm();
  const value = isObject(p.value) ? p.value : null;
  const type = value && typeof value["type"] === "string" ? value["type"] : null;
  const allowed = p.field.components;
  const def = type ? ctx.model.types.get(type) : undefined;
  const depth = (p.path.match(/\[k:/g)?.length ?? 0) + 1;
  if (!value || !type) {
    if (p.readOnly) return <p className="muted">{t("editor.empty")}</p>;
    return (
      <div className="buttons" id={p.id}>
        {allowed.map((ty) => (
          <Button
            key={ty}
            size="sm"
            icon="plus"
            onPress={() => {
              p.onChange({ key: newItemKey(), type: ty, fields: defaultsOf(ctx.model.types.get(ty)?.fields ?? []) });
              p.onBlur();
            }}
          >
            {t("editor.components.add", { type: typeLabel(ctx.model, ty) })}
          </Button>
        ))}
      </div>
    );
  }
  return (
    <div className="object-editor" id={p.id}>
      <p className="item-title">
        <strong>{typeLabel(ctx.model, type)}</strong>
      </p>
      <ItemFields fields={def?.fields ?? []} owner={{ type }} path={p.path} depth={depth} />
      {p.readOnly ? null : (
        <Button
          size="sm"
          variant="quiet"
          onPress={() => {
            p.onChange(null);
            p.onBlur();
          }}
        >
          {t("editor.remove")}
        </Button>
      )}
    </div>
  );
}
