// The last line of a component list written in place (docs/spec/13-admin.md#write-mode): `/` there opens the list's
// types (then the entry's other places), filtered as the person types; plain text starts an item of the list's
// text-like type when it has exactly one (a component whose only field is text), with the text moved into it; otherwise
// typing filters the menu. A combobox: the line keeps focus and drives the menu (`aria-activedescendant`).
import { useEffect, useId, useRef, useState, type KeyboardEvent } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeDescription, typeLabel, type FieldDef } from "../../model/form.js";
import { textLikeType } from "../../model/writeMode.js";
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
  onInsert,
}: {
  /** The list's path. */
  path: string;
  /** The list's label. */
  label: string;
  allowed: readonly string[];
  /** Adds an item of a type at the end, with its first field's value given (the text typed), and puts the caret in it. */
  onInsert: (type: string, text?: { field: FieldDef; value: JsonValue; caret: number }) => void;
}) {
  const { t } = useI18n();
  const ctx = useForm();
  const elsewhere = useElsewhere();
  const input = useRef<HTMLInputElement>(null);
  const menuId = `${useId().replace(/:/g, "")}-line`;
  const [text, setText] = useState("");
  const [active, setActive] = useState(0);
  const textType = textLikeType(ctx.model, allowed);
  const slash = text.startsWith("/");
  const open = slash || (text.length > 0 && textType === null);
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

  const choose = (item: LineItem) => {
    setText("");
    setActive(0);
    item.run();
  };
  const onKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.nativeEvent.isComposing) return;
    if (open) {
      const moved = slashMove(event.key, shown, items.length);
      if (moved !== null && (event.key === "ArrowDown" || event.key === "ArrowUp")) {
        event.preventDefault();
        setActive(moved);
        return;
      }
      if (event.key === "Enter" || event.key === "Tab") {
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
        setText("");
        return;
      }
    }
    if (event.key === "Enter") event.preventDefault();
    if (event.key === "ArrowUp" && text.length === 0) {
      event.preventDefault();
      event.currentTarget.dispatchEvent(new CustomEvent(PLACE_BACK_EVENT, { bubbles: true }));
    }
  };

  const hint = textType ? t("write.line.text", { label }) : t("write.line", { label });
  return (
    <div className="write-line">
      <input
        ref={input}
        className="write-line-input"
        type="text"
        role="combobox"
        aria-label={t("write.line.label", { label })}
        aria-expanded={open}
        aria-controls={menuId}
        aria-autocomplete="list"
        {...(open && items.length > 0 ? { "aria-activedescendant": slashOptionId(menuId, shown) } : {})}
        placeholder={hint}
        value={text}
        data-testid="write-line"
        onChange={(event) => {
          const next = event.target.value;
          // Plain text on a list with a text-like type: an item of it, with the text, the caret at its end.
          if (textType && next.length > 0 && !next.startsWith("/")) {
            setText("");
            const value = textType.field.kind === "richText" ? paragraphOf(next) : next;
            onInsert(textType.type, { field: textType.field, value, caret: next.length });
            return;
          }
          setText(next);
          setActive(0);
        }}
        onKeyDown={onKeyDown}
        onBlur={() => {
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
