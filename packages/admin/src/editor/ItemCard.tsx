// One item's card in a keyed list (docs/spec/13-admin.md#field-editors): its header with the fold control, position,
// title and controls (move, remove, add above/below), an insert point above it, and its fields. The body stays mounted
// while folded so what an editor holds (half-typed text, fold state) survives.
import { useRef, useState, type ReactNode } from "react";
import { Menu, MenuItem, MenuTrigger, Popover, SubmenuTrigger, type Key } from "react-aria-components";
import { Icon } from "../components/icons.js";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { useForm } from "./context.js";
import { FieldProblems } from "./FieldProblems.js";

/** What an inserted item can be: a component list's allowed types, or (null) a plain object list's one shape. */
export interface ItemKind {
  id: string;
  label: string;
}

export function ItemCard({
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
  itemsLocked = false,
  lockedReasonId,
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
  /** The item's move, remove and insert controls can't be used (a grant limited to some languages); the fields still can. */
  itemsLocked?: boolean;
  /** What says why those controls are disabled. */
  lockedReasonId?: string | undefined;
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
      {readOnly || itemsLocked ? null : <InsertPoint kinds={kinds} label={t("editor.list.addAbove", { name })} onInsert={(kind) => onInsert("before", kind)} />}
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
            <Button size="sm" variant="quiet" isDisabled={itemsLocked || position === 1} {...(itemsLocked && lockedReasonId ? { "aria-describedby": lockedReasonId } : {})} aria-label={t("editor.list.moveUp", { name })} onPress={() => onMove(position - 2, "up")} {...{ "data-move": "up" }}>
              <Icon name="arrowUp" />
            </Button>
            <Button size="sm" variant="quiet" isDisabled={itemsLocked || position === count} {...(itemsLocked && lockedReasonId ? { "aria-describedby": lockedReasonId } : {})} aria-label={t("editor.list.moveDown", { name })} onPress={() => onMove(position, "down")} {...{ "data-move": "down" }}>
              <Icon name="arrowDown" />
            </Button>
            <Button size="sm" variant="quiet" isDisabled={itemsLocked} {...(itemsLocked && lockedReasonId ? { "aria-describedby": lockedReasonId } : {})} aria-label={t("editor.list.remove", { name })} onPress={onRemove}>
              <Icon name="trash" />
            </Button>
            <ItemMenu name={name} kinds={kinds} onInsert={onInsert} isDisabled={itemsLocked} {...(itemsLocked && lockedReasonId ? { describedBy: lockedReasonId } : {})} />
          </span>
        )}
      </div>
      <FieldProblems id={problemsId} problems={problems} />
      {/* Kept mounted while folded: an editor's half-typed text and fold state must survive, and the memoised rows
          make a hidden item cheap while typing. */}
      <div className="item-body" id={bodyId} hidden={!open}>
        {children}
      </div>
    </li>
  );
}

/** An item's menu: add another one above or below it (by type, for a component list of several). */
function ItemMenu({ name, kinds, onInsert, isDisabled = false, describedBy }: { name: string; kinds: readonly ItemKind[] | null; onInsert: (where: "before" | "after", kind: string | null) => void; isDisabled?: boolean; describedBy?: string | undefined }) {
  const { t } = useI18n();
  const label = t("editor.list.itemMenu", { name });
  const many = kinds !== null && kinds.length > 1;
  const one = kinds && kinds.length === 1 ? kinds[0]!.id : null;
  return (
    <MenuTrigger>
      <Button size="sm" variant="quiet" aria-label={label} {...(describedBy ? { "aria-describedby": describedBy } : {})} isDisabled={isDisabled} {...{ "data-item-menu": "" }}>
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
