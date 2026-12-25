// One of the compare route's two frames (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): Before (what is published
// now, a published-only token) or After (the changeset's stack), or for a published changeset either side of its version
// overlay (a token with versions, made again once, unasked, when the Query API calls it outdated; M24-B2), each on a slot of its own (the tab's slot and a letter),
// drawn at the chosen width and scaled to fit, with the page's address above it. The frame's overlay outlines the
// changeset's changed regions (`aronia:outline`: after solid, before dashed) and says where the person scrolled it; an
// overlay that doesn't compare (an older package) highlights the selected entry instead. A side where the page doesn't
// exist shows a placeholder saying why, and one that isn't `live` (the route loads a second frame of a site only once the
// first said it compares, `editor/preview/support.ts`) waits. Holds no rule.
import { useEffect, useRef } from "react";
import { useI18n } from "../../i18n/i18n.js";
import { EmptyState, Notice } from "../../components/ui.js";
import { ProblemNotice } from "../../components/Problem.js";
import { PreviewStage } from "../../editor/preview/PreviewPane.js";
import { DEVICE_PIXELS, samePath, type FocusRequest, type OutlineBlock, type OutlineSet, type PreviewChannel, type ScrollPosition } from "../../editor/preview/link.js";
import { useDeviceFit, usePreviewFrame } from "../../editor/preview/frame.js";
import type { CompareDevice } from "./search.js";
import type { CompareSide } from "./scroll.js";

/**
 * The width Desktop draws a frame at: narrower than the editor's 1280, so two frames side by side are scaled less and
 * their text stays legible, and still a desktop layout on most sites.
 */
export const COMPARE_DESKTOP_PIXELS = 1024;

/** The width each device draws a frame at. */
export function comparePixels(device: CompareDevice): number {
  return device === "phone" ? DEVICE_PIXELS.phone : COMPARE_DESKTOP_PIXELS;
}

/** A change (its entry, field path or block) to bring into view once the frame shows the page asked for: a new `seq` is a new request. */
export interface RevealRequest {
  entry: string;
  seq: number;
  path?: string;
  block?: OutlineBlock;
}

/** What a frame says of itself: whether its page is shown, and whether its overlay compares. */
export interface FrameStatus {
  ready: boolean;
  compares: boolean;
}

export interface CompareFrameProps {
  side: CompareSide;
  /** What the side is called (Live now, Before this changeset, …). */
  label: string;
  /** The changeset is published: each side reads its version overlay. */
  versions: boolean;
  channel: PreviewChannel;
  template: string;
  site: string;
  changeset: string;
  linkLocale: string | null;
  /** The page this side shows; null when it doesn't exist on this side (`placeholder` says why). */
  path: string | null;
  placeholder: { title: string; text: string } | null;
  device: CompareDevice;
  /** Flip mode's other side: kept loaded (and scrolled along) under the one shown. */
  hidden: boolean;
  /**
   * Whether the frame loads: false while the site's other frame hasn't said it compares yet, and for the side not shown when
   * it said it doesn't (an older overlay keeps one slot state per tab, so two frames of a site would share a slot).
   */
  live?: boolean;
  /** The changed regions to outline, or null for none. */
  outline: OutlineSet | null;
  /** The entry to highlight where the overlay doesn't compare. */
  fallback: string | null;
  /** The entry whose first outlined region comes into view once the page asked for shows (`aronia:scrollTo` with it). */
  reveal: RevealRequest | null;
  onScroll: (side: CompareSide, position: ScrollPosition) => void;
  onShowing: (side: CompareSide, path: string, own: boolean) => void;
  onFocus: (focus: FocusRequest) => void;
  onStatus: (side: CompareSide, status: FrameStatus | null) => void;
}

export function CompareFrame(props: CompareFrameProps) {
  const { t } = useI18n();
  const { side, label, path, placeholder, hidden, live = true, onStatus } = props;
  // A side with no page says nothing of scrolling.
  useEffect(() => {
    if (path === null) onStatus(side, null);
  }, [path, side, onStatus]);
  return (
    <section className={`compare-frame compare-frame-${side}`} data-side={side} data-hidden={hidden ? "true" : undefined} aria-label={label} aria-hidden={hidden ? true : undefined} data-testid={`compare-frame-${side}`}>
      <header className="compare-frame-head">
        <span className="compare-frame-label">
          <span className="compare-frame-swatch" aria-hidden="true" />
          {label}
        </span>
        <span className="compare-frame-path" data-testid={`compare-path-${side}`}>
          {path ?? "—"}
        </span>
      </header>
      {path === null ? (
        <div className="compare-placeholder" data-testid={`compare-placeholder-${side}`}>
          <EmptyState icon="preview" title={placeholder?.title ?? t("compare.placeholder.none")}>
            {placeholder ? <p>{placeholder.text}</p> : null}
          </EmptyState>
        </div>
      ) : live ? (
        <LiveFrame {...props} path={path} />
      ) : (
        <p className="preview-state compare-state muted" data-testid={`compare-waiting-${side}`}>
          {t("preview.loading")}
        </p>
      )}
    </section>
  );
}

function LiveFrame({ side, label, versions, channel, template, site, changeset, linkLocale, path, device, outline, fallback, reveal, onScroll, onShowing, onFocus, onStatus }: CompareFrameProps & { path: string }) {
  const { t } = useI18n();
  const frame = usePreviewFrame({
    channel,
    template,
    site,
    changeset,
    linkLocale,
    start: path,
    published: !versions && side === "before",
    versions: versions ? side : null,
    slotSuffix: side === "before" ? "b" : "a",
    compare: true,
    onFocus,
    onShowing: (shown, own) => onShowing(side, shown, own),
    onScroll: (position) => onScroll(side, position),
  });
  const fit = useDeviceFit(comparePixels(device), frame.src);
  // Outlines go to an overlay that compares (the channel sends them again after each load).
  useEffect(() => {
    channel.outline(outline);
  }, [channel, outline]);
  useEffect(() => () => void channel.outline(null), [channel]);
  const compares = frame.ready && channel.has("compare");
  useEffect(() => {
    onStatus(side, { ready: frame.ready, compares });
  }, [side, frame.ready, compares, onStatus]);
  useEffect(() => () => onStatus(side, null), [side, onStatus]);
  // A pick in the rail: once the page asked for shows (after its outlines went), its region comes into view, once.
  const revealed = useRef<number | null>(null);
  useEffect(() => {
    if (reveal === null || revealed.current === reveal.seq || !frame.ready || !compares || frame.showing === null || !samePath(frame.showing, path)) return;
    revealed.current = reveal.seq;
    channel.reveal(reveal.entry, reveal.path ?? null, reveal.block ?? null);
  }, [channel, reveal, frame.ready, frame.showing, compares, path]);
  // An older overlay: the selected entry highlighted, as the editor's pane does.
  useEffect(() => {
    if (!frame.ready || compares) return;
    channel.highlight({ entry: fallback });
  }, [channel, frame.ready, compares, fallback]);

  if (frame.outdated) {
    return (
      <div className="preview-state compare-state" data-testid={`compare-outdated-${side}`}>
        <Notice tone="warning" role="alert">
          <p>{t("compare.outdated")}</p>
        </Notice>
      </div>
    );
  }
  if (frame.token.isError) {
    return (
      <div className="preview-state compare-state">
        <ProblemNotice error={frame.token.error} />
      </div>
    );
  }
  if (!frame.src) return <p className="preview-state compare-state muted">{t("preview.loading")}</p>;
  return (
    <PreviewStage
      className={`preview-stage compare-stage preview-stage-${device}`}
      fit={fit}
      device={device}
      src={frame.src}
      nonce={frame.nonce}
      frameRef={frame.frameRef}
      title={t("compare.frameTitle", { side: label, path })}
      ready={frame.ready}
      showing={frame.showing}
    />
  );
}
