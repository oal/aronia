// The full-screen preview's bar (docs/spec/13-admin.md#full-screen-m22-a): a labelled toolbar along the bottom edge with
// the layer (Shared drafts, or the changeset in its colour), the locale, the page's title and path, the device control,
// Reload, Edit (the page's entry in the editor), Edit {title} for a region of another entry the person clicked, Open in
// a new tab, the assistant's button (M22-C) and Exit, always last. It folds to a small handle at the corner.
// It comes first in the tab order (the frame after it) and takes the focus when it shows; it takes no shortcut from the
// browser or the site. Holds no rule: the page around it says what each control does.
import { useEffect, useRef, type ReactNode } from "react";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { DeviceWidth } from "../../editor/preview/link.js";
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
  onOpenTab: (() => void) | null;
  onExit: () => void;
  folded: boolean;
  onFold: (folded: boolean) => void;
  /** Controls a later feature puts before Exit (the assistant's button). */
  extra?: ReactNode;
}

/** The first control in an element that takes the focus. */
function firstControl(root: HTMLElement | null): HTMLElement | null {
  return root?.querySelector<HTMLElement>('button:not([disabled]), [href], input, select, [tabindex]:not([tabindex="-1"])') ?? null;
}

export function PreviewBar({ changeset, changesetTitle = null, language, title, path, device, onDevice, onReload, onEdit, other, editing, saving, onOpenTab, onExit, folded, onFold, extra }: PreviewBarProps) {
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
  const enabled = [onReload, onEdit, onOpenTab, other, device].map((x) => x !== null).join();
  useEffect(() => {
    const now = firstControl(bar.current);
    if (folded || placed.current === null || now === null || now === placed.current || document.activeElement !== placed.current) return;
    placed.current = now;
    now.focus();
  }, [folded, enabled]);
  if (folded) {
    return (
      <button ref={handle} type="button" className="fs-handle" aria-label={t("fullScreen.unfold")} aria-expanded="false" onClick={() => onFold(false)} data-testid="fs-unfold">
        <span className="fs-handle-mark" aria-hidden="true" />
      </button>
    );
  }
  return (
    <div ref={bar} className="fs-bar" role="toolbar" aria-label={t("fullScreen.bar")} data-testid="fs-bar">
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
        ) : saving ? (
          <span className="fs-saving muted" data-testid="fs-saving">
            {saving}
          </span>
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
  );
}
