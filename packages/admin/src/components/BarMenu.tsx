// The bar's "…" menu (docs/spec/13-admin.md#the-bar): what a page can do beside its main action. On a phone it also holds
// what a wider bar shows as buttons: the page's modes on top, and a list that opens in the menu's own place, with a way
// back, for each of the rest (the language, how the page is shown). Presentational.
import { useState, type ReactNode, type Ref } from "react";
import { Button as AriaButton, Menu, MenuItem, MenuTrigger, Popover, Separator } from "react-aria-components";
import { useI18n } from "../i18n/i18n.js";
import { Icon, type IconName } from "./icons.js";

/** An entry of the bar's "…" menu. */
export interface BarMenuItem {
  id: string;
  label: string;
  icon: IconName;
  danger?: boolean;
  disabled?: boolean;
  /** Drawn after a separator (the actions that remove something go last, apart). */
  apart?: boolean;
  testId?: string;
  /** An address outside the admin, which opens in a tab of its own. */
  href?: string;
}

/** A list of its own inside the menu. */
export interface BarMenuPage {
  id: string;
  label: string;
  icon: IconName;
  testId: string;
  /** Its items, read as it opens. */
  items: () => ReactNode;
}

export interface BarMenuProps {
  ref?: Ref<HTMLButtonElement> | undefined;
  testId: string;
  /** Items of its own at the top. */
  top?: ReactNode;
  items: readonly BarMenuItem[];
  pages?: readonly BarMenuPage[];
  onAction: (id: string) => void;
  isDisabled?: boolean;
}

export function BarMenu({ ref, testId, top = null, items, pages = [], onAction, isDisabled = false }: BarMenuProps) {
  const { t } = useI18n();
  const [at, setAt] = useState<string | null>(null);
  const page = pages.find((p) => p.id === at) ?? null;
  const first = items.filter((i) => !i.apart);
  const apart = items.filter((i) => i.apart);
  if (top === null && items.length === 0 && pages.length === 0) return null;
  const item = (i: BarMenuItem) => (
    <MenuItem key={i.id} id={i.id} className={`menu-item${i.danger ? " menu-item-danger" : ""}`} textValue={i.label} isDisabled={i.disabled ?? false} {...(i.href ? { href: i.href, target: "_blank", rel: "noreferrer" } : { onAction: () => onAction(i.id) })} data-testid={i.testId}>
      <Icon name={i.icon} />
      {i.label}
    </MenuItem>
  );
  return (
    <MenuTrigger onOpenChange={(open) => (open ? setAt(null) : undefined)}>
      <AriaButton ref={ref} className="bar-button bar-icon-button" aria-label={t("discard.more")} isDisabled={isDisabled} data-testid={testId}>
        <Icon name="more" />
      </AriaButton>
      <Popover className="popover menu-popover" placement="top end" offset={8}>
        {page === null ? (
          <Menu key="all" className="menu" aria-label={t("discard.more")} autoFocus="first">
            {top}
            {top !== null && pages.length + first.length > 0 ? <Separator className="menu-separator" /> : null}
            {pages.map((p) => (
              <MenuItem key={p.id} id={`page:${p.id}`} className="menu-item" textValue={p.label} shouldCloseOnSelect={false} onAction={() => setAt(p.id)} data-testid={p.testId}>
                <Icon name={p.icon} />
                <span className="menu-item-text">{p.label}</span>
                <Icon name="chevronRight" />
              </MenuItem>
            ))}
            {first.map(item)}
            {first.length > 0 && apart.length > 0 ? <Separator className="menu-separator" /> : null}
            {apart.map(item)}
          </Menu>
        ) : (
          <Menu key={page.id} className="menu" aria-label={page.label} autoFocus="first">
            <MenuItem id="back" className="menu-item" textValue={t("bar.menu.back")} shouldCloseOnSelect={false} onAction={() => setAt(null)} data-testid="bar-menu-back">
              <Icon name="arrowLeft" />
              {t("bar.menu.back")}
            </MenuItem>
            <Separator className="menu-separator" />
            {page.items()}
          </Menu>
        )}
      </Popover>
    </MenuTrigger>
  );
}
