// What a review puts in the bar (docs/spec/13-admin.md#the-bar): the change the person is on with the way to the next, how
// the entry is shown as one control, and a small menu for the width, the outlines and the scrolling. Presentational.
import { Button as AriaButton, Header, Menu, MenuItem, MenuSection, MenuTrigger, Popover, Separator, ToggleButton, ToggleButtonGroup } from "react-aria-components";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import type { CompareSide } from "../compare/scroll.js";
import type { CompareDevice, CompareView } from "../compare/search.js";

export interface ChangeStepsProps {
  /** The current change in the entry (from 0), and how many it has. */
  index: number;
  count: number;
  /** The person can't read the entry, so whether it has changes isn't known here. */
  unknown?: boolean;
  /** There is one before or after, in this entry or the neighbouring one. */
  before: boolean;
  after: boolean;
  onMove: (delta: 1 | -1) => void;
  /** Whether to say which keys do it (not on a touch screen). */
  hints: boolean;
  /** A phone's width: "1 of 4". */
  short?: boolean;
}

export function ChangeSteps({ index, count, unknown = false, before, after, onMove, hints, short = false }: ChangeStepsProps) {
  const { t } = useI18n();
  const key = (shortcut: string, title: string) => (hints ? { title, "aria-keyshortcuts": shortcut } : {});
  return (
    <div className="review-steps" role="group" aria-label={t("compare.changes")}>
      <button type="button" className="bar-button bar-icon-button" aria-label={t("compare.previousChange")} {...key("K", t("compare.previousChangeHint"))} disabled={!before} onClick={() => onMove(-1)} data-testid="compare-previous-change">
        <Icon name="chevronUp" />
      </button>
      <button type="button" className="bar-button bar-icon-button" aria-label={t("compare.nextChange")} {...key("J", t("compare.nextChangeHint"))} disabled={!after} onClick={() => onMove(1)} data-testid="compare-next-change">
        <Icon name="chevronDown" />
      </button>
      <span className="review-steps-text" data-testid="compare-change-progress">
        {short && count > 0 ? (
          <>
            <span aria-hidden="true">{t("compare.changeOf.short", { index: index + 1, count })}</span>
            <span className="visually-hidden">{t("compare.changeOf", { index: index + 1, count })}</span>
          </>
        ) : count > 0 ? (
          t("compare.changeOf", { index: index + 1, count })
        ) : unknown ? null : (
          t("compare.noChanges")
        )}
      </span>
    </div>
  );
}

const VIEWS = {
  page: { label: "compare.view.page", testId: "compare-view-page" },
  pages: { label: "compare.view.sides", testId: "compare-view-pages" },
  both: { label: "compare.view.both", testId: "compare-view-both" },
  text: { label: "compare.view.text", testId: "compare-view-text" },
} as const;

/** How the entry is shown, of the ways there is room for. */
export function ViewControl({ views, view, onView }: { views: readonly CompareView[]; view: CompareView; onView: (view: CompareView) => void }) {
  const { t } = useI18n();
  return (
    <ToggleButtonGroup
      className="bar-segments"
      aria-label={t("compare.view")}
      selectionMode="single"
      disallowEmptySelection
      selectedKeys={[view]}
      onSelectionChange={(keys) => {
        const next = views.find((v) => keys.has(v));
        if (next && next !== view) onView(next);
      }}
      data-testid="compare-views"
    >
      {views.map((v) => (
        <ToggleButton key={v} id={v} className="bar-segment" data-testid={VIEWS[v].testId}>
          {t(VIEWS[v].label)}
        </ToggleButton>
      ))}
    </ToggleButtonGroup>
  );
}

export interface DisplayMenuProps {
  device: CompareDevice;
  onDevice: (device: CompareDevice) => void;
  outline: boolean;
  onOutline: (outline: boolean) => void;
  /** Null where only one page shows. */
  together: boolean | null;
  onTogether: (together: boolean) => void;
  /** A side's overlay is older, so the two can't scroll together. */
  unsynced: boolean;
}

/** The menu's items, also in a phone's "…" menu. */
export function DisplayItems({ device, onDevice, outline, onOutline, together, onTogether, unsynced }: DisplayMenuProps) {
  const { t } = useI18n();
  const chosen = [...(outline ? ["outline"] : []), ...(together && !unsynced ? ["together"] : [])];
  const widths = { desktop: t("preview.device.desktop"), phone: t("preview.device.phone") } as const;
  const options = [{ id: "outline", label: t("compare.outline"), disabled: false }, ...(together === null ? [] : [{ id: "together", label: t("compare.together"), disabled: unsynced }])];
  return (
    <>
      <MenuSection
        className="menu-section"
        selectionMode="single"
        disallowEmptySelection
        selectedKeys={[device]}
        onSelectionChange={(keys) => {
          if (keys !== "all") onDevice(keys.has("phone") ? "phone" : "desktop");
        }}
      >
        <Header className="menu-header">
          <span className="menu-header-name">{t("preview.device")}</span>
        </Header>
        {(["desktop", "phone"] as const).map((id) => (
          <MenuItem key={id} id={id} className="menu-item" textValue={widths[id]} data-testid={`compare-device-${id}`}>
            <Icon name={id === device ? "check" : id} />
            <span className="menu-item-text">{widths[id]}</span>
          </MenuItem>
        ))}
      </MenuSection>
      <Separator className="menu-separator" />
      <MenuSection
        className="menu-section"
        aria-label={t("compare.display")}
        selectionMode="multiple"
        selectedKeys={chosen}
        onSelectionChange={(keys) => {
          if (keys === "all") return;
          if (keys.has("outline") !== outline) onOutline(keys.has("outline"));
          else if (!unsynced && together !== null) onTogether(keys.has("together"));
        }}
      >
        {options.map((o) => (
          <MenuItem key={o.id} id={o.id} className="menu-item" textValue={o.label} isDisabled={o.disabled} data-testid={`compare-${o.id}`}>
            <span className="review-menu-check" aria-hidden="true">
              {chosen.includes(o.id) ? <Icon name="check" /> : null}
            </span>
            <span className="menu-item-text">{o.label}</span>
          </MenuItem>
        ))}
      </MenuSection>
    </>
  );
}

export function DisplayMenu(props: DisplayMenuProps) {
  const { t } = useI18n();
  return (
    <MenuTrigger>
      <AriaButton className="bar-button bar-icon-button" aria-label={t("compare.displayMenu")} data-testid="compare-display">
        <Icon name={props.device} />
      </AriaButton>
      <Popover className="popover menu-popover" placement="top" offset={8}>
        <Menu className="menu" aria-label={t("compare.displayMenu")}>
          <DisplayItems {...props} />
        </Menu>
      </Popover>
    </MenuTrigger>
  );
}

export interface ReviewStripProps {
  steps: ChangeStepsProps;
  /** What the stage shows: a side of the page, or another view. Null where only the text can show. */
  shows: { /** Null where there is one page, with no other side. */ side: { shown: CompareSide; labels: Readonly<Record<CompareSide, string>>; onSide: (side: CompareSide) => void } | null; view: CompareView; views: readonly CompareView[]; onView: (view: CompareView) => void } | null;
}

/** On a phone, over the bar and in reach of the thumb: the steps from change to change, and what the stage shows as one control. */
export function ReviewStrip({ steps, shows }: ReviewStripProps) {
  const { t } = useI18n();
  const sides = { before: t("compare.before.short"), after: t("compare.after.short") } as const;
  return (
    <div className="review-thumb" data-testid="review-thumb">
      <ChangeSteps {...steps} short />
      {shows === null ? null : (
        <ToggleButtonGroup
          className="review-shows"
          aria-label={t("compare.view")}
          selectionMode="single"
          disallowEmptySelection
          selectedKeys={[shows.view === "page" && shows.side !== null ? shows.side.shown : shows.view]}
          onSelectionChange={(keys) => {
            const [next] = [...keys];
            if (next === "before" || next === "after") shows.side?.onSide(next);
            else {
              const view = shows.views.find((v) => v === next);
              if (view) shows.onView(view);
            }
          }}
        >
          {shows.side === null
            ? null
            : (["before", "after"] as const).map((side) => (
                <ToggleButton key={side} id={side} className="review-show" aria-label={`${sides[side]}: ${shows.side?.labels[side] ?? ""}`} data-testid={`compare-side-${side}`}>
                  {sides[side]}
                </ToggleButton>
              ))}
          {shows.views
            .filter((v) => v !== "page" || shows.side === null)
            .map((v) => (
              <ToggleButton key={v} id={v} className="review-show" data-testid={VIEWS[v].testId}>
                {t(VIEWS[v].label)}
              </ToggleButton>
            ))}
        </ToggleButtonGroup>
      )}
    </div>
  );
}
