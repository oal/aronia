// The full-screen preview's bar (docs/spec/13-admin.md#full-screen-m22-a): a labelled toolbar along the bottom edge with
// the layer (Shared drafts, or the changeset in its colour), the locale, the page's title and path, the device control,
// Reload, Edit (the page's entry in the editor), Edit {title} for a region of another entry the person clicked, Open in
// a new tab, the assistant's button (M22-C) and Exit, always last. It folds to a small handle at the corner.
// What waits for the person stands on it too: edits kept from pages they left (Go back, Discard), a save that didn't
// arrive (Try again), a change that needs them (its field in the editor) and who else is editing the page. These are
// said in a polite status region that folding leaves in place, and the folded handle is marked and named for them.
// It comes first in the tab order (the frame after it) and takes the focus when it shows; it takes no shortcut from the
// browser or the site. Holds no rule: the page around it says what each control does.
import { useEffect, useLayoutEffect, useRef, type ReactNode } from "react";
import { Icon } from "../../components/icons.js";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { DeviceWidth } from "../../editor/preview/link.js";
import type { SaveState } from "../../editor/session.js";
import { DeviceControl, PreviewLayer } from "../../editor/preview/PreviewPane.js";

export interface PreviewBarProps {
  /** The layer the preview shows: a changeset (with its title once read) or the shared drafts (null). */
  changeset: string | null;
  changesetTitle?: string | null;
  /** The locale's name in the admin's language, or null for a page without one. */
  language: string | null;
  /** The page's title, once its entry is known. */
  title: string | null;
  path: string | null;
  /** The device drawn; null on a phone (the phone is the device: no control). */
  device: DeviceWidth | null;
  onDevice: (device: DeviceWidth) => void;
  onReload: (() => void) | null;
  /** The page's entry in the editor, or null while there is none. */
  onEdit: (() => void) | null;
  /** A region of another entry (or another field) the person clicked: its title and where Edit goes. */
  other: { title: string; onPress: () => void } | null;
  /** The field being edited on the page, by its label. */
  editing: string | null;
  /** How the page's edits are saving, in words (after an edit on the page), or null. */
  saving: string | null;
  /** The save state itself: not saved and needing the person are marked, said aloud and kept on the folded handle. */
  state?: SaveState | null;
  /** Sends a save that didn't arrive again. */
  onRetry?: (() => void) | null;
  /** The field that needs the person (refused, or changed by someone else too), opened in the entry editor. */
  resolve?: { label: string; onPress: () => void } | null;
  /** Who else is editing the page's entry, so the page takes no edits. */
  heldBy?: string | null;
  /** Pages left with an edit that isn't saved: the way back to each, and discarding it. */
  kept?: readonly KeptEdit[];
  onOpenTab: (() => void) | null;
  onExit: () => void;
  folded: boolean;
  onFold: (folded: boolean) => void;
  /** Controls a later feature puts before Exit (the assistant's button). */
  extra?: ReactNode;
}

export interface KeptEdit {
  key: string;
  title: string;
  onBack: () => void;
  onDiscard: () => void;
}

const NOTHING_KEPT: readonly KeptEdit[] = [];

/** The first control in an element that takes the focus. */
function firstControl(root: HTMLElement | null): HTMLElement | null {
  return root?.querySelector<HTMLElement>('button:not([disabled]), [href], input, select, [tabindex]:not([tabindex="-1"])') ?? null;
}

export function PreviewBar({ changeset, changesetTitle = null, language, title, path, device, onDevice, onReload, onEdit, other, editing, saving, state = null, onRetry = null, resolve = null, heldBy = null, kept = NOTHING_KEPT, onOpenTab, onExit, folded, onFold, extra }: PreviewBarProps) {
  const { t } = useI18n();
  const bar = useRef<HTMLDivElement>(null);
  const handle = useRef<HTMLButtonElement>(null);
  // Focus starts on the bar's first enabled control; folding moves it to the handle, unfolding back to the bar. Controls
  // that wait for the page (Reload, Edit, Open in a new tab) are disabled at first: while the focus is still where the
  // bar put it, it moves to an earlier control once one is enabled, so it doesn't stay on a later one (Fold on a phone).
  const first = useRef(true);
  const placed = useRef<HTMLElement | null>(null);
  useEffect(() => {
    const at = first.current;
    first.current = false;
    placed.current = null;
    if (folded) {
      if (!at) handle.current?.focus();
      return;
    }
    // A bar drawn anew (the preview following the assistant's changeset) leaves the focus in the assistant's window.
    if (at && document.activeElement?.closest("#assistant-panel")) return;
    placed.current = firstControl(bar.current);
    placed.current?.focus();
  }, [folded]);
  // How much of the window's bottom the bar (or its handle) takes: on a phone the assistant's sheet sits above it.
  useLayoutEffect(() => {
    const el = folded ? handle.current : bar.current;
    if (!el) return;
    const root = document.documentElement;
    // Hidden under a field's drawer (M23), it keeps the height it had.
    const measure = () => el.getClientRects().length === 0 && el.isConnected && root.dataset["fieldDrawer"] !== undefined ? undefined : root.style.setProperty("--fs-bar-height", `${Math.max(0, Math.ceil(window.innerHeight - el.getBoundingClientRect().top))}px`);
    measure();
    window.addEventListener("resize", measure);
    const observer = typeof ResizeObserver === "function" ? new ResizeObserver(measure) : null;
    observer?.observe(el);
    return () => {
      window.removeEventListener("resize", measure);
      observer?.disconnect();
      root.style.removeProperty("--fs-bar-height");
    };
  }, [folded]);
  const enabled = [onReload, onEdit, onOpenTab, other, device].map((x) => x !== null).join();
  useEffect(() => {
    const now = firstControl(bar.current);
    if (folded || placed.current === null || now === null || now === placed.current || document.activeElement !== placed.current) return;
    placed.current = now;
    now.focus();
  }, [folded, enabled]);
  // A discarded edit takes its buttons (and the focus on them) with it: the focus goes to the bar's first control.
  const keptBefore = useRef(kept.length);
  useEffect(() => {
    const fewer = kept.length < keptBefore.current;
    keptBefore.current = kept.length;
    if (fewer && !folded && (document.activeElement === null || document.activeElement === document.body)) firstControl(bar.current)?.focus();
  }, [kept.length, folded]);
  // Trouble stays said while a save is tried again, so each try isn't announced anew.
  const trouble = useRef<string | null>(null);
  if (state === "unsaved") trouble.current = t("editor.save.unsaved");
  else if (state === "attention") trouble.current = resolve ? `${t("editor.save.attention")}: ${resolve.label}` : t("editor.save.attention");
  else if (state !== "saving") trouble.current = null;
  const waiting = [
    ...(trouble.current !== null ? [trouble.current] : []),
    ...kept.map((edit) => t("fullScreen.kept", { title: edit.title })),
  ];
  const status = (
    <div className="visually-hidden" role="status" aria-live="polite" data-testid="fs-status">
      {[...waiting, ...(heldBy !== null ? [t("fullScreen.heldBy", { name: heldBy })] : [])].map((line, i) => (
        <p key={`${i}|${line}`}>{line}</p>
      ))}
    </div>
  );
  if (folded) {
    const unfold = t("fullScreen.unfold");
    return (
      <>
        {status}
        <button ref={handle} type="button" className="fs-handle" aria-label={waiting.length > 0 ? `${unfold} (${waiting.join(", ")})` : unfold} aria-expanded="false" onClick={() => onFold(false)} data-testid="fs-unfold" data-waiting={waiting.length > 0 ? "true" : undefined}>
          {waiting.length > 0 ? <Icon name="alert" /> : <span className="fs-handle-mark" aria-hidden="true" />}
        </button>
      </>
    );
  }
  return (
    <>
      {status}
      <div ref={bar} className="fs-bar" role="toolbar" aria-label={t("fullScreen.bar")} data-testid="fs-bar">
        {kept.map((edit) => (
          <span key={edit.key} className="fs-kept" data-testid="fs-kept">
            <Icon name="alert" />
            <span className="fs-kept-text">{t("fullScreen.kept", { title: edit.title })}</span>
            <Button size="sm" aria-label={t("fullScreen.kept.backTo", { title: edit.title })} onPress={edit.onBack} data-testid="fs-kept-back">
              {t("fullScreen.kept.back")}
            </Button>
            <Button size="sm" variant="quiet" aria-label={t("fullScreen.kept.discardOn", { title: edit.title })} onPress={edit.onDiscard} data-testid="fs-kept-discard">
              {t("fullScreen.kept.discard")}
            </Button>
          </span>
        ))}
        <span className="fs-where">
          <PreviewLayer changeset={changeset} title={changesetTitle} />
          {language ? (
            <span className="chip fs-locale">
              <span className="visually-hidden">{t("fullScreen.locale")}: </span>
              {language}
            </span>
          ) : null}
          <span className="fs-page">
            {title ? (
              <span className="fs-title" data-testid="fs-title">
                {title}
              </span>
            ) : null}
            {path ? (
              <span className="fs-path mono" data-testid="fs-path">
                {path}
              </span>
            ) : null}
          </span>
          {editing ? (
            <span className="fs-editing" data-testid="fs-editing">
              {t("fullScreen.editing", { label: editing })}
            </span>
          ) : null}
          {heldBy !== null ? (
            <span className="fs-saving" data-testid="fs-held-by">
              {t("fullScreen.heldBy", { name: heldBy })}
            </span>
          ) : null}
          {saving && (!editing || state === "unsaved" || state === "attention") ? (
            <span className={`fs-saving${state === "unsaved" || state === "attention" ? " fs-trouble" : " muted"}`} data-testid="fs-saving">
              {state === "unsaved" || state === "attention" ? <Icon name="alert" /> : null}
              {saving}
            </span>
          ) : null}
          {state === "unsaved" && onRetry ? (
            <Button size="sm" onPress={onRetry} data-testid="fs-retry">
              {t("editor.save.retry")}
            </Button>
          ) : null}
          {resolve ? (
            <Button size="sm" icon="pencil" onPress={resolve.onPress} data-testid="fs-resolve">
              {t("fullScreen.resolve", { label: resolve.label })}
            </Button>
          ) : null}
        </span>
        <span className="fs-controls">
          {device !== null ? <DeviceControl device={device} onChange={onDevice} /> : null}
          <Button size="sm" variant="quiet" icon="reload" aria-label={t("preview.reload")} onPress={() => onReload?.()} isDisabled={onReload === null} />
          {other ? (
            <Button size="sm" icon="pencil" onPress={other.onPress} data-testid="fs-edit-other">
              {t("fullScreen.editOther", { title: other.title })}
            </Button>
          ) : null}
          <Button size="sm" icon="pencil" onPress={() => onEdit?.()} isDisabled={onEdit === null} data-testid="fs-edit">
            {t("fullScreen.edit")}
          </Button>
          <Button size="sm" variant="quiet" icon="external" aria-label={t("preview.openTab")} onPress={() => onOpenTab?.()} isDisabled={onOpenTab === null} />
          <Button size="sm" variant="quiet" icon="chevronDown" aria-label={t("fullScreen.fold")} aria-expanded="true" onPress={() => onFold(true)} data-testid="fs-fold" />
          {extra}
          <Button size="sm" variant="primary" icon="close" onPress={onExit} data-testid="fs-exit">
            {t("fullScreen.exit")}
          </Button>
        </span>
      </div>
    </>
  );
}
