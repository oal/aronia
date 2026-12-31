// The last line of a component list written in place (docs/spec/13-admin.md#write-mode): `/` there opens the list's
// types (then the entry's other places), filtered as the person types; plain text starts an item of the list's
// text-like type when it has exactly one (a component whose only field is text), with the text moved into it; otherwise
// typing filters the menu. Where a finger is the pointer a tap on the line opens
// the same menu. A combobox: the line keeps focus and drives the menu (`aria-activedescendant`).
import { useEffect, useId, useRef, useState, type KeyboardEvent } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeDescription, typeLabel, type FieldDef } from "../../model/form.js";
import { isObject, type JsonObject } from "../../model/diff.js";
import { itemPath } from "../../model/patch.js";
import { textLikeType } from "../../model/writeMode.js";
import { useMediaQuery } from "../preview/layout.js";
import { focusInto } from "./focus.js";
import { useForm } from "../context.js";
import { useElsewhere } from "../elsewhere.js";
import { PLACE_BACK_EVENT } from "../richtext/events.js";
import { filterSlash, SlashMenu, slashMove, slashOptionId, type SlashItem } from "../slash.js";

type LineItem = SlashItem & { run: () => void };

/** A rich-text value holding one paragraph of text. */
function paragraphOf(text: string): JsonValue {
  return { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text }] }] };
}

export function ListLine({
  path,
  label,
  allowed,
  disabled = false,
  describedBy,
  onInsert,
}: {
  /** The list's path. */
  path: string;
  /** The list's label. */
  label: string;
  allowed: readonly string[];
  /** The actor may not add items here (a matched list under a grant limited to some languages). */
  disabled?: boolean;
  /** What says why it is disabled. */
  describedBy?: string | undefined;
  /**
   * Adds an item of a type at the end, with its first field's value given (the text typed), and puts the caret in it.
   * With text, returns a setter of that field, for what is typed before the caret gets there.
   */
  onInsert: (type: string, text?: { field: FieldDef; value: JsonValue; caret: number }) => ((value: JsonValue) => void) | undefined;
}) {
  const { t } = useI18n();
  const ctx = useForm();
  const elsewhere = useElsewhere();
  const input = useRef<HTMLInputElement>(null);
  const menuId = `${useId().replace(/:/g, "")}-line`;
  const [text, setText] = useState("");
  const [active, setActive] = useState(0);
  const textType = textLikeType(ctx.model, allowed);
  // An item made from typed text, until the caret moves into it: more keys typed meanwhile go on into its text, so a
  // fast typist doesn't start an item per key.
  const typing = useRef<{ text: string; set: (value: JsonValue) => void } | null>(null);
  const slash = text.startsWith("/");
  // Under a finger there is no `/` at hand: a tap opens the menu, until something is chosen, typed or left.
  const finger = useMediaQuery("(pointer: coarse)");
  const [tapped, setTapped] = useState(false);
  const open = !disabled && (slash || (text.length > 0 && textType === null) || (tapped && text.length === 0));
  const own: LineItem[] = allowed.map((type) => ({
    id: `type:${type}`,
    group: t("write.inList", { label }),
    icon: <Icon name="plus" />,
    label: typeLabel(ctx.model, type),
    hint: typeDescription(ctx.model, type),
    to: null,
    keywords: type.toLowerCase(),
    run: () => onInsert(type),
  }));
  const others: LineItem[] = elsewhere
    ? elsewhere.items(path).map((item) => ({
        ...item,
        group: elsewhere.heading,
        run: () => {
          const back = input.current;
          elsewhere.go(item, { path, restore: () => back?.focus() });
        },
      }))
    : [];
  const items = open ? filterSlash([...own, ...others], slash ? text.slice(1) : text) : [];
  const shown = Math.min(active, Math.max(0, items.length - 1));
  const announce = ctx.announce;
  const wasOpen = useRef(false);
  useEffect(() => {
    if (open && !wasOpen.current) announce(t("slash.opened", { count: items.length }));
    wasOpen.current = open;
  }, [open, items.length, announce, t]);

  // The keyboard and a scroll move the line: the menu stays beside it.
  const [, moved] = useState(0);
  useEffect(() => {
    if (!open) return;
    const onMove = () => moved((n) => n + 1);
    const view = window.visualViewport;
    document.addEventListener("scroll", onMove, { capture: true, passive: true });
    view?.addEventListener("resize", onMove);
    view?.addEventListener("scroll", onMove);
    return () => {
      document.removeEventListener("scroll", onMove, { capture: true });
      view?.removeEventListener("resize", onMove);
      view?.removeEventListener("scroll", onMove);
    };
  }, [open]);

  /** What the line holds now: plain text on a list with a text-like type makes an item of it (the text in it). */
  const take = (next: string) => {
    setTapped(false);
    if (!textType) {
      setText(next);
      setActive(0);
      return;
    }
    const valueOf = (typed: string) => (textType.field.kind === "richText" ? paragraphOf(typed) : typed);
    const made = typing.current;
    if (made && next.length > 0) {
      made.text += next;
      setText("");
      made.set(valueOf(made.text));
      return;
    }
    if (next.length > 0 && !next.startsWith("/")) {
      setText("");
      const set = onInsert(textType.type, { field: textType.field, value: valueOf(next), caret: next.length });
      typing.current = set ? { text: next, set } : null;
      return;
    }
    setText(next);
    setActive(0);
  };

  const choose = (item: LineItem) => {
    setTapped(false);
    setText("");
    setActive(0);
    item.run();
  };
  const onKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.nativeEvent.isComposing || disabled) return;
    if (open) {
      const moved = slashMove(event.key, shown, items.length);
      if (moved !== null && (event.key === "ArrowDown" || event.key === "ArrowUp")) {
        event.preventDefault();
        setActive(moved);
        return;
      }
      // Tab in a line only tapped moves on, as nothing was typed to choose by.
      if (event.key === "Enter" || (event.key === "Tab" && text.length > 0)) {
        const item = items[shown];
        if (item) {
          event.preventDefault();
          choose(item);
        }
        return;
      }
      if (event.key === "Escape") {
        // Taken here, so Escape doesn't also go back to where the person was.
        event.preventDefault();
        event.stopPropagation();
        setTapped(false);
        setText("");
        return;
      }
    }
    if (event.key === "Enter") event.preventDefault();
    if (event.key === "ArrowUp" && text.length === 0) {
      event.preventDefault();
      // Up from the line: into the list's last item, or with none, back to the place before the list.
      const items = ctx.valueAt(path);
      const last = Array.isArray(items) ? items[items.length - 1] : undefined;
      const key = isObject(last ?? null) && typeof (last as JsonObject)["key"] === "string" ? ((last as JsonObject)["key"] as string) : null;
      const body = key ? document.querySelector(`[data-item-path="${CSS.escape(itemPath(path, key))}"] .item-body`) : null;
      if (!body || !focusInto(body, "end")) event.currentTarget.dispatchEvent(new CustomEvent(PLACE_BACK_EVENT, { bubbles: true }));
    }
  };

  const hint = finger ? t(textType ? "write.line.tap.text" : "write.line.tap", { label }) : t(textType ? "write.line.text" : "write.line", { label });
  return (
    <div className="write-line" data-slash-open={open ? "" : undefined}>
      <input
        ref={input}
        className="write-line-input"
        type="text"
        role="combobox"
        aria-label={t("write.line.label", { label })}
        aria-expanded={open}
        aria-controls={menuId}
        aria-autocomplete="list"
        aria-describedby={describedBy}
        disabled={disabled}
        {...(open && items.length > 0 ? { "aria-activedescendant": slashOptionId(menuId, shown) } : {})}
        placeholder={hint}
        value={text}
        data-testid="write-line"
        onChange={(event) => {
          if (disabled) return;
          const next = event.target.value;
          // While a key is being composed (IME, a dead key), the line shows it; what it makes comes at the end.
          if ((event.nativeEvent as InputEvent).isComposing) {
            setText(next);
            return;
          }
          take(next);
        }}
        onCompositionEnd={(event) => !disabled && take(event.currentTarget.value)}
        onKeyDown={onKeyDown}
        onClick={() => (finger && !disabled ? setTapped(true) : undefined)}
        onBlur={() => {
          setTapped(false);
          typing.current = null;
          if (slash) setText("");
        }}
      />
      {open ? (
        <SlashMenu
          id={menuId}
          label={t("slash.label", { label })}
          items={items}
          active={shown}
          rect={input.current?.getBoundingClientRect() ?? null}
          onActive={setActive}
          onPick={(item) => choose(item)}
        />
      ) : null}
    </div>
  );
}
