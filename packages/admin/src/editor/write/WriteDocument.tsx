// Write mode's document (docs/spec/13-admin.md#write-mode): the entry laid out as one page from its fields' order and
// groups (`model/writeMode.ts`), rendered through the form's own rows (`FieldRow`, with an `appearance`), so conflicts,
// refusals, leases, permissions, the preview's links and Go to field work as in the form. The title and the subtitle
// are written large; Enter in them goes on to the next place, ArrowUp at a place's start back to the one before
// (stepping over pictures). The
// grouped fields are chips that open their field's editor in a popover. The `/` menu in a place reaches the others
// (`elsewhere.ts`), and "Back to where you were" (Escape) returns the caret to the exact spot it left.
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { stageBottom } from "../../components/frame.js";
import { Icon } from "../../components/icons.js";
import { Button } from "../../components/ui.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import { useI18n } from "../../i18n/i18n.js";
import { isObject, isRichText } from "../../model/diff.js";
import { emptyValue, fieldLabel, groupLabel, isTargetlessReference, typeDescription, typeLabel, type FieldDef, type TypeDef } from "../../model/form.js";
import { topOf } from "../../model/patch.js";
import { allowedComponents, writeLayout, type Place } from "../../model/writeMode.js";
import { useForm, useFormValueAt, useShownTargetless, type FormContextValue } from "../context.js";
import { ElsewhereContext, within, type Elsewhere, type ElsewhereItem, type Origin } from "../elsewhere.js";
import { FieldRow, idFor } from "../Form.js";
import { defaultsOf, newItemKey, REVEAL_EVENT } from "../lists.js";
import { ValuePreview } from "../fields.js";
import { useEntryTitle } from "../entryTitle.js";
import { PLACE_BACK_EVENT } from "../richtext/events.js";
import { EDGE, placeOn } from "../surface/fieldPlacement.js";
import type { Appearance } from "../registry.js";
import { focusInto, whenDrawn, writable } from "./focus.js";

const APPEARANCE: Record<Place["role"], Appearance | undefined> = {
  title: "title",
  lede: "lede",
  text: "place",
  list: "place",
  component: "place",
  asset: "place",
  field: undefined,
};

const atStart = (el: EventTarget) => (el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement) && el.selectionStart === 0 && el.selectionEnd === 0;

export function WriteDocument({ type }: { type: TypeDef }) {
  const i18n = useI18n();
  const { t } = i18n;
  const ctx = useForm();
  // The same layout until a reference with no target comes or goes: each text here renders again with a new one (`elsewhere`).
  const targetless = useShownTargetless(type.fields);
  // eslint-disable-next-line react-hooks/exhaustive-deps
  const layout = useMemo(() => writeLayout(type, ctx), [type, targetless]);
  const owner = useMemo(() => ({ type: type.key }), [type.key]);
  const root = useRef<HTMLDivElement>(null);
  const [chip, setChip] = useState<string | null>(null);
  const [origin, setOrigin] = useState<Origin | null>(null);
  const model = ctx.model;
  const label = useCallback((field: FieldDef) => fieldLabel(model, owner, field, builtInLabel(t)), [model, owner, t]);
  const typeName = typeLabel(ctx.model, type.key);

  const placeRow = (index: number) => root.current?.querySelector(`[data-place="${index}"]`) ?? null;
  /**
   * Goes from a place to the next one written in (`step` 1) or the one before (-1). A picture is stepped over: it is
   * chosen, not written, and its place stays a Tab away.
   */
  const goToPlace = (from: number, step: 1 | -1) => {
    for (let index = from + step; index >= 0 && index < layout.places.length; index += step) {
      if (layout.places[index]!.role === "asset") continue;
      const row = placeRow(index);
      return row ? focusInto(row, step === 1 ? "start" : "end") : false;
    }
    return false;
  };

  // A chip named by Go to field, the preview or the `/` menu opens, so its row is there to focus.
  const chipKeys = useMemo(() => new Set(layout.chips.flatMap((g) => g.fields.map((f) => f.key))), [layout]);
  useEffect(() => {
    const onReveal = (event: Event) => {
      const path = (event as CustomEvent<unknown>).detail;
      if (typeof path !== "string") return;
      const top = topOf(path);
      if (chipKeys.has(top)) setChip(top);
    };
    document.addEventListener(REVEAL_EVENT, onReveal);
    return () => document.removeEventListener(REVEAL_EVENT, onReveal);
  }, [chipKeys]);

  // ArrowUp at the start of a rich-text place: back to the place before it.
  useEffect(() => {
    const el = root.current;
    if (!el) return;
    const onBack = (event: Event) => {
      const row = (event.target as Element | null)?.closest?.("[data-place]");
      const index = Number(row?.getAttribute("data-place") ?? "NaN");
      if (Number.isFinite(index) && index > 0) goToPlace(index, -1);
    };
    el.addEventListener(PLACE_BACK_EVENT, onBack);
    return () => el.removeEventListener(PLACE_BACK_EVENT, onBack);
  });

  // Going back: Escape in the document (unless something there takes it first: a `/` menu, a list line's menu, a chip,
  // a dialog or a menu, or the text's toolbar, whose Escape goes back into the text), or the button. It listens in the
  // capture phase because the text's editor takes every Escape; so the things that take it are named here.
  const back = useCallback(() => {
    setOrigin((was) => {
      if (was) requestAnimationFrame(() => was.restore());
      return null;
    });
    ctx.announce(t("write.returned"));
  }, [ctx, t]);
  useEffect(() => {
    if (!origin) return;
    const onKey = (event: globalThis.KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented) return;
      const target = event.target instanceof Element ? event.target : null;
      if (!target || !root.current?.contains(target) || target.closest(".rt-toolbar")) return;
      if (chip !== null || root.current.querySelector("[data-slash-open]") || document.querySelector('[role="dialog"][aria-modal="true"], .popover, .react-aria-Popover')) return;
      event.preventDefault();
      event.stopPropagation();
      back();
    };
    // Back in the place it came from by another way: nothing to go back to.
    const onFocus = (event: FocusEvent) => {
      const at = (event.target as Element | null)?.closest?.("[data-path]")?.getAttribute("data-path");
      if (at && within(at, origin.path) && !root.current?.querySelector(".write-back:focus")) setOrigin(null);
    };
    document.addEventListener("keydown", onKey, true);
    const el = root.current;
    // After this turn: the focus going elsewhere now isn't a return.
    const timer = setTimeout(() => el?.addEventListener("focusin", onFocus));
    return () => {
      clearTimeout(timer);
      document.removeEventListener("keydown", onKey, true);
      el?.removeEventListener("focusin", onFocus);
    };
  }, [origin, chip, back]);

  // What the `/` menu reaches from a place: the entry's other places, and its grouped references' chips. The values
  // (is a single component empty?) are read each time the menu opens, and checked again before writing, so a component
  // filled in since the menu opened is never replaced.
  const ctxRef = useRef(ctx);
  ctxRef.current = ctx;
  const elsewhere = useMemo((): Elsewhere => {
    const runs = new WeakMap<ElsewhereItem, () => boolean>();
    const focusNew = (path: string, key: string) =>
      whenDrawn(
        () => document.querySelector(`[data-item-path="${CSS.escape(`${path}[k:${key}]`)}"] .item-body`),
        (body) => whenDrawn(() => writable(body), () => focusInto(body, "start")),
      );
    // A place the form shows read-only (the entry's, the field's own, a permission the actor lacks) takes nothing from here,
    // nor does a reference with no target, which can only be removed.
    const editable = (now: FormContextValue, field: FieldDef) => !(isTargetlessReference(field) || now.readOnly || field.readOnly || field.retired || field.computed || now.readOnlyFields.has(field.key) || now.claims.has(field.key));
    const list = (path: string): ElsewhereItem[] => {
      const now = ctxRef.current;
      const out: { item: ElsewhereItem; at: string; run: () => boolean }[] = [];
      const add = (item: ElsewhereItem & { at: string }, run: () => boolean) => {
        const { at, ...rest } = item;
        out.push({ item: rest, at, run });
      };
      for (const place of layout.places) {
        const field = place.field;
        const to = label(field);
        if (!editable(now, field)) continue;
        if (place.role === "list") {
          if (now.isMatchedList(field.key) && !now.mayChangeItems) continue;
          for (const ty of allowedComponents(now.model, field)) {
            add(
              { id: `list:${field.key}:${ty}`, at: field.key, icon: <Icon name="plus" />, label: typeLabel(now.model, ty), hint: typeDescription(now.model, ty), to, keywords: `${ty.toLowerCase()} ${to.toLowerCase()}` },
              () => {
                const at = ctxRef.current;
                if (!editable(at, field)) return false;
                const items = at.valueAt(field.key);
                const last = Array.isArray(items) ? items[items.length - 1] : undefined;
                const key = newItemKey();
                at.op({
                  op: "insert",
                  path: field.key,
                  value: { key, type: ty, fields: defaultsOf(at.model.types.get(ty)?.fields ?? []) },
                  ...(isObject(last) && typeof last["key"] === "string" ? { after: last["key"] } : {}),
                });
                at.announce(t("write.added", { type: typeLabel(at.model, ty), label: to }));
                focusNew(field.key, key);
                return true;
              },
            );
          }
        } else if (place.role === "component") {
          if (isObject(now.valueAt(field.key) ?? null)) continue;
          for (const ty of field.components) {
            add(
              { id: `component:${field.key}:${ty}`, at: field.key, icon: <Icon name="plus" />, label: typeLabel(now.model, ty), hint: typeDescription(now.model, ty), to, keywords: `${ty.toLowerCase()} ${to.toLowerCase()}` },
              () => {
                const at = ctxRef.current;
                if (!editable(at, field) || isObject(at.valueAt(field.key) ?? null)) return false;
                at.set(field.key, { key: newItemKey(), type: ty, fields: defaultsOf(at.model.types.get(ty)?.fields ?? []) });
                at.flush();
                whenDrawn(
                  () => {
                    const row = root.current?.querySelector(`[data-path="${CSS.escape(field.key)}"] .object-editor`);
                    return row && writable(row) ? row : null;
                  },
                  (row) => focusInto(row, "start"),
                );
                return true;
              },
            );
          }
        } else if (place.role === "asset") {
          add({ id: `asset:${field.key}`, at: field.key, icon: <Icon name="image" />, label: to, hint: t("write.elsewhere.asset"), to, keywords: "image picture photo" }, () =>
            {
              if (!editable(ctxRef.current, field)) return false;
              whenDrawn(
                () => root.current?.querySelector(`[data-path="${CSS.escape(field.key)}"] button:not([tabindex="-1"])`) ?? null,
                (button) => (button as HTMLElement).focus(),
              );
              return true;
            },
          );
        }
      }
      for (const group of layout.chips) {
        for (const field of group.fields) {
          if ((field.kind !== "ref" && field.kind !== "refs") || !editable(now, field)) continue;
          const to = group.group ? groupLabel(now.model, group.group) : t("write.elsewhere.own");
          add({ id: `chip:${field.key}`, at: field.key, icon: <Icon name="link" />, label: label(field), hint: t("write.elsewhere.chip", { group: to }), to: label(field), keywords: "reference" }, () => {
            if (!editable(ctxRef.current, field)) return false;
            setChip(field.key);
            return true;
          });
        }
      }
      return out
        .filter(({ at }) => !within(path, at))
        .map(({ item, run }) => {
          runs.set(item, run);
          return item;
        });
    };
    return {
      heading: t("write.elsewhere", { type: typeName.toLocaleLowerCase(i18n.lang) }),
      items: list,
      go: (item, from) => {
        const run = runs.get(item);
        if (!run || !run()) return;
        setOrigin(from);
        ctxRef.current.announce(t("write.went", { place: item.to }));
      },
    };
  }, [layout, t, i18n.lang, typeName, label, setChip]);

  // Enter in the title or the subtitle: on to the next place; ArrowUp at a place's start: back.
  const onKeyDown = (index: number, place: Place) => (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.nativeEvent.isComposing || event.altKey || event.ctrlKey || event.metaKey) return;
    const target = event.target;
    if (!(target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement)) return;
    if (event.key === "Enter" && !event.shiftKey && (place.role === "title" || place.role === "lede")) {
      event.preventDefault();
      goToPlace(index, 1);
    } else if (
      event.key === "ArrowUp" &&
      index > 0 &&
      atStart(target) &&
      // The place's own editor, not a field inside a component or list item (or a list's line, which goes up itself).
      place.role !== "list" &&
      place.role !== "component" &&
      target.closest("[data-path]")?.getAttribute("data-path") === place.field.key
    ) {
      event.preventDefault();
      goToPlace(index, -1);
    }
  };

  const head = layout.places.filter((p) => p.role === "title" || p.role === "lede");
  const rest = layout.places.filter((p) => p.role !== "title" && p.role !== "lede");
  const place = (p: Place) => {
    const index = layout.places.indexOf(p);
    const appearance = APPEARANCE[p.role];
    return (
      <div key={p.field.key} className={`write-place write-place-${p.role}`} data-place={index} onKeyDown={onKeyDown(index, p)}>
        <FieldRow field={p.field} owner={owner} path={p.field.key} {...(appearance ? { appearance } : {})} quiet={!p.labelled} />
      </div>
    );
  };

  return (
    <ElsewhereContext.Provider value={elsewhere}>
      <div className="write-doc" ref={root} data-testid="write-document">
        {head.map(place)}
        {layout.chips.length > 0 ? (
          <Chips
            groups={layout.chips}
            label={t("write.chips", { type: typeName.toLocaleLowerCase(i18n.lang) })}
            open={chip}
            onOpen={setChip}
            render={(field) => <FieldRow field={field} owner={owner} path={field.key} appearance="chip" />}
            nameOf={label}
          />
        ) : null}
        {rest.length > 0 ? <hr className="write-rule" /> : null}
        {rest.map(place)}
        {origin ? (
          <button type="button" className="write-back" data-testid="write-back" onClick={back}>
            <Icon name="arrowLeft" />
            {t("write.back")}
            <kbd aria-hidden="true">Esc</kbd>
          </button>
        ) : null}
      </div>
    </ElsewhereContext.Provider>
  );
}

/** The chips under the title: a row per group, each opening its field's editor. */
function Chips({
  groups,
  label,
  open,
  onOpen,
  render,
  nameOf,
}: {
  groups: ReturnType<typeof writeLayout>["chips"];
  label: string;
  open: string | null;
  onOpen: (key: string | null) => void;
  render: (field: FieldDef) => ReactNode;
  nameOf: (field: FieldDef) => string;
}) {
  const ctx = useForm();
  const buttons = useRef(new Map<string, HTMLButtonElement>());
  const openField = groups.flatMap((g) => g.fields).find((f) => f.key === open) ?? null;
  return (
    <div className="write-chips" role="group" aria-label={label} data-testid="write-chips">
      {groups.map((group, gi) => (
        <div key={group.group ?? "-"} className="write-chip-group" data-group={group.group ?? undefined}>
          {gi > 0 ? <span className="write-chip-separator" aria-hidden="true" /> : null}
          {group.fields.map((field) => (
            <Chip
              key={field.key}
              field={field}
              name={nameOf(field)}
              open={open === field.key}
              buttonRef={(el) => {
                if (el) buttons.current.set(field.key, el);
                else buttons.current.delete(field.key);
              }}
              onPress={() => onOpen(open === field.key ? null : field.key)}
            />
          ))}
        </div>
      ))}
      {openField ? (
        <ChipPopover
          key={openField.key}
          field={openField}
          name={nameOf(openField)}
          anchor={() => buttons.current.get(openField.key) ?? null}
          onClose={(refocus) => {
            onOpen(null);
            if (refocus) requestAnimationFrame(() => buttons.current.get(openField.key)?.focus());
          }}
        >
          {render(openField)}
        </ChipPopover>
      ) : null}
    </div>
  );
}

function isEmpty(value: JsonValue): boolean {
  if (value === null || value === "" || (Array.isArray(value) && value.length === 0)) return true;
  if (isRichText(value)) return value.content.length === 0;
  return false;
}

/** A chip's short value: a reference by its title, a list by its first and how many more, else the value as the form previews it. */
function ChipValue({ field, value }: { field: FieldDef; value: JsonValue }) {
  const { t } = useI18n();
  const first = Array.isArray(value) ? value[0] : value;
  const id = (field.kind === "ref" || field.kind === "refs") && isObject(first) && typeof first["id"] === "string" ? first["id"] : null;
  // A stub's own title first (what's published), else the title in the form's layer.
  const stub = isObject(first) && isObject(first["sys"]) && typeof first["sys"]["title"] === "string" ? first["sys"]["title"] : null;
  const read = useEntryTitle(stub === null ? id : null);
  const title = stub ?? read;
  if (field.kind === "ref" || field.kind === "refs") {
    const more = Array.isArray(value) && value.length > 1 ? ` ${t("write.chip.more", { count: value.length - 1 })}` : "";
    return (
      <span className="write-chip-value">
        {title ?? t("entry.untitled")}
        {more}
      </span>
    );
  }
  if (field.kind === "object" || field.kind === "component") {
    const fields = isObject(value) ? (isObject(value["fields"]) ? value["fields"] : value) : {};
    const text = Object.values(fields).find((v): v is string => typeof v === "string" && v.trim().length > 0);
    return text ? <span className="write-chip-value">{text}</span> : null;
  }
  return (
    <span className="write-chip-value">
      <ValuePreview field={field} value={value} />
    </span>
  );
}

function Chip({ field, name, open, buttonRef, onPress }: { field: FieldDef; name: string; open: boolean; buttonRef: (el: HTMLButtonElement | null) => void; onPress: () => void }) {
  const { t } = useI18n();
  const ctx = useForm();
  const value = useFormValueAt(field.key) ?? emptyValue(field);
  const empty = isEmpty(value);
  const attention = ctx.hasProblems(field.key) || ctx.heldAt(field.key).length > 0 || ctx.conflictAt(field.key) !== undefined || ctx.markerAt(field.key) !== undefined;
  const popover = `${idFor(field.key)}-chip`;
  return (
    <button
      type="button"
      ref={buttonRef}
      className={`write-chip${empty ? " write-chip-empty" : ""}`}
      aria-expanded={open}
      aria-controls={open ? popover : undefined}
      aria-haspopup="dialog"
      data-chip={field.key}
      data-attention={attention ? "" : undefined}
      data-testid={`write-chip-${field.key}`}
      onClick={onPress}
    >
      {empty ? (
        <>
          <Icon name="plus" />
          <span className="visually-hidden">{t("write.chip.add", { label: name })}</span>
          <span aria-hidden="true">{name}</span>
        </>
      ) : (
        <>
          <span className="write-chip-label">{name}</span>
          <span className="visually-hidden">: </span>
          <ChipValue field={field} value={value} />
        </>
      )}
      {attention ? (
        <>
          <Icon name="alert" className="write-chip-alert" />
          <span className="visually-hidden">, {t("write.chip.attention")}</span>
        </>
      ) : null}
    </button>
  );
}

/**
 * A chip's field in a popover under it: not modal (the document stays live), inside the form (so the preview's outline,
 * Go to field and saving work as for any row). Escape (unless the editor takes it), Done or a click outside closes it,
 * and focus goes back to the chip unless it moved on.
 */
function ChipPopover({ field, name, anchor, onClose, children }: { field: FieldDef; name: string; anchor: () => HTMLElement | null; onClose: (refocus: boolean) => void; children: ReactNode }) {
  const { t } = useI18n();
  const box = useRef<HTMLDivElement>(null);
  const titleId = `${idFor(field.key)}-chip-title`;
  const close = useRef(onClose);
  close.current = onClose;
  // The chip as of this render: kept in a ref, so placing and the listeners stay put while the form re-renders on
  // every edit (and focus moves into the popover once, when it opens).
  const anchorOf = useRef(anchor);
  anchorOf.current = anchor;
  const place = useCallback(() => {
    const el = box.current;
    const chip = anchorOf.current();
    if (!el || !chip) return;
    const room = { left: 0, top: 0, right: document.documentElement.clientWidth || window.innerWidth, bottom: stageBottom() };
    const region = chip.getBoundingClientRect();
    const size = { width: el.offsetWidth, height: el.offsetHeight };
    const below = placeOn("below", region, size, room);
    const at = below.covers && region.top - size.height - EDGE > room.top ? placeOn("above", region, size, room) : below;
    el.style.setProperty("left", `${Math.round(at.left)}px`);
    el.style.setProperty("top", `${Math.round(at.top)}px`);
    el.dataset["placed"] = "";
  }, []);
  useLayoutEffect(() => {
    place();
    whenDrawn(
      () => (box.current ? writable(box.current.querySelector(".field-surface-body") ?? box.current) : null),
      (el) => (el as HTMLElement).focus(),
      5,
    );
  }, [place]);
  useEffect(() => {
    const el = box.current;
    const grown = typeof ResizeObserver === "function" ? new ResizeObserver(place) : null;
    if (el) grown?.observe(el);
    window.addEventListener("resize", place);
    window.addEventListener("scroll", place, true);
    // A click outside (not on its chip, nor in a menu or picker the editor opened) closes it, focus staying where it went.
    const onDown = (event: PointerEvent) => {
      const target = event.target as Element | null;
      if (!target || el?.contains(target) || anchorOf.current()?.contains(target) || target.closest(".popover, [role='dialog'], [role='listbox'], .react-aria-Popover, .editor-tools")) return;
      close.current(false);
    };
    document.addEventListener("pointerdown", onDown, true);
    return () => {
      grown?.disconnect();
      window.removeEventListener("resize", place);
      window.removeEventListener("scroll", place, true);
      document.removeEventListener("pointerdown", onDown, true);
    };
  }, [place]);
  return (
    <div
      ref={box}
      id={`${idFor(field.key)}-chip`}
      className="field-surface field-popover write-chip-popover"
      role="dialog"
      aria-labelledby={titleId}
      data-testid="write-chip-popover"
      onKeyDown={(event) => {
        if (event.key !== "Escape" || event.nativeEvent.isComposing) return;
        // Something inside that is open takes Escape first (a picker, a list's menu, the text's / menu). The formatted
        // text itself has no use for it, though its editor always prevents the browser's (as in the field surface).
        const at = event.target as HTMLElement;
        const text = at.matches(".ProseMirror") && at.closest("[data-slash-open]") === null;
        if (event.defaultPrevented && !text) return;
        event.preventDefault();
        event.stopPropagation();
        close.current(true);
      }}
    >
      <header className="field-surface-head">
        <h2 id={titleId} className="field-surface-title">
          {name}
        </h2>
      </header>
      <div className="field-surface-body">{children}</div>
      <div className="field-surface-foot">
        <Button size="sm" variant="primary" onPress={() => close.current(true)} data-testid="write-chip-done">
          {t("write.chip.done")}
        </Button>
      </div>
    </div>
  );
}
