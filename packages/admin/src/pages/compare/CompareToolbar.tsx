// The compare route's controls (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): side by side or flip (flip only
// below about 1100 px), Before or After in flip mode (F toggles it), Desktop or Phone, Outline changes, Scroll together,
// and a line on what the frames don't show (or that the site's preview package is older, so the sides show one at a time).
// Holds no rule.
import { ToggleButton, ToggleButtonGroup, type Key } from "react-aria-components";
import { Button, CheckboxField } from "../../components/ui.js";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import type { CompareDevice, CompareView } from "./search.js";
import type { TickWording } from "./CompareRail.js";
import type { CompareSide } from "./scroll.js";

export interface CompareToolbarProps {
  /** How the route leads: text, text beside one frame, or pages (M24). */
  view: CompareView | null;
  onView: (view: CompareView) => void;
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

export function CompareToolbar({
  view,
  onView,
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
  return (
    <div className="compare-toolbar" role="group" aria-label={t("compare.controls")} data-testid="compare-toolbar">
      <div className="compare-step" role="group" aria-label={t("compare.changes")}>
        <Button size="sm" variant="secondary" className="compare-step-button" icon="chevronUp" aria-label={t("compare.previousChange")} onPress={onPreviousChange} isDisabled={!canPreviousChange} data-testid="compare-previous-change" />
        <span className="compare-step-text" data-testid="compare-change-progress">
          {changeCount > 0 ? t("compare.changeOf", { index: changeIndex + 1, count: changeCount }) : t("compare.noChanges")}
        </span>
        <Button size="sm" variant="secondary" className="compare-step-button" icon="chevronDown" aria-label={t("compare.nextChange")} onPress={onNextChange} isDisabled={!canNextChange} data-testid="compare-next-change" />
      </div>
      {view !== null ? (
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
        <ToggleButtonGroup className="preview-devices" aria-label={t("compare.side")} selectionMode="single" disallowEmptySelection selectedKeys={[side]} onSelectionChange={(keys) => onSide(only<CompareSide>(keys, "after"))}>
          <ToggleButton id="before" className="preview-device" data-testid="compare-side-before">
            {named.before}
          </ToggleButton>
          <ToggleButton id="after" className="preview-device" data-testid="compare-side-after">
            {named.after}
          </ToggleButton>
        </ToggleButtonGroup>
      ) : null}
      {showSideToggle ? (
        <span className="compare-hint" data-testid="compare-flip-hint">
          <kbd>F</kbd> {t("compare.flipHint")}
        </span>
      ) : null}
      <span className="compare-hint" data-testid="compare-keys-hint">
        <kbd>K</kbd> <kbd>J</kbd> {t("compare.changeHint")}
      </span>
      <ToggleButtonGroup className="preview-devices" aria-label={t("preview.device")} selectionMode="single" disallowEmptySelection selectedKeys={[device]} onSelectionChange={(keys) => onDevice(only<CompareDevice>(keys, "desktop"))}>
        <ToggleButton id="desktop" className="preview-device" data-testid="compare-device-desktop">
          <Icon name="desktop" />
          {t("preview.device.desktop")}
        </ToggleButton>
        <ToggleButton id="phone" className="preview-device" data-testid="compare-device-phone">
          <Icon name="phone" />
          {t("preview.device.phone")}
        </ToggleButton>
      </ToggleButtonGroup>
      <CheckboxField isSelected={outline} onChange={onOutline}>
        {t("compare.outline")}
      </CheckboxField>
      <CheckboxField isSelected={together && !unsynced} onChange={onTogether} isDisabled={unsynced}>
        {t("compare.together")}
      </CheckboxField>
      <Button className="compare-next-reviewed" onPress={onReviewedNext} isDisabled={!canReviewedNext} data-testid="compare-next-reviewed">
        {t(reviewedWording === "looked" ? "compare.next.looked" : "compare.next")}
      </Button>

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
