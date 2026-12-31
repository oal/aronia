// The built-in editors for plain values (docs/spec/13-admin.md#field-editors): text in its formats, numbers, toggles,
// dates and times, slugs, enums, lists, points and JSON, plus how any value reads when it is shown rather than edited
// (a conflict's two sides, a field without an editor). Each is a `FieldEditorProps` component the registry names; none
// decides a content rule: a value that isn't a value yet (half a number, unparsed JSON, a slug with a character it can't
// hold) waits in the input, said so, and is sent once it is one.
import { Fragment, useEffect, useId, useMemo, useRef, useState, type ChangeEvent, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import type { BlockNode, RichText as RichTextValue } from "@aronia-cms/richtext";
import { ComponentBox, FieldValue, JsonView, ReferenceAddresses, useReferenceAddresses, type Titles } from "../components/FieldDiff.js";
import { ReviewText } from "../components/ReviewText.js";
import { useSite } from "../app.js";
import { Button, InputError } from "../components/ui.js";
import { useUnreadable } from "../components/unreadable.js";
import { useI18n } from "../i18n/i18n.js";
import { canonical, isObject, isReference, isRichText, referencedIds } from "../model/diff.js";
import { enumLabel, typeLabel, type FieldDef, type FormModel } from "../model/form.js";
import { isValidSlug, slugify } from "../model/slug.js";
import { useNewer, useUnfinished } from "./unfinished.js";
import { hostOf, originOf } from "../model/site.js";
import { useForm, useFormValueAt, type FormContextValue } from "./context.js";
import type { FieldEditorProps } from "./registry.js";

/** A text input's value: a string, or empty for none. */
function textOf(value: JsonValue | undefined): string {
  return typeof value === "string" ? value : value === null || value === undefined ? "" : String(value);
}

/** Empty text is null where the field takes null, else the empty string (the core counts it as missing). */
function emptyText(field: FieldDef, text: string): JsonValue {
  return text.length === 0 && field.nullable ? null : text;
}

/**
 * Text the input holds while it isn't a value yet (a half-typed number, unparsed JSON), kept until the value from
 * outside changes (a write's answer, someone else's change taken). `whole`: the whole value, for a part of one.
 */
function useDraftText(outside: string, whole = outside): [string, (text: string) => void] {
  const [text, setText] = useState(outside);
  useNewer(whole, () => setText(outside));
  return [
    text,
    (next: string) => {
      setText(next);
    },
  ];
}

function inputProps(p: FieldEditorProps) {
  return {
    id: p.id,
    "aria-describedby": p.describedBy,
    "aria-invalid": p.invalid || undefined,
    readOnly: p.readOnly,
    onBlur: p.onBlur,
    ...(p.placeholder && !p.readOnly ? { placeholder: p.placeholder } : {}),
  };
}

const INPUT_TYPES: { readonly [format: string]: string } = { email: "email", url: "url", tel: "tel", uri: "url" };

/**
 * Takes the line breaks out of a textarea whose value is one line, however they came in (pasted, dropped, Shift+Enter): one
 * between words becomes a space, and one where the typing goes on is left out, as an input does. In the textarea itself,
 * so that it already holds what React gives it and the caret stays where the person is writing.
 */
function onOneLine(el: HTMLTextAreaElement): string {
  if (/[\r\n]/.test(el.value)) {
    const oneLine = (text: string) => text.replace(/\s*[\r\n]+\s*/g, " ");
    const before = oneLine(el.value.slice(0, el.selectionEnd).replace(/[\r\n]+$/, ""));
    el.value = before + oneLine(el.value.slice(el.selectionEnd));
    el.setSelectionRange(before.length, before.length);
  }
  return el.value;
}

export function TextEditor(p: FieldEditorProps) {
  const text = textOf(p.value);
  const props = inputProps(p);
  const max = p.field.constraints.maxLength;
  // A value with line breaks gets a textarea even without [MultiLine]: an input shows its lines run together and drops
  // the breaks on the next keystroke.
  // The title of write mode gets one too, so a long title wraps on a phone. It still holds one line.
  const lines = p.field.multiLine || text.includes("\n");
  if (lines || (p.appearance === "title" && !p.field.format)) {
    return (
      <textarea
        {...props}
        className="input textarea"
        rows={p.appearance === "lede" || p.appearance === "title" ? 1 : Math.min(8, Math.max(3, Math.ceil((max ?? 200) / 100)))}
        value={text}
        onChange={(e) => p.onChange(emptyText(p.field, lines ? e.target.value : onOneLine(e.target)))}
      />
    );
  }
  return (
    <input
      {...props}
      className="input"
      type={INPUT_TYPES[p.field.format ?? ""] ?? "text"}
      value={text}
      spellCheck={p.field.format ? false : undefined}
      onChange={(e) => p.onChange(emptyText(p.field, e.target.value))}
    />
  );
}

const HEX = /^#[0-9a-fA-F]{6}$/;

/** `[Format("color")]`: the text (any CSS color the model allows) with a picker beside it for hex colors. */
export function ColorEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const text = textOf(p.value);
  return (
    <div className="color-editor">
      <input
        type="color"
        className="color-swatch"
        aria-label={t("editor.color.pick", { label: p.label })}
        value={HEX.test(text) ? text.toLowerCase() : "#000000"}
        disabled={p.readOnly}
        onChange={(e) => p.onChange(e.target.value)}
        onBlur={p.onBlur}
      />
      <input {...inputProps(p)} className="input" type="text" spellCheck={false} value={text} onChange={(e) => p.onChange(emptyText(p.field, e.target.value))} />
    </div>
  );
}

/** Joins the ids that describe a control, leaving out the empty ones. */
function described(...ids: (string | null | undefined)[]): string | undefined {
  const list = ids.filter((id): id is string => typeof id === "string" && id.length > 0);
  return list.length > 0 ? list.join(" ") : undefined;
}

const NUMBER = /^-?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?$/;
const DECIMAL = /^-?\d+(?:\.\d+)?$/;

/** A number: typed as text (so a half-typed one stays), sent once it is a number; whole numbers for integer formats. */
export function NumberEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const outside = typeof p.value === "number" ? String(p.value) : "";
  const [text, setText] = useDraftText(outside);
  const errorId = useId();
  const whole = p.field.format === "int32" || p.field.format === "int64";
  const trimmed = text.trim().replace(",", ".");
  const bad = trimmed.length > 0 && (!NUMBER.test(trimmed) || (whole && !Number.isInteger(Number(trimmed))));
  useUnfinished(bad);
  return (
    <>
      <input
        {...inputProps(p)}
        aria-invalid={p.invalid || bad || undefined}
        aria-describedby={described(p.describedBy, bad ? errorId : null)}
        className="input input-number"
        type="text"
        inputMode={whole ? "numeric" : "decimal"}
        value={text}
        onChange={(e) => {
          const next = e.target.value;
          setText(next);
          const n = next.trim().replace(",", ".");
          if (n.length === 0) p.onChange(null);
          else if (NUMBER.test(n) && (!whole || Number.isInteger(Number(n)))) p.onChange(Number(n));
        }}
      />
      {bad ? <InputError id={errorId}>{whole ? t("editor.number.whole") : t("editor.number.invalid")}</InputError> : null}
    </>
  );
}

/** A decimal keeps its string ("19.99"), so no digit is lost to floating point. */
export function DecimalEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const outside = typeof p.value === "string" ? p.value : typeof p.value === "number" ? String(p.value) : "";
  const [text, setText] = useDraftText(outside);
  const errorId = useId();
  const trimmed = text.trim().replace(",", ".");
  const bad = trimmed.length > 0 && !DECIMAL.test(trimmed);
  useUnfinished(bad);
  return (
    <>
      <input
        {...inputProps(p)}
        aria-invalid={p.invalid || bad || undefined}
        aria-describedby={described(p.describedBy, bad ? errorId : null)}
        className="input input-number"
        type="text"
        inputMode="decimal"
        value={text}
        onChange={(e) => {
          const next = e.target.value;
          setText(next);
          const n = next.trim().replace(",", ".");
          if (n.length === 0) p.onChange(null);
          else if (DECIMAL.test(n)) p.onChange(n);
        }}
      />
      {bad ? <InputError id={errorId}>{t("editor.decimal.invalid")}</InputError> : null}
    </>
  );
}

/** A toggle (a checkbox with the switch role). */
export function BooleanEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const on = p.value === true;
  return (
    <label className="switch">
      <input
        id={p.id}
        type="checkbox"
        role="switch"
        className="switch-input"
        checked={on}
        aria-describedby={p.describedBy}
        disabled={p.readOnly}
        onChange={(e) => {
          p.onChange(e.target.checked);
          p.onBlur();
        }}
      />
      <span className="switch-track" aria-hidden="true">
        <span className="switch-thumb" />
      </span>
      <span className="switch-state" aria-hidden="true">
        {on ? t("editor.yes") : t("editor.no")}
      </span>
    </label>
  );
}

/**
 * What a date input shows and does. A year is typed digit by digit, and 2 is a year to the browser: one before 1000 waits here,
 * unsaved, until the field is left.
 */
function useTypedYear(p: FieldEditorProps, value: string, read: (text: string) => string | null) {
  const [typed, setTyped] = useState<string | null>(null);
  useUnfinished(typed !== null);
  return {
    value: typed ?? value,
    onChange: (e: ChangeEvent<HTMLInputElement>) => {
      const text = e.target.value;
      const early = /^0\d{3}-/.test(text);
      setTyped(early ? text : null);
      if (!early) p.onChange(read(text));
    },
    onBlur: () => {
      if (typed !== null) {
        p.onChange(read(typed));
        setTyped(null);
      }
      p.onBlur?.();
    },
  };
}

export function DateEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const typed = useTypedYear(p, textOf(p.value), (text) => (text.length > 0 ? text : null));
  const unreadable = useUnreadable(typed.value);
  const errorId = useId();
  useUnfinished(unreadable.bad);
  return (
    <>
      <input
        {...inputProps(p)}
        {...typed}
        {...unreadable.on}
        onBlur={(e) => {
          typed.onBlur();
          unreadable.on.onBlur(e);
        }}
        aria-invalid={p.invalid || unreadable.bad || undefined}
        aria-describedby={described(p.describedBy, unreadable.bad ? errorId : null)}
        className="input input-date"
        type="date"
      />
      {unreadable.bad ? <InputError id={errorId}>{t("date.unreadable")}</InputError> : unreadable.held ? <InputError held>{t("date.unreadable")}</InputError> : null}
    </>
  );
}

/** A time of day, stored as HH:mm:ss. */
export function TimeEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const text = textOf(p.value);
  const unreadable = useUnreadable(text);
  const errorId = useId();
  useUnfinished(unreadable.bad);
  return (
    <>
      <input
        {...inputProps(p)}
        {...unreadable.on}
        onBlur={(e) => {
          p.onBlur?.();
          unreadable.on.onBlur(e);
        }}
        aria-invalid={p.invalid || unreadable.bad || undefined}
        aria-describedby={described(p.describedBy, unreadable.bad ? errorId : null)}
        className="input input-date"
        type="time"
        step={1}
        value={text}
        onChange={(e) => {
          const v = e.target.value;
          p.onChange(v.length === 0 ? null : v.length === 5 ? `${v}:00` : v);
        }}
      />
      {unreadable.bad ? <InputError id={errorId}>{t("time.unreadable")}</InputError> : unreadable.held ? <InputError held>{t("time.unreadable")}</InputError> : null}
    </>
  );
}

function pad(n: number, digits = 2): string {
  return String(n).padStart(digits, "0");
}

/** An instant (UTC) as the browser's local date and time, for a datetime-local input. */
export function toLocalInput(value: JsonValue | undefined): string {
  if (typeof value !== "string") return "";
  const d = new Date(value);
  if (Number.isNaN(d.getTime())) return "";
  // Four digits, also for the year 2 on the way to 2027: the browser empties the field for any other text.
  return `${pad(d.getFullYear(), 4)}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

/** A datetime-local value (the browser's time zone) as an instant in UTC (`2027-03-01T08:30:00Z`). */
export function fromLocalInput(text: string): string | null {
  if (text.length === 0) return null;
  const d = new Date(text);
  if (Number.isNaN(d.getTime())) return null;
  return d.toISOString().replace(/\.\d{3}Z$/, "Z");
}

/** An instant: shown and typed in the browser's time zone, stored in UTC. */
export function InstantEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const zoneId = useId();
  const errorId = useId();
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  const typed = useTypedYear(p, toLocalInput(p.value), fromLocalInput);
  const unreadable = useUnreadable(typed.value);
  useUnfinished(unreadable.bad);
  return (
    <>
      <input
        {...inputProps(p)}
        {...typed}
        {...unreadable.on}
        onBlur={(e) => {
          typed.onBlur();
          unreadable.on.onBlur(e);
        }}
        aria-invalid={p.invalid || unreadable.bad || undefined}
        aria-describedby={described(p.describedBy, zoneId, unreadable.bad ? errorId : null)}
        className="input input-date"
        type="datetime-local"
      />
      {unreadable.bad ? <InputError id={errorId}>{t("instant.unreadable")}</InputError> : unreadable.held ? <InputError held>{t("instant.unreadable")}</InputError> : null}
      <p className="field-hint" id={zoneId}>
        {t("editor.instant.zone", { zone })}
      </p>
    </>
  );
}

/** A slug: made from the title while the entry is new and the slug wasn't changed by hand; editable. */
export function SlugEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const ctx = useForm();
  const errorId = useId();
  const titleKey = ctx.model.types.get(ctx.entryType)?.titleField ?? null;
  const title = useFormValueAt(titleKey);
  const fromTitle = typeof title === "string" ? slugify(title) : "";
  const text = textOf(p.value);
  const [draft, setDraft] = useDraftText(text);
  const [typing, setTyping] = useState(false);
  const invalid = draft.length > 0 && !isValidSlug(draft);
  useUnfinished(invalid && draft !== text);
  // `hello-` on the way to `hello-world` isn't a mistake yet.
  const bad = invalid && !(typing && isValidSlug(`${draft}a`));
  // The message's room is taken as soon as the slug can't be saved and then kept, so leaving the field or coming back to
  // it moves nothing that is being pressed.
  const [held, setHeld] = useState(false);
  if (invalid && !held) setHeld(true);
  const apply = (value: string) => {
    setDraft(value);
    p.onChange(value);
  };
  const prefix = useSlugPrefix(ctx.site, ctx.session.sys.address ?? null, ctx.session.target.locale ?? null);
  return (
    <div className="slug-editor">
      <div className={`slug-box${p.readOnly ? " slug-box-readonly" : ""}${p.invalid || bad ? " slug-box-invalid" : ""}`}>
        {prefix ? (
          <span className="slug-prefix" aria-hidden="true" title={prefix.host + prefix.dir}>
            <span className="slug-host">{prefix.host}</span>
            <span className="slug-dir">{prefix.dir}</span>
          </span>
        ) : null}
        <input
          {...inputProps(p)}
          aria-invalid={p.invalid || bad || undefined}
          aria-describedby={described(p.describedBy, bad ? errorId : null)}
          className="input slug-input"
          type="text"
          spellCheck={false}
          autoCapitalize="off"
          value={draft}
          onFocus={() => setTyping(true)}
          onBlur={() => {
            setTyping(false);
            p.onBlur();
          }}
          onChange={(e) => {
            const next = e.target.value;
            setTyping(true);
            setDraft(next);
            if (next.length === 0 || isValidSlug(next)) p.onChange(next);
          }}
        />
      </div>
      {bad ? <InputError id={errorId}>{t("editor.slug.invalid")}</InputError> : held ? <InputError held>{t("editor.slug.invalid")}</InputError> : null}
      {ctx.slugAuto && fromTitle.length > 0 ? (
        <p className="field-hint">{t("editor.slug.auto")}</p>
      ) : fromTitle.length > 0 && fromTitle !== draft && !p.readOnly ? (
        <Button size="sm" variant="quiet" onPress={() => apply(fromTitle)}>
          {t("editor.slug.fromTitle")}
        </Button>
      ) : null}
    </div>
  );
}

/**
 * What comes before the slug in the page's address, shown in front of the field: the host of the site's origin (the
 * form's locale's own with a host per locale) and the path of the page's place (its address without the slug). A page
 * with no address yet shows none (where it will be isn't known until it has one). Short of room, the host gives way
 * before the path.
 */
function useSlugPrefix(siteId: string | null, url: string | null, locale: string | null): { host: string; dir: string } | null {
  const { sites } = useSite();
  const site = sites.find((s) => s.id === siteId);
  const origin = site ? originOf(site, locale) : null;
  if (origin === null || !url) return null;
  const host = hostOf(origin);
  try {
    return { host, dir: new URL(url, origin).pathname.replace(/[^/]*\/?$/, "") || "/" };
  } catch {
    return { host, dir: "/" };
  }
}

/** An enum: radios for up to five members, else a select; the member labels from the manifest. */
export function EnumEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const ctx = useForm();
  const name = p.field.enum ?? "";
  const members = ctx.model.enums.get(name)?.values ?? [];
  const current = typeof p.value === "string" ? p.value : null;
  const allowNone = p.field.nullable || !p.field.required;
  const groupName = useId();
  if (members.length <= 5) {
    return (
      <div className="radios" role="radiogroup" id={p.id} aria-describedby={p.describedBy} aria-label={p.label}>
        {members.map((member) => (
          <label key={member} className="radio">
            <input
              type="radio"
              name={groupName}
              value={member}
              checked={current === member}
              disabled={p.readOnly}
              onChange={() => {
                p.onChange(member);
                p.onBlur();
              }}
            />
            <span>{enumLabel(ctx.model, name, member)}</span>
          </label>
        ))}
        {allowNone && p.field.nullable ? (
          <label className="radio">
            <input
              type="radio"
              name={groupName}
              value=""
              checked={current === null}
              disabled={p.readOnly}
              onChange={() => {
                p.onChange(null);
                p.onBlur();
              }}
            />
            <span>{t("editor.enum.none")}</span>
          </label>
        ) : null}
      </div>
    );
  }
  return (
    <select
      id={p.id}
      className="input select"
      aria-describedby={p.describedBy}
      aria-invalid={p.invalid || undefined}
      disabled={p.readOnly}
      value={current ?? ""}
      onChange={(e) => {
        p.onChange(e.target.value.length > 0 ? e.target.value : null);
        p.onBlur();
      }}
    >
      {current === null || p.field.nullable ? <option value="">{t("editor.enum.none")}</option> : null}
      {members.map((member) => (
        <option key={member} value={member}>
          {enumLabel(ctx.model, name, member)}
        </option>
      ))}
    </select>
  );
}

/** The value of one list item typed as text: a number for number items, the text otherwise. */
function listItem(kind: string, text: string): JsonValue | undefined {
  if (kind === "number") return NUMBER.test(text.trim()) ? Number(text.trim()) : undefined;
  return text;
}

const ITEM_INPUT: { readonly [kind: string]: string } = { date: "date", time: "time", number: "text" };

/** A list of plain values: chips for short text, rows for anything else. */
export function ListEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const items = Array.isArray(p.value) ? p.value : [];
  const kind = p.field.item?.kind ?? "text";
  const [adding, setAdding] = useState("");
  useUnfinished(adding.trim().length > 0);
  const addId = useId();
  const add = () => {
    const value = listItem(kind, adding);
    if (adding.trim().length === 0 || value === undefined) return;
    p.onChange([...items, value]);
    setAdding("");
  };
  const chips = kind === "text" && !p.field.item?.format;
  return (
    <div className="list-editor" id={p.id}>
      {chips ? (
        <ul className="chips" aria-label={p.label}>
          {items.map((item, i) => (
            <li key={`${i}-${canonical(item)}`} className="chip chip-removable">
              <span>{textOf(item)}</span>
              {p.readOnly ? null : (
                <button
                  type="button"
                  className="chip-remove"
                  aria-label={t("editor.list.removeValue", { value: textOf(item) })}
                  onClick={() => {
                    p.onChange(items.filter((_, j) => j !== i));
                    p.onBlur();
                  }}
                >
                  ×
                </button>
              )}
            </li>
          ))}
        </ul>
      ) : (
        <ol className="list-rows">
          {items.map((item, i) => (
            <li key={i} className="list-row">
              <input
                className="input"
                type={ITEM_INPUT[kind] ?? "text"}
                aria-label={t("editor.list.item", { label: p.label, position: i + 1 })}
                readOnly={p.readOnly}
                value={textOf(item)}
                onChange={(e) => {
                  const value = listItem(kind, e.target.value);
                  if (value !== undefined) p.onChange(items.map((old, j) => (j === i ? value : old)));
                }}
                onBlur={p.onBlur}
              />
              {p.readOnly ? null : (
                <Button
                  size="sm"
                  variant="quiet"
                  aria-label={t("editor.list.removeValue", { value: textOf(item) || String(i + 1) })}
                  onPress={() => {
                    p.onChange(items.filter((_, j) => j !== i));
                    p.onBlur();
                  }}
                >
                  {t("editor.remove")}
                </Button>
              )}
            </li>
          ))}
        </ol>
      )}
      {p.readOnly ? null : (
        <div className="list-add">
          <label className="visually-hidden" htmlFor={addId}>
            {t("editor.list.newValue", { label: p.label })}
          </label>
          <input
            id={addId}
            className="input"
            type={ITEM_INPUT[kind] ?? "text"}
            value={adding}
            aria-describedby={p.describedBy}
            onChange={(e) => setAdding(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter") {
                e.preventDefault();
                add();
              }
            }}
            onBlur={p.onBlur}
          />
          <Button size="sm" onPress={add}>
            {t("editor.list.add")}
          </Button>
        </div>
      )}
    </div>
  );
}

/** A point: latitude and longitude, sent when both are numbers in range (or both empty, for none). */
export function GeoEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const point = isObject(p.value) ? p.value : null;
  const outside = [point?.["lat"], point?.["lng"]].map((n) => (typeof n === "number" ? String(n) : "")) as [string, string];
  const [lat, setLat] = useDraftText(outside[0], outside.join());
  const [lng, setLng] = useDraftText(outside[1], outside.join());
  const errorId = useId();
  const lngId = `${p.id}-lng`;
  const parse = (text: string, limit: number): number | null | undefined => {
    const n = text.trim().replace(",", ".");
    if (n.length === 0) return null;
    if (!NUMBER.test(n)) return undefined;
    const v = Number(n);
    return Math.abs(v) <= limit ? v : undefined;
  };
  const a = parse(lat, 90);
  const b = parse(lng, 180);
  const bad = a === undefined || b === undefined;
  // Half a position isn't one.
  useUnfinished(bad || (a === null) !== (b === null));
  const send = (latText: string, lngText: string) => {
    const x = parse(latText, 90);
    const y = parse(lngText, 180);
    if (x === null && y === null) p.onChange(null);
    else if (typeof x === "number" && typeof y === "number") p.onChange({ lat: x, lng: y });
  };
  return (
    <div className="geo-editor">
      <div className="geo-part">
        <label className="field-sublabel" htmlFor={p.id}>
          {t("editor.geo.lat")}
        </label>
        <input
          id={p.id}
          className="input input-number"
          inputMode="decimal"
          readOnly={p.readOnly}
          aria-describedby={described(p.describedBy, bad ? errorId : null)}
          aria-invalid={p.invalid || a === undefined || undefined}
          value={lat}
          onChange={(e) => {
            setLat(e.target.value);
            send(e.target.value, lng);
          }}
          onBlur={p.onBlur}
        />
      </div>
      <div className="geo-part">
        <label className="field-sublabel" htmlFor={lngId}>
          {t("editor.geo.lng")}
        </label>
        <input
          id={lngId}
          className="input input-number"
          inputMode="decimal"
          readOnly={p.readOnly}
          aria-describedby={described(p.describedBy, bad ? errorId : null)}
          aria-invalid={p.invalid || b === undefined || undefined}
          value={lng}
          onChange={(e) => {
            setLng(e.target.value);
            send(lat, e.target.value);
          }}
          onBlur={p.onBlur}
        />
      </div>
      {bad ? <InputError id={errorId}>{t("editor.geo.invalid")}</InputError> : null}
    </div>
  );
}

/** Why a text isn't JSON; null for JSON, and for none. */
function jsonError(text: string): string | null {
  if (text.trim().length === 0) return null;
  try {
    JSON.parse(text);
    return null;
  } catch (err) {
    return err instanceof Error ? err.message : String(err);
  }
}

/** JSON in a code textarea, sent once it parses. */
export function JsonEditor(p: FieldEditorProps) {
  const { t } = useI18n();
  const outside = p.value === null || p.value === undefined ? "" : JSON.stringify(p.value, null, 2);
  const [text, setText] = useDraftText(outside);
  // Read from the text, so it goes when a newer value replaces that.
  const error = useMemo(() => jsonError(text), [text]);
  useUnfinished(error !== null);
  const errorId = useId();
  return (
    <>
      <textarea
        {...inputProps(p)}
        aria-invalid={p.invalid || error !== null || undefined}
        aria-describedby={described(p.describedBy, error ? errorId : null)}
        className="input textarea code"
        rows={Math.min(16, Math.max(4, text.split("\n").length))}
        spellCheck={false}
        value={text}
        onChange={(e) => {
          const next = e.target.value;
          setText(next);
          if (jsonError(next) === null) p.onChange(next.trim().length === 0 ? null : (JSON.parse(next) as JsonValue));
        }}
      />
      {error ? <InputError id={errorId}>{t("editor.json.invalid", { message: error })}</InputError> : null}
    </>
  );
}

/** A value with no editor (a module's field type before it registers one): read-only JSON. */
export function JsonReadOnly(p: FieldEditorProps) {
  const text = p.value === null || p.value === undefined ? "" : JSON.stringify(p.value, null, 2);
  return <textarea id={p.id} className="input textarea code" aria-describedby={p.describedBy} readOnly rows={Math.min(12, Math.max(2, text.split("\n").length))} value={text} />;
}

function richBlocks(value: RichTextValue, model: FormModel): ReactNode[] {
  return (value.content as readonly { type: string; attrs?: unknown }[]).map((node, i) => {
    if (node.type === "component") {
      return (
        <div key={i} className="rich-component">
          <ComponentBox item={node.attrs as JsonValue} model={model} titles={new Map()} />
        </div>
      );
    }
    const doc: RichTextValue = { type: "doc", attrs: { schemaVersion: 1 }, content: [node as unknown as BlockNode] };
    return <ReviewText key={i} value={doc} />;
  });
}

/** Rich text as the site renders it, its components as boxes: while the editor loads, or when it couldn't. */
export function RichTextReadOnly(p: FieldEditorProps & { note?: string }) {
  const { t } = useI18n();
  const ctx = useForm();
  const value = isRichText(p.value) ? (p.value as unknown as RichTextValue) : null;
  return (
    <div className="rich-readonly" id={p.id} tabIndex={0} aria-describedby={described(p.describedBy, p.note ? `${p.id}-note` : null)}>
      {value && value.content.length > 0 ? <div className="rich-text">{richBlocks(value, ctx.model)}</div> : <p className="muted">{t("editor.richText.empty")}</p>}
      {p.note ? (
        <p className="field-hint" id={`${p.id}-note`}>
          {p.note}
        </p>
      ) : null}
    </div>
  );
}

function referenceTitle(value: JsonValue | undefined): string | null {
  if (!isReference(value)) return null;
  const sys = value["sys"];
  return isObject(sys) && typeof sys["title"] === "string" ? sys["title"] : null;
}

/** The titles and addresses of the entries these values reference: from the stubs themselves, else what the form read. */
function previewTitles(ctx: FormContextValue, values: readonly (JsonValue | undefined | null)[]): Titles {
  const ids = new Set<string>();
  const stubs = new Map<string, { title: string | null; type: string | null; url: string | null }>();
  const scan = (value: JsonValue | undefined | null) => {
    if (Array.isArray(value)) {
      for (const item of value) scan(item);
    } else if (isObject(value)) {
      if (isReference(value)) {
        const sys = isObject(value["sys"]) ? value["sys"] : null;
        const title = typeof sys?.["title"] === "string" ? sys["title"] : null;
        const url = typeof sys?.["url"] === "string" ? sys["url"] : null;
        const type = typeof value["type"] === "string" ? value["type"] : null;
        const known = stubs.get(value.id);
        stubs.set(value.id, { title: title ?? known?.title ?? null, type: type ?? known?.type ?? null, url: url ?? known?.url ?? null });
        ids.add(value.id);
      }
      for (const [key, item] of Object.entries(value)) if (key !== "id") scan(item);
    }
  };
  for (const value of values) scan(value);
  for (const value of values) referencedIds(value ?? undefined, ids);
  const titles = new Map<string, { title: string | null; type: string | null; url: string | null }>();
  for (const id of ids) {
    const stub = stubs.get(id);
    const known = ctx.titles.get(id);
    titles.set(id, { title: stub?.title ?? known?.title ?? id, type: stub?.type ?? known?.type ?? null, url: stub?.url ?? known?.url ?? null });
  }
  return titles;
}

/** The addresses to show for the references on both sides of a conflict (or a marker), by id. */
export function ConflictReferences({ ctx, values, children }: { ctx: FormContextValue; values: readonly (JsonValue | undefined | null)[]; children: ReactNode }) {
  const titles = useMemo(() => previewTitles(ctx, values), [ctx, values]);
  return (
    <ReferenceAddresses values={values} titles={titles}>
      {children}
    </ReferenceAddresses>
  );
}

function PreviewReference({ ctx, value }: { ctx: FormContextValue; value: JsonValue | undefined }) {
  const { t } = useI18n();
  const address = useReferenceAddresses()?.get(isReference(value) ? value.id : "");
  if (!isReference(value)) return null;
  return (
    <span>
      {referenceTitle(value) ?? ctx.titles.get(value.id)?.title ?? t("entry.untitled")}
      {address ? <span className="reference-address"> ({address})</span> : null}
    </span>
  );
}

/** A value shown, not edited: one side of a conflict. */
export function ValuePreview({ field, value }: { field: FieldDef; value: JsonValue | undefined }) {
  const { t } = useI18n();
  const ctx = useForm();
  if (value === null || value === undefined || (Array.isArray(value) && value.length === 0)) return <span className="muted">{t("editor.empty")}</span>;
  switch (field.kind) {
    case "boolean":
      return <span>{value === true ? t("editor.yes") : t("editor.no")}</span>;
    case "enum":
      return <span>{typeof value === "string" ? enumLabel(ctx.model, field.enum ?? "", value) : <JsonView value={value} />}</span>;
    case "ref":
    case "asset":
      return <PreviewReference ctx={ctx} value={value} />;
    case "refs": {
      const items = Array.isArray(value) ? value : [];
      return (
        <span>
          {items.map((v, i) => (
            <Fragment key={isReference(v) ? v.id : i}>
              {i > 0 ? ", " : null}
              <PreviewReference ctx={ctx} value={v} />
            </Fragment>
          ))}
        </span>
      );
    }
    case "link": {
      if (!isObject(value)) return <JsonView value={value} />;
      if (value["kind"] === "external") return <span>{textOf(value["href"])}</span>;
      if (value["kind"] === "internal" && isReference(value["ref"])) return <PreviewReference ctx={ctx} value={value["ref"]} />;
      return <span>{referenceTitle(value["ref"]) ?? textOf(value["url"])}</span>;
    }
    case "components":
    case "objects":
      return (
        <span>
          {t("editor.items", { count: Array.isArray(value) ? value.length : 0 })}
          {Array.isArray(value) && field.kind === "components"
            ? ` (${value.map((i) => (isObject(i) && typeof i["type"] === "string" ? typeLabel(ctx.model, i["type"]) : "")).join(", ")})`
            : ""}
        </span>
      );
    case "richText":
      return isRichText(value) ? <div className="rich-text">{richBlocks(value as unknown as RichTextValue, ctx.model)}</div> : <JsonView value={value} />;
    case "instant":
      return <span>{typeof value === "string" ? new Date(value).toLocaleString() : String(value)}</span>;
    case "object":
    case "component":
      return <FieldValue value={value} def={field} model={ctx.model} />;
    default:
      return <JsonView value={value} />;
  }
}
