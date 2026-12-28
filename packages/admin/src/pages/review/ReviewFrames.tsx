// The page under review on the stage: as it is now and with the changeset, side by side or one at a time (with the choice of
// which over it). Both sides stay loaded whatever the view or the change, and behind an entry that shows its text; only
// another site's preview address is another pair of frames. Holds no rule.
import { ToggleButton, ToggleButtonGroup } from "react-aria-components";
import type { FocusRequest, OutlineSet, PreviewChannel, ScrollPosition } from "../../editor/preview/link.js";
import { useI18n } from "../../i18n/i18n.js";
import { CompareFrame, type FrameStatus, type RevealRequest } from "../compare/CompareFrame.js";
import type { CompareSide } from "../compare/scroll.js";
import type { CompareDevice } from "../compare/search.js";
import type { ShownPage } from "./pages.js";

export interface ReviewFramesProps {
  id: string;
  page: ShownPage;
  /** A published changeset: each side reads the versions it replaced or published. */
  versions: boolean;
  labels: Readonly<Record<CompareSide, string>>;
  placeholders: Readonly<Record<CompareSide, { title: string; text: string }>>;
  channels: Readonly<Record<CompareSide, PreviewChannel>>;
  /** One frame at a time, `side`; both side by side when false. */
  single: boolean;
  side: CompareSide;
  /** Null where the choice of side is elsewhere (a phone's strip over the bar). */
  onSide: ((side: CompareSide) => void) | null;
  /** Kept behind the text: loaded and laid out, and out of reach. */
  behind: boolean;
  /** Which sides load now (editor/preview/support.ts). */
  live: Readonly<Record<CompareSide, boolean>>;
  device: CompareDevice;
  outlines: Readonly<Record<CompareSide, OutlineSet>> | null;
  reveal: Readonly<Record<CompareSide, RevealRequest | null>>;
  /** The entry to highlight where the site's overlay doesn't compare. */
  fallback: string | null;
  hints: boolean;
  onScroll: (side: CompareSide, position: ScrollPosition) => void;
  onShowing: (side: CompareSide, path: string, own: boolean) => void;
  onFocus: (focus: FocusRequest) => void;
  onStatus: (side: CompareSide, status: FrameStatus | null) => void;
}

const SIDES = ["before", "after"] as const;

export function ReviewFrames({ id, page, versions, labels, placeholders, channels, single, side, onSide, behind, live, device, outlines, reveal, fallback, hints, onScroll, onShowing, onFocus, onStatus }: ReviewFramesProps) {
  const { t } = useI18n();
  return (
    <div className="review-pages" data-behind={behind ? "true" : undefined} aria-hidden={behind ? true : undefined}>
      {single && onSide !== null ? (
        <div className="review-side">
          <ToggleButtonGroup
            className="review-side-choice"
            aria-label={t("compare.side")}
            selectionMode="single"
            disallowEmptySelection
            selectedKeys={[side]}
            onSelectionChange={(keys) => {
              const next = SIDES.find((s) => keys.has(s));
              if (next) onSide(next);
            }}
          >
            {SIDES.map((at) => (
              <ToggleButton key={at} id={at} className={`review-side-button review-side-${at}`} data-testid={`compare-side-${at}`}>
                <span className="review-side-body" title={hints ? t("compare.sideHint", { side: labels[at] }) : undefined}>
                  <span className="compare-frame-swatch" aria-hidden="true" />
                  {labels[at]}
                </span>
              </ToggleButton>
            ))}
          </ToggleButtonGroup>
          <span className="compare-frame-path">{page[side] ?? "—"}</span>
        </div>
      ) : null}
      <div key={`${page.site}:${page.linkLocale ?? ""}`} className="compare-frames" data-single={single ? "true" : undefined} data-device={device}>
        {SIDES.map((at) => (
          <CompareFrame
            key={at}
            side={at}
            template={page.template}
            site={page.site ?? ""}
            changeset={id}
            linkLocale={page.linkLocale}
            device={device}
            fallback={fallback}
            versions={versions}
            label={labels[at]}
            channel={channels[at]}
            path={page[at]}
            placeholder={placeholders[at]}
            hidden={single && side !== at}
            live={live[at]}
            outline={outlines?.[at] ?? null}
            reveal={reveal[at]}
            onScroll={onScroll}
            onShowing={onShowing}
            onFocus={onFocus}
            onStatus={onStatus}
          />
        ))}
      </div>
    </div>
  );
}
