// The `/` and `@` menus' listbox (docs/spec/13-admin.md#the--menu): typing `/` at the start of a line or after a space in
// rich text (or on write mode's line under a component list) opens a listbox of what can go there, filtered as the person
// types; `@` opens the same listbox for entries the field may link to, with loading, failure and no-match lines of its
// own. The text box keeps focus and drives it (aria-activedescendant): the arrow keys move, Enter or Tab chooses, Escape
// closes. Items say where they land: the field the caret is in first, then, in write mode, other places of the entry, or
// for an entry its type and address. The menu is drawn fixed beside the caret, placed through the CSSOM (the page's CSP
// allows no `style` attribute).
import { useLayoutEffect, useRef, type ReactNode } from "react";
import { stageBottom } from "../components/frame.js";
import { useI18n } from "../i18n/i18n.js";

/** One thing the menu offers. */
export interface SlashItem {
  id: string;
  /** The heading it is listed under ("In the text", "Elsewhere in this article"). */
  group: string;
  icon: ReactNode;
  label: string;
  /** What it is, or the Markdown that makes it as you type ("## and a space"). */
  hint: string | null;
  /** A mark beside the hint ("Shared draft only", for an entry a changeset would otherwise not hold). */
  badge?: ReactNode;
  /** Where it lands, when that isn't where the caret is (a field's label). */
  to: string | null;
  /** More words it is found by (lowercase, space-separated). */
  keywords: string;
}

/** The items a query finds: a word of the label, hint or keywords starting with it, or the label containing it. */
export function filterSlash<T extends SlashItem>(items: readonly T[], query: string): T[] {
  const q = query.trim().toLowerCase();
  if (q.length === 0) return [...items];
  return items.filter((item) => {
    const label = item.label.toLowerCase();
    const words = `${label} ${item.hint ?? ""} ${item.keywords}`.toLowerCase().split(/\s+/);
    return words.some((w) => w.startsWith(q)) || label.includes(q);
  });
}

/** The option ids of a menu (`aria-activedescendant` names the active one). */
export const slashOptionId = (menuId: string, index: number) => `${menuId}-option-${index}`;

/** Moves the active option with the arrow keys; null for a key the menu doesn't take. */
export function slashMove(key: string, active: number, count: number): number | null {
  if (count === 0) return null;
  if (key === "ArrowDown") return (active + 1) % count;
  if (key === "ArrowUp") return (active - 1 + count) % count;
  if (key === "Home") return 0;
  if (key === "End") return count - 1;
  return null;
}

/** Room around the caret: the menu goes below it, or above where there is more room there. */
const GAP = 6;
const EDGE = 8;

export function SlashMenu<T extends SlashItem>({
  id,
  label,
  items,
  active,
  rect,
  onPick,
  onActive,
  loading,
  error,
  empty,
}: {
  id: string;
  /** The listbox's name. */
  label: string;
  items: readonly T[];
  active: number;
  /** The caret's box in the window, which the menu is drawn beside. */
  rect: DOMRect | null;
  onPick: (item: T) => void;
  onActive: (index: number) => void;
  /** What is being waited for (the `@` menu's search): shown in place of the list, as a status. */
  loading?: ReactNode;
  /** Why the list couldn't be read: shown in place of the list, as an alert. */
  error?: ReactNode;
  /** What to say when nothing matches (the `/` menu's line by default). */
  empty?: ReactNode;
}) {
  const { t } = useI18n();
  const root = useRef<HTMLDivElement>(null);
  const waiting = loading !== undefined && loading !== null && loading !== false;
  const failed = error !== undefined && error !== null && error !== false;
  useLayoutEffect(() => {
    const el = root.current;
    if (!el) return;
    const at = rect ?? el.parentElement?.getBoundingClientRect() ?? new DOMRect(EDGE, EDGE, 0, 0);
    const width = el.offsetWidth;
    const height = el.offsetHeight;
    const right = document.documentElement.clientWidth || window.innerWidth;
    const bottom = stageBottom();
    const left = Math.max(EDGE, Math.min(at.left, right - width - EDGE));
    const below = at.bottom + GAP;
    const top = below + height <= bottom - EDGE || at.top - GAP - height < EDGE ? below : at.top - GAP - height;
    el.style.setProperty("left", `${Math.round(left)}px`);
    el.style.setProperty("top", `${Math.round(Math.max(EDGE, top))}px`);
    el.dataset["placed"] = "";
  }, [rect, items.length, waiting, failed]);
  useLayoutEffect(() => {
    root.current?.querySelector(`#${CSS.escape(slashOptionId(id, active))}`)?.scrollIntoView?.({ block: "nearest" });
  }, [id, active]);
  const groups: { name: string; items: { item: T; index: number }[] }[] = [];
  items.forEach((item, index) => {
    const last = groups[groups.length - 1];
    if (last && last.name === item.group) last.items.push({ item, index });
    else groups.push({ name: item.group, items: [{ item, index }] });
  });
  return (
    <div ref={root} className="slash-menu" data-testid="slash-menu" onMouseDown={(e) => e.preventDefault()}>
      {waiting ? (
        <p className="slash-none" id={`${id}-loading`} role="status">
          {loading}
        </p>
      ) : failed ? (
        <p className="slash-error" id={`${id}-error`} role="alert">
          {error}
        </p>
      ) : items.length === 0 ? (
        <p className="slash-none" id={`${id}-none`} role="status">
          {empty ?? t("slash.none")}
        </p>
      ) : null}
      <div className="slash-list" role="listbox" id={id} aria-label={label} hidden={items.length === 0 || waiting || failed}>
        {groups.map((group, gi) => (
          <div key={`${gi}-${group.name}`} role="group" aria-labelledby={`${id}-group-${gi}`} className="slash-group">
            <div className="slash-group-name" id={`${id}-group-${gi}`} role="presentation">
              {group.name}
            </div>
            {group.items.map(({ item, index }) => (
              <div
                key={item.id}
                id={slashOptionId(id, index)}
                role="option"
                aria-selected={index === active}
                // Focusable but never tabbed to: the arrows in the text drive the list (aria-activedescendant), and the
                // menu's mousedown keeps focus in the text. A list long enough to scroll is then keyboard-reachable
                // (axe's scrollable-region-focusable), as the active option scrolls into view.
                tabIndex={-1}
                className="slash-item"
                data-active={index === active ? "" : undefined}
                data-slash-item={item.id}
                onMouseMove={() => {
                  if (index !== active) onActive(index);
                }}
                onClick={() => onPick(item)}
              >
                <span className="slash-icon" aria-hidden="true">
                  {item.icon}
                </span>
                <span className="slash-text">
                  <span className="slash-label">{item.label}</span>
                  {item.hint ? <span className="slash-hint">{item.hint}</span> : null}
                  {item.badge ? <span className="slash-badge">{item.badge}</span> : null}
                </span>
                {item.to ? <span className="slash-to">{t("slash.to", { place: item.to })}</span> : null}
              </div>
            ))}
          </div>
        ))}
      </div>
      <p className="slash-foot" aria-hidden="true">
        {t("slash.keys")}
      </p>
    </div>
  );
}
