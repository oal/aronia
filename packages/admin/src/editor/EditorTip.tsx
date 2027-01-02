// The editor's tips (docs/spec/13-admin.md#tips): a line on the bar that explains one of its buttons the first time it
// matters, with an arrow to that button and a ring around it. The button says which tip it answers to with `data-tip`,
// and styles.css draws the arrow and the ring from there, so no script measures anything.
import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { useI18n } from "../i18n/i18n.js";
import { readTips, TIPS, tipsKey, writeTips, type Tip } from "../model/tips.js";

/** How long what was typed has been saved before the tip about publishing: it moves the text's tools, so never under a person who writes. */
export const TIP_PAUSE_MS = 2500;

/** The tips this person has seen, in step with the browser's other tabs, and what marks one as seen. */
function useSeenTips(user: string | null): { seen: readonly Tip[]; see: (tip: Tip) => void } {
  const [seen, setSeen] = useState(() => readTips(user));
  useEffect(() => {
    setSeen(readTips(user));
    const onStorage = (event: StorageEvent) => {
      if (event.key === tipsKey(user)) setSeen(readTips(user));
    };
    window.addEventListener("storage", onStorage);
    return () => window.removeEventListener("storage", onStorage);
  }, [user]);
  const see = (tip: Tip) => {
    if (seen.includes(tip)) return;
    const next = [...new Set([...readTips(user), ...seen, tip])];
    writeTips(user, next);
    setSeen(next);
  };
  return { seen, see };
}

/**
 * The tip to show now, or null. `offers`: whether each has its moment, with its button in the bar. One at a time, and the one
 * that shows stays until it is seen or its moment goes. `hold`: none comes now (something is open over the page), but one
 * that shows stays, so the page doesn't move.
 */
export function useEditorTip(user: string | null, offers: Readonly<Record<Tip, boolean>>, hold: boolean): { tip: Tip | null; see: (tip: Tip) => void } {
  const { seen, see } = useSeenTips(user);
  const shown = useRef<Tip | null>(null);
  const may = (tip: Tip) => offers[tip] && !seen.includes(tip);
  const tip = shown.current !== null && may(shown.current) ? shown.current : hold ? null : (TIPS.find(may) ?? null);
  useLayoutEffect(() => {
    shown.current = tip;
  }, [tip]);
  return { tip, see };
}

const stageOf = (slot: Element | null) => slot?.closest(".editor")?.querySelector(".editor-stage") ?? null;
const coveredStage = (stage: Element | null) => stage !== null && stage.closest('[inert], [aria-hidden="true"]') !== null;

/**
 * Whether something lies over the editor's stage: a dialog, a menu, or the panel or the drawer where it covers the page. Each takes what is
 * under it out of reach with `inert` or `aria-hidden`, which also keeps the live region there from being heard.
 */
export function useStageCovered(slot: Element | null): boolean {
  const [covered, setCovered] = useState(() => coveredStage(stageOf(slot)));
  useLayoutEffect(() => {
    const stage = stageOf(slot);
    if (!stage) return;
    const look = () => setCovered(coveredStage(stage));
    look();
    const observer = new MutationObserver(look);
    for (let el: Element | null = stage; el !== null; el = el.parentElement) observer.observe(el, { attributes: true, attributeFilter: ["inert", "aria-hidden"] });
    return () => observer.disconnect();
  }, [slot]);
  return covered;
}

/** Whether something was saved here and then left alone for a moment; it stays so while the person writes on. */
export function useSavedAndPaused(savedAt: string | null, saved: boolean): boolean {
  const [paused, setPaused] = useState(false);
  useEffect(() => {
    if (paused || savedAt === null || !saved) return;
    const timer = setTimeout(() => setPaused(true), TIP_PAUSE_MS);
    return () => clearTimeout(timer);
  }, [paused, savedAt, saved]);
  return paused;
}

export function EditorTip({ tip, title, text, onClose }: { tip: Tip; title: string; text: string; onClose: () => void }) {
  const { t } = useI18n();
  return (
    <div className="editor-tip" role="group" aria-label={t("tip.label")} data-tip-shown={tip} data-testid="editor-tip">
      <p>
        <strong>{title}.</strong> {text}
      </p>
      <button
        type="button"
        className="button button-sm editor-tip-close"
        // The caret stays in the text the person writes in.
        onMouseDown={(e) => e.preventDefault()}
        onClick={(e) => {
          // Closed from the keyboard, the focus goes on to the button the tip is about.
          if (document.activeElement === e.currentTarget) document.querySelector<HTMLElement>(`.bar [data-tip="${tip}"]`)?.focus();
          onClose();
        }}
      >
        {t("tip.close")}
      </button>
    </div>
  );
}
