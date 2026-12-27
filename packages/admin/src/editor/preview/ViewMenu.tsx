// How the stage shows the page (docs/spec/13-admin.md#preview): one button in the bar, whose menu has the width the page is
// drawn at, the pages that use an entry without one of its own, and the page itself: loaded again, in a new tab, or in the
// full screen.
import { Button as AriaButton, Header, Menu, MenuItem, MenuSection, MenuTrigger, Popover, Separator, type Selection } from "react-aria-components";
import { Icon, type IconName } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import type { DeviceWidth } from "./link.js";
import type { PreviewPage } from "./PreviewPane.js";

const ICONS: Record<DeviceWidth, IconName> = { desktop: "desktop", tablet: "tablet", phone: "phone" };

export interface ViewMenuProps {
  device: DeviceWidth;
  onDevice: (device: DeviceWidth) => void;
  /** The window is a phone's: the first width is the window's own. */
  small?: boolean;
  /** What the page is drawn at now ("1,280 px · shown at 86%"), or null before it is drawn. */
  scale: string | null;
  /** The pages that use an entry without a page of its own, and the one shown (null: the list of them is on the stage). */
  pages?: readonly PreviewPage[];
  chosen?: string | null;
  onPage?: (path: string | null) => void;
  /** What can be done with the page shown; each null while there is no page to do it with. */
  onReload: (() => void) | null;
  onOpenTab: (() => void) | null;
  onFullScreen: (() => void) | null;
}

export function ViewMenu({ device, onDevice, small = false, scale, pages = [], chosen = null, onPage, onReload, onOpenTab, onFullScreen }: ViewMenuProps) {
  const { t } = useI18n();
  const names: Record<DeviceWidth, string> = { desktop: small ? t("preview.device.window") : t("preview.device.desktop"), tablet: t("preview.device.tablet"), phone: t("preview.device.phone") };
  const icon = small && device === "desktop" ? "phone" : ICONS[device];
  const first = (keys: Selection): string | null => (keys === "all" ? null : ([...keys][0] as string | undefined) ?? null);
  return (
    <MenuTrigger>
      <AriaButton className="bar-button bar-icon-button" aria-label={t("preview.view", { width: names[device] })} data-testid="preview-view" data-device={device}>
        <Icon name={icon} />
      </AriaButton>
      <Popover className="popover menu-popover" placement="top" offset={8}>
        <Menu
          className="menu"
          aria-label={t("preview.viewMenu")}
          onAction={(key) => {
            if (key === "reload") onReload?.();
            else if (key === "tab") onOpenTab?.();
            else if (key === "full") onFullScreen?.();
          }}
        >
          <MenuSection
            className="menu-section"
            selectionMode="single"
            disallowEmptySelection
            selectedKeys={[device]}
            onSelectionChange={(keys) => {
              const next = first(keys);
              if (next === "desktop" || next === "tablet" || next === "phone") onDevice(next);
            }}
          >
            <Header className="menu-header">
              <span className="menu-header-name">{t("preview.device")}</span>
              {scale ? (
                <span className="menu-header-detail" data-testid="preview-scale">
                  {scale}
                </span>
              ) : null}
            </Header>
            {(["desktop", "tablet", "phone"] as const).map((id) => (
              <MenuItem key={id} id={id} className="menu-item" textValue={names[id]} data-testid={`preview-device-${id}`}>
                <Icon name={id === device ? "check" : id === "desktop" && small ? "phone" : ICONS[id]} />
                <span className="menu-item-text">{names[id]}</span>
              </MenuItem>
            ))}
          </MenuSection>
          {pages.length > 0 && onPage ? (
            <>
              <Separator className="menu-separator" />
              <MenuSection
                className="menu-section"
                selectionMode="single"
                selectedKeys={chosen === null ? [] : [`page:${chosen}`]}
                onSelectionChange={(keys) => {
                  const next = first(keys);
                  if (next?.startsWith("page:")) onPage(next.slice("page:".length));
                }}
              >
                <Header className="menu-header">
                  <span className="menu-header-name">{t("preview.uses.title")}</span>
                </Header>
                {pages.slice(0, MOST_PAGES).map((page) => (
                  <MenuItem key={page.id} id={`page:${page.path}`} className="menu-item" textValue={page.title}>
                    <Icon name={page.path === chosen ? "check" : "file"} />
                    <span className="menu-item-text">{page.title}</span>
                  </MenuItem>
                ))}
              </MenuSection>
              {pages.length > 1 && chosen !== null ? (
                <MenuItem id="pages" className="menu-item" textValue={t("preview.uses.back")} onAction={() => onPage(null)} data-testid="preview-other-pages">
                  <Icon name="list" />
                  <span className="menu-item-text">{t("preview.uses.back")}</span>
                </MenuItem>
              ) : null}
            </>
          ) : null}
          <Separator className="menu-separator" />
          <MenuItem id="reload" className="menu-item" textValue={t("preview.reload")} isDisabled={onReload === null} data-testid="preview-reload">
            <Icon name="reload" />
            <span className="menu-item-text">{t("preview.reload")}</span>
          </MenuItem>
          <MenuItem id="tab" className="menu-item" textValue={t("preview.openTab")} isDisabled={onOpenTab === null} data-testid="preview-open-tab">
            <Icon name="external" />
            <span className="menu-item-text">{t("preview.openTab")}</span>
          </MenuItem>
          <MenuItem id="full" className="menu-item" textValue={t("preview.fullScreen")} isDisabled={onFullScreen === null} data-testid="preview-full-screen">
            <Icon name="fullScreen" />
            <span className="menu-item-text">{t("preview.fullScreen")}</span>
          </MenuItem>
        </Menu>
      </Popover>
    </MenuTrigger>
  );
}

/** How many pages the menu lists; the list on the stage has them all. */
const MOST_PAGES = 8;
