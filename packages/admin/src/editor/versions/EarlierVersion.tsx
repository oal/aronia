// An earlier version on the stage (docs/spec/13-admin.md#saving): its page with what differs from the draft marked, where
// one can be shown (versionPage.ts), else the differences as text; which version it is, whose and from when; and in the bar
// Bring back and the way back to the draft. Drawn over the entry's own page, which stays loaded under it. Holds no rule.
import { useCallback, useEffect, useMemo, useState, type Ref } from "react";
import { createPortal } from "react-dom";
import { throughAgent, useAdminClient } from "../../app.js";
import { BarSlot } from "../../components/frame.js";
import { fieldNameOf } from "../../components/FieldDiff.js";
import { Icon } from "../../components/icons.js";
import { initials } from "../../components/PersonMenu.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, Notice } from "../../components/ui.js";
import { useReferenceTitles } from "../../components/useTitles.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import { actorName } from "../../model/review.js";
import { EntryChanges } from "../../pages/changeset/EntryChanges.js";
import { CompareFrame, type FrameStatus } from "../../pages/compare/CompareFrame.js";
import type { CompareSide } from "../../pages/compare/scroll.js";
import { ChangeSteps, ReviewStrip, ViewControl, type ChangeStepsProps } from "../../pages/review/ReviewBar.js";
import { useLetterKeys } from "../../pages/review/steps.js";
import { changeTargets, useOutlines } from "../../pages/review/targets.js";
import { EntryActions } from "../EditorBar.js";
import { useMediaQuery } from "../preview/layout.js";
import { PreviewChannel, samePath } from "../preview/link.js";
import { supportKey, usePreviewSupport } from "../preview/support.js";
import type { EditorTarget } from "../session.js";
import { WholeHeld } from "../ClaimNote.js";
import { versionKind } from "./kind.js";
import type { Earlier } from "./useEarlier.js";
import { BringBackDialog } from "./BringBackDialog.js";
import { useVersionPage, type Version } from "./versionPage.js";

const nothing = () => undefined;

/** Who made a version: a person's initials, an agent's spark. */
export function VersionMark({ version }: { version: Version }) {
  const { t } = useI18n();
  const agent = throughAgent(version.actor, useAdminClient());
  return (
    <span className={`avatar avatar-sm${agent ? " avatar-agent" : ""}`} aria-hidden="true">
      {agent ? <Icon name="spark" /> : initials(actorName(version.actor, { t }))}
    </span>
  );
}

export interface EarlierVersionProps {
  earlier: Earlier & { version: Version };
  target: EditorTarget;
  type: TypeDef;
  model: FormModel;
  title: string;
  /** The site its page is previewed on; null where the entry has no page of its own to show. */
  site: string | null;
  /** The entry's page has a frame of its own under this one. */
  paned: boolean;
  /** Where the stage and the strip over the bar are. */
  stage: HTMLElement;
  strip: HTMLElement;
  drawer: { open: boolean; label: string; onToggle: () => void; ref?: Ref<HTMLButtonElement> };
  /** On a phone: the steps and the views are in a strip over the bar, the drawer in its "…" menu. */
  compact?: boolean;
}

export function EarlierVersion({ earlier, target, type, model, title, site, paned, stage, strip, drawer, compact = false }: EarlierVersionProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const { version, differences, diff, changes, steps, busy } = earlier;
  const phone = useMediaQuery("(max-width: 759px)");
  const hints = !useMediaQuery("(pointer: coarse), (hover: none)");
  const place = useVersionPage(version, earlier.versions, target, site);
  const page = place.is === "page" ? place.page : null;
  const support = usePreviewSupport(page ? supportKey(page.template, page.site) : null);
  // An older overlay keeps one slot in a tab, which the entry's own page has: a second frame would show the wrong one.
  const older = page !== null && paned && support === "older";
  const waits = place.is === "pending" || (page !== null && paned && support === undefined);
  const showable = page !== null && !older && !waits;
  const [wanted, setWanted] = useState<"page" | "text">("page");
  const view = showable ? wanted : "text";
  const [status, setStatus] = useState<FrameStatus | null>(null);
  // A link followed inside the frame leads away from the entry's page.
  const [walked, setWalked] = useState(false);
  const [round, setRound] = useState(0);
  useEffect(() => {
    setWalked(false);
    setStatus(null);
  }, [version.id, page?.path, round]);
  const onStatus = useCallback((_side: CompareSide, next: FrameStatus | null) => setStatus((now) => (now?.ready === next?.ready && now?.compares === next?.compares ? now : next)), []);
  const channel = useMemo(() => new PreviewChannel(), []);

  const current = steps.current?.key ?? null;
  const row = useMemo(() => ({ id: target.entry, name: title, typeName: typeLabel(model, type.key) }), [target.entry, title, model, type.key]);
  const outlines = useOutlines({ on: true, row, isNew: diff?.created === true, diff: diff ?? undefined, changes, current, titleBefore: null });
  const reveal = useMemo(() => changeTargets(target.entry, steps.current).after, [target.entry, steps.current]);
  const [seq, setSeq] = useState(0);
  useEffect(() => setSeq((n) => n + 1), [current, version.id, view]);
  const before = steps.index > 0;
  const after = steps.index >= 0 && steps.index < changes.length - 1;
  useLetterKeys({ j: () => (after ? steps.move(1) : undefined), k: () => (before ? steps.move(-1) : undefined) });
  const values = useMemo(() => (diff?.parts ?? []).flatMap((p) => p.changes.flatMap((c) => [c.before, c.after])), [diff]);
  const titles = useReferenceTitles(values, target.changeset);

  const stepsProps: ChangeStepsProps = { index: Math.max(0, steps.index), count: changes.length, before, after, onMove: steps.move, hints };
  const onView = (next: string) => setWanted(next === "text" ? "text" : "page");

  const who = actorName(version.actor, { t });
  const when = i18n.dateTime(version.createdAt);
  const [asking, setAsking] = useState(false);
  const same = differences !== null && changes.length === 0;
  const about = same
    ? t("version.same")
    : view === "text"
      ? place.is === "saved"
        ? t("version.noPage.saved")
        : older
          ? t("version.noPage.older")
          : place.is === "none"
            ? t("version.noPage")
            : t("version.text")
      : status?.ready && !status.compares
        ? t("version.unmarked")
        : page?.from === "published"
          ? t("version.page.published")
          : t("version.page");
  const missing = version.wholeKnown !== false ? null : version.whole?.some((p) => p.locale === null) ? "version.textUnknown" : "version.sharedUnknown";
  return (
    <>
      {createPortal(
        <section className="version-stage" aria-label={t("version.stage", { when })} data-view={view} data-testid="version-stage">
          <div className="review-workspace" data-view={view}>
            {view === "text" ? (
              <section className="review-text" ref={earlier.textRef} onScroll={steps.onDiffScroll} aria-labelledby="version-text-title" tabIndex={0} data-testid="version-text">
                <div className="review-text-body">
                  <header className="review-text-head">
                    <h2 id="version-text-title">{t("version.differs")}</h2>
                  </header>
                  {waits || (diff === null && earlier.error === null) ? <Loading label={t("common.loading")} /> : null}
                  {earlier.error !== null ? <ProblemNotice error={earlier.error} /> : null}
                  {!waits && diff !== null ? same ? <p className="muted">{t("version.same")}</p> : <EntryChanges entry={diff} changeset={target.changeset} model={model} titles={titles} currentChange={current} /> : null}
                </div>
              </section>
            ) : null}
            {showable && page !== null ? (
              <div className="review-pages" data-behind={view === "text" ? "true" : undefined} aria-hidden={view === "text" ? true : undefined}>
                <div className="compare-frames" data-single="true" data-device={phone ? "phone" : "desktop"}>
                  <CompareFrame
                    key={`${page.from}:${page.changeset}:${page.path}:${round}`}
                    side={page.from === "after" ? "after" : "before"}
                    label={t("version.label", { when })}
                    versions={page.from !== "published"}
                    channel={channel}
                    template={page.template}
                    site={page.site}
                    changeset={page.changeset}
                    linkLocale={page.linkLocale}
                    path={page.path}
                    placeholder={null}
                    device={phone ? "phone" : "desktop"}
                    hidden={false}
                    outline={outlines?.after ?? null}
                    fallback={target.entry}
                    reveal={reveal === null ? null : { ...reveal, seq }}
                    onScroll={nothing}
                    onShowing={(_side, path, own) => {
                      if (!own) setWalked(!samePath(path, page.path));
                    }}
                    onFocus={nothing}
                    onStatus={onStatus}
                  />
                </div>
              </div>
            ) : null}
          </div>
        </section>,
        stage,
      )}
      {createPortal(
        <>
          {earlier.moved ? (
            <Notice tone="warning" role="alert" testId="version-moved">
              <p>{t("version.moved")}</p>
            </Notice>
          ) : null}
          {earlier.held !== null ? <WholeHeld text={t("claim.whole", { names: earlier.held.names })} onTakeOver={earlier.held.takeOver} /> : null}
          {earlier.problem !== null ? <ProblemNotice error={earlier.problem} /> : differences?.refused ? <ProblemNotice error={differences.refused} /> : null}
          <div className="version-note" role="status" data-testid="version-note">
            <VersionMark version={version} />
            <p className="version-note-text">
              <strong>{t("version.which", { kind: versionKind(version, i18n), when, who })}</strong> {walked ? t("version.walked") : about}
              {!walked && missing !== null ? ` ${t(missing)}` : null}
            </p>
            {walked ? (
              <Button size="sm" onPress={() => setRound((n) => n + 1)}>
                {t("version.walkedBack")}
              </Button>
            ) : null}
          </div>
          {compact ? <ReviewStrip steps={stepsProps} shows={showable ? { side: null, view, views: ["page", "text"], onView } : null} /> : null}
        </>,
        strip,
      )}
      {compact ? null : (
        <BarSlot place="modes">
          <span className="review-bar" data-bar-row="">
            <ChangeSteps {...stepsProps} />
            {showable ? <ViewControl views={["page", "text"]} view={view} onView={onView} /> : null}
          </span>
        </BarSlot>
      )}
      <BarSlot place="action">
        <EntryActions drawer={drawer} main={null} onMain={nothing} menu={[]} onMenu={nothing} compact={compact ? { modes: null, pages: [] } : null} />
        <Button className="version-close" icon="arrowLeft" onPress={earlier.close} data-testid="version-close">
          <span className="bar-long">{t("version.close")}</span>
          <span className="bar-short" aria-hidden="true">
            {t("version.close.short")}
          </span>
        </Button>
        {!earlier.mayBringBack ? null : same ? (
          <span className="bar-nothing">
            <Icon name="check" />
            {t("version.same.short")}
          </span>
        ) : (
          <Button variant="primary" icon="history" onPress={() => (earlier.asks ? setAsking(true) : earlier.bringBack(differences?.parts.filter((p) => p.changes.length > 0) ?? []))} isDisabled={busy || differences === null || differences.refused !== null} data-testid="version-bring-back">
            {t("version.bringBack")}
          </Button>
        )}
      </BarSlot>
      {differences === null ? null : <BringBackDialog isOpen={asking} onOpenChange={setAsking} earlier={earlier} parts={differences.parts} when={when} fieldName={(field) => fieldNameOf(model, type.key, field, t)} />}
    </>
  );
}
