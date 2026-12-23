// The compare route's controls (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): previous/next change, the three
// views, side by side or flip, Before/After, a Display menu holding Desktop/Phone, Outline changes and Scroll together,
// and Reviewed, next entry, plus a line on what the frames don't show (or that the site's preview package is older, so
// the sides show one at a time). Key hints live in tooltips and aria-keyshortcuts on the buttons, never as text in the
// bar, and are left out on touch. Holds no rule.
import { useId } from "react";
import { Button as AriaButton, Menu, MenuItem, MenuSection, MenuTrigger, Popover, Separator, ToggleButton, ToggleButtonGroup, type Key, type Selection } from "react-aria-components";
import { Button } from "../../components/ui.js";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import type { CompareDevice, CompareView } from "./search.js";
import type { TickWording } from "./CompareRail.js";
import type { CompareSide } from "./scroll.js";

export interface CompareToolbarProps {
  /** How the route leads: text, text beside one frame, or pages (M24); null while the diff is unknown. */
  view: CompareView | null;
  onView: (view: CompareView) => void;
  /** Whether the entry has a page to show the view switch for (an entry without one shows its text alone). */
  showView?: boolean;
  /** Phones offer Text or Pages only. */
  phone: boolean;
  /** Change by change: which change the entry is on, how many it has, and the neighbouring ones. */
  changeIndex: number;
  changeCount: number;
  canPreviousChange: boolean;
  canNextChange: boolean;
  onPreviousChange: () => void;
  onNextChange: () => void;
  /** Ticks the current entry and moves to the next unticked one. */
  onReviewedNext: () => void;
  reviewedWording: TickWording;
  canReviewedNext: boolean;
  /** Every entry is already ticked: the action is disabled and says why. */
  allReviewed?: boolean;
  /** No keyboard hints on touch. */
  touch?: boolean;
  /** Flip mode in Pages: one frame at a time. */
  flip: boolean;
  /** Side by side fits (wide enough) in Pages: the person may choose. */
  canSideBySide: boolean;
  onFlip: (flip: boolean) => void;
  /** One frame is shown with a Before/After toggle (Text and page, or Pages flipped). */
  showSideToggle: boolean;
  side: CompareSide;
  onSide: (side: CompareSide) => void;
  device: CompareDevice;
  onDevice: (device: CompareDevice) => void;
  outline: boolean;
  onOutline: (outline: boolean) => void;
  together: boolean;
  onTogether: (together: boolean) => void;
  /** A frame's overlay doesn't compare (an older package): its scrolling isn't synced. */
  unsynced: boolean;
  /** The site's overlay is older: the sides show one at a time, and the note says to update it. */
  older?: boolean;
  /** What each side is called (an open changeset's, or a published one's). */
  labels?: { before: string; after: string };
}

function only<T extends string>(keys: Set<Key> | "all", fallback: T): T {
  if (keys === "all") return fallback;
  const [first] = [...keys];
  return (first as T | undefined) ?? fallback;
}

function keysOf(keys: Selection): Key[] {
  return keys === "all" ? [] : [...keys];
}

export function CompareToolbar({
  view,
  onView,
  showView = true,
  phone,
  changeIndex,
  changeCount,
  canPreviousChange,
  canNextChange,
  onPreviousChange,
  onNextChange,
  onReviewedNext,
  reviewedWording,
  canReviewedNext,
  allReviewed = false,
  touch = false,
  flip,
  canSideBySide,
  onFlip,
  showSideToggle,
  side,
  onSide,
  device,
  onDevice,
  outline,
  onOutline,
  together,
  onTogether,
  unsynced,
  older = false,
  labels,
}: CompareToolbarProps) {
  const { t } = useI18n();
  const named = labels ?? { before: t("compare.before"), after: t("compare.after") };
  const views: { view: CompareView; label: string; testId: string }[] = [
    { view: "text", label: t("compare.view.text"), testId: "compare-view-text" },
    ...(phone ? [] : [{ view: "both" as const, label: t("compare.view.both"), testId: "compare-view-both" }]),
    { view: "pages", label: t("compare.view.pages"), testId: "compare-view-pages" },
  ];
  // React Aria's buttons filter native `title` and `aria-keyshortcuts` out; set them on the button element itself.
  const attrsRef = (attrs: { title?: string | undefined; "aria-keyshortcuts"?: string | undefined }) => (element: HTMLButtonElement | null) => {
    if (element === null) return;
    for (const [name, value] of Object.entries(attrs)) {
      if (value === undefined) element.removeAttribute(name);
      else element.setAttribute(name, value);
    }
  };
  const hint = (shortcut: string, title: string) => ({ ref: attrsRef(touch ? {} : { title, "aria-keyshortcuts": shortcut }) });
  const selectedOptions = [...(outline ? ["outline"] : []), ...(together && !unsynced ? ["together"] : [])];
  const allReasonId = useId();
  const allReason = allReviewed ? t(reviewedWording === "looked" ? "compare.allChecked" : "compare.allReviewed") : null;
  return (
    <div className="compare-toolbar" role="group" aria-label={t("compare.controls")} data-testid="compare-toolbar">
      <div className="compare-toolbar-row">
        <div className="compare-step" role="group" aria-label={t("compare.changes")}>
          <Button
            size="sm"
            variant="secondary"
            className="compare-step-button"
            icon="chevronUp"
            aria-label={t("compare.previousChange")}
            {...hint("K", t("compare.previousChangeHint"))}
            onPress={onPreviousChange}
            isDisabled={!canPreviousChange}
            data-testid="compare-previous-change"
          />
          <span className="compare-step-text" data-testid="compare-change-progress">
            {changeCount > 0 ? t("compare.changeOf", { index: changeIndex + 1, count: changeCount }) : t("compare.noChanges")}
          </span>
          <Button
            size="sm"
            variant="secondary"
            className="compare-step-button"
            icon="chevronDown"
            aria-label={t("compare.nextChange")}
            {...hint("J", t("compare.nextChangeHint"))}
            onPress={onNextChange}
            isDisabled={!canNextChange}
            data-testid="compare-next-change"
          />
        </div>
        {showView && view !== null ? (
          <ToggleButtonGroup className="preview-devices compare-views" aria-label={t("compare.view")} selectionMode="single" disallowEmptySelection selectedKeys={[view]} onSelectionChange={(keys) => onView(only<CompareView>(keys, "pages"))}>
            {views.map((v) => (
              <ToggleButton key={v.view} id={v.view} className="preview-device" data-testid={v.testId}>
                {v.label}
              </ToggleButton>
            ))}
          </ToggleButtonGroup>
        ) : null}
        {view === "pages" && canSideBySide ? (
          <ToggleButtonGroup className="preview-devices" aria-label={t("compare.layout")} selectionMode="single" disallowEmptySelection selectedKeys={[flip ? "flip" : "sides"]} onSelectionChange={(keys) => onFlip(only<"sides" | "flip">(keys, "sides") === "flip")}>
            <ToggleButton id="sides" className="preview-device" data-testid="compare-sides">
              {t("compare.sideBySide")}
            </ToggleButton>
            <ToggleButton id="flip" className="preview-device" data-testid="compare-flip">
              {t("compare.flip")}
            </ToggleButton>
          </ToggleButtonGroup>
        ) : null}
        {showSideToggle ? (
          <ToggleButtonGroup className="preview-devices compare-side-toggle" aria-label={t("compare.side")} selectionMode="single" disallowEmptySelection selectedKeys={[side]} onSelectionChange={(keys) => onSide(only<CompareSide>(keys, "after"))}>
            <ToggleButton id="before" className="preview-device" data-testid="compare-side-before" {...hint("F", t("compare.sideHint", { side: named.before }))}>
              {named.before}
            </ToggleButton>
            <ToggleButton id="after" className="preview-device" data-testid="compare-side-after" {...hint("F", t("compare.sideHint", { side: named.after }))}>
              {named.after}
            </ToggleButton>
          </ToggleButtonGroup>
        ) : null}
        <div className="compare-toolbar-end">
          <MenuTrigger>
            <AriaButton className="button button-secondary button-sm compare-display-button" data-testid="compare-display">
              <Icon name="settings" />
              {t("compare.display")}
              <Icon name="chevronDown" />
            </AriaButton>
            <Popover className="popover menu-popover compare-display-menu" placement="bottom end" offset={6}>
              <Menu className="menu" aria-label={t("compare.displayMenu")}>
                <MenuSection className="menu-section" selectionMode="single" selectedKeys={[device]} onSelectionChange={(keys: Selection) => onDevice(only<CompareDevice>(keys, "desktop"))}>
                  <MenuItem id="desktop" className="menu-item" textValue={t("preview.device.desktop")} data-testid="compare-device-desktop">
                    {({ isSelected }) => (
                      <>
                        <Icon name={isSelected ? "check" : "desktop"} />
                        {t("preview.device.desktop")}
                      </>
                    )}
                  </MenuItem>
                  <MenuItem id="phone" className="menu-item" textValue={t("preview.device.phone")} data-testid="compare-device-phone">
                    {({ isSelected }) => (
                      <>
                        <Icon name={isSelected ? "check" : "phone"} />
                        {t("preview.device.phone")}
                      </>
                    )}
                  </MenuItem>
                </MenuSection>
                <Separator className="menu-separator" />
                <MenuSection
                  className="menu-section"
                  selectionMode="multiple"
                  selectedKeys={selectedOptions}
                  onSelectionChange={(keys: Selection) => {
                    if (keys === "all") return;
                    const chosen = new Set(keysOf(keys));
                    onOutline(chosen.has("outline"));
                    if (!unsynced) onTogether(chosen.has("together"));
                  }}
                >
                  <MenuItem id="outline" className="menu-item" textValue={t("compare.outline")} data-testid="compare-outline">
                    {({ isSelected }) => (
                      <>
                        <span className="compare-menu-check" aria-hidden="true">
                          {isSelected ? <Icon name="check" /> : null}
                        </span>
                        {t("compare.outline")}
                      </>
                    )}
                  </MenuItem>
                  <MenuItem id="together" className="menu-item" textValue={t("compare.together")} isDisabled={unsynced} data-testid="compare-together">
                    {({ isSelected }) => (
                      <>
                        <span className="compare-menu-check" aria-hidden="true">
                          {isSelected ? <Icon name="check" /> : null}
                        </span>
                        {t("compare.together")}
                      </>
                    )}
                  </MenuItem>
                </MenuSection>
              </Menu>
            </Popover>
          </MenuTrigger>
          <Button
            className="compare-next-reviewed"
            onPress={() => {
              if (!allReviewed) onReviewedNext();
            }}
            isDisabled={!canReviewedNext && !allReviewed}
            {...(allReviewed ? { "aria-disabled": true as const, "aria-describedby": allReasonId } : {})}
            data-testid="compare-next-reviewed"
          >
            {t(reviewedWording === "looked" ? "compare.next.looked" : "compare.next")}
          </Button>
          {allReason !== null ? (
            <span id={allReasonId} className="visually-hidden" data-testid="compare-all-reviewed">
              {allReason}
            </span>
          ) : null}
        </div>
      </div>
      {older ? (
        <p className="compare-unsynced" role="status" data-testid="compare-older">
          <Icon name="info" />
          {t("compare.older")}
        </p>
      ) : unsynced ? (
        <p className="compare-unsynced" role="status" data-testid="compare-unsynced">
          <Icon name="info" />
          {t("compare.unsynced")}
        </p>
      ) : null}
    </div>
  );
}
