// Uploading files into assets (docs/spec/13-admin.md#assets), for the media library and the asset picker: each file is
// uploaded (uploads.create, with its progress), then made an asset entry of the type that fits it where the tab's edits
// go. A few run at once; each shows its progress and, when the core refuses it (too large, too many pixels, a type the
// host doesn't take), the core's reason on that file. Nothing here decides what is allowed.
//
// A file can be cancelled while it waits or uploads (each, or all at once): its request is aborted and no asset entry
// is made for it (the entry is made only after the upload answers, and not for a cancelled file; a blob the host stored
// before the abort is left unreferenced, which its sweep removes). Leaving the library while files upload asks first,
// and leaving cancels them; a queue that goes away (the picker closed) cancels what it still runs.
import { useBlocker } from "@tanstack/react-router";
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { describeProblem } from "../../api.js";
import { useApp } from "../../app.js";
import { createAssetEntry } from "../../components/assets.js";
import { Icon } from "../../components/icons.js";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { sizeText } from "../../model/assets.js";
import type { FormModel } from "../../model/form.js";

export type UploadState = "waiting" | "uploading" | "creating" | "done" | "refused" | "cancelled";

/** Whether a file is still on its way (cancellable while it waits or uploads; making its entry can't be stopped). */
export function isActive(state: UploadState): boolean {
  return state === "waiting" || state === "uploading" || state === "creating";
}

export interface UploadItem {
  key: string;
  name: string;
  size: number;
  /** Bytes sent so far. */
  loaded: number;
  state: UploadState;
  /** Why the core refused the file (its detail and hint), when it did. */
  problem: { message: string; hint: string | null } | null;
  /** The asset entry made for it. */
  entry: { id: string; type: string; title: string | null } | null;
}

/** How many files upload at once. */
const PARALLEL = 3;

let counter = 0;

/** A queue of uploads into new asset entries; `onCreated` hears of each entry made. */
export function useUploadQueue({
  model,
  candidates,
  site = null,
  locale,
  changeset,
  onCreated,
}: {
  model: FormModel;
  /** The asset types a file may go into (type keys). */
  candidates: readonly string[];
  site?: string | null;
  locale: string | null;
  changeset: string | null;
  onCreated?: (entry: { id: string; type: string; title: string | null }) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, upload } = useApp();
  const [items, setItems] = useState<UploadItem[]>([]);
  const [announcement, setAnnouncement] = useState("");
  const waiting = useRef<{ key: string; file: File }[]>([]);
  const running = useRef(0);
  const live = useRef(true);
  // Each running upload's abort, and the files cancelled (so an answer that comes after makes no entry).
  const aborts = useRef(new Map<string, AbortController>());
  const cancelled = useRef(new Set<string>());
  const latest = useRef({ model, candidates, site, locale, changeset, onCreated });
  latest.current = { model, candidates, site, locale, changeset, onCreated };
  useEffect(() => {
    live.current = true;
    const running = aborts.current;
    return () => {
      live.current = false;
      // The queue goes away (the page left, the picker closed): what still waits or uploads is cancelled.
      waiting.current = [];
      for (const [key, controller] of running) {
        cancelled.current.add(key);
        controller.abort();
      }
    };
  }, []);

  const update = useCallback((key: string, change: Partial<UploadItem>) => {
    if (live.current) setItems((all) => all.map((item) => (item.key === key ? { ...item, ...change } : item)));
  }, []);

  const pump = useCallback(() => {
    while (running.current < PARALLEL && waiting.current.length > 0) {
      const next = waiting.current.shift()!;
      running.current++;
      const { key, file } = next;
      void (async () => {
        const scope = latest.current;
        const controller = new AbortController();
        aborts.current.set(key, controller);
        try {
          update(key, { state: "uploading" });
          const { blob } = await upload(file, {
            signal: controller.signal,
            onProgress: (loaded, total) => update(key, { loaded: total > 0 ? Math.round((loaded / total) * file.size) : 0 }),
          });
          aborts.current.delete(key);
          if (cancelled.current.has(key)) return;
          update(key, { state: "creating", loaded: file.size });
          const { entry, type } = await createAssetEntry(api, scope.model, blob, {
            candidates: scope.candidates,
            site: scope.site,
            locale: scope.locale,
            changeset: scope.changeset,
            noType: t("editor.asset.noType"),
          });
          const made = { id: entry.entry.id, type, title: entry.entry.sys.title ?? null };
          update(key, { state: "done", entry: made });
          if (live.current) setAnnouncement(t("assets.upload.done", { name: file.name }));
          scope.onCreated?.(made);
        } catch (error) {
          if (cancelled.current.has(key)) return;
          const view = describeProblem(error, i18n);
          update(key, { state: "refused", problem: { message: view.message, hint: view.hint } });
          if (live.current) setAnnouncement(t("assets.upload.refusedAnnounce", { name: file.name, reason: view.message }));
        } finally {
          aborts.current.delete(key);
          running.current--;
          pump();
        }
      })();
    }
  }, [api, upload, update, i18n, t]);

  const add = useCallback(
    (files: readonly File[]) => {
      if (files.length === 0) return;
      const added = files.map((file) => ({ key: `u${++counter}`, file }));
      setItems((all) => [...all, ...added.map(({ key, file }): UploadItem => ({ key, name: file.name, size: file.size, loaded: 0, state: "waiting", problem: null, entry: null }))]);
      setAnnouncement(t("assets.upload.started", { count: files.length }));
      waiting.current.push(...added);
      pump();
    },
    [pump, t],
  );

  /** Cancels files that wait or upload (every such file without keys); those making their entry finish. */
  const cancel = useCallback(
    (keys?: readonly string[]) => {
      const chosen = keys ? new Set(keys) : null;
      const stopped: string[] = [];
      waiting.current = waiting.current.filter(({ key }) => {
        if (chosen && !chosen.has(key)) return true;
        stopped.push(key);
        return false;
      });
      for (const [key, controller] of aborts.current) {
        if (chosen && !chosen.has(key)) continue;
        stopped.push(key);
        controller.abort();
      }
      for (const key of stopped) cancelled.current.add(key);
      if (stopped.length === 0 || !live.current) return;
      const set = new Set(stopped);
      setItems((all) => all.map((item) => (set.has(item.key) && (item.state === "waiting" || item.state === "uploading") ? { ...item, state: "cancelled" } : item)));
      setAnnouncement(t("assets.upload.cancelledAnnounce", { count: stopped.length }));
    },
    [t],
  );

  const clear = useCallback(() => setItems((all) => all.filter((item) => isActive(item.state))), []);
  const busy = items.some((item) => isActive(item.state));
  return { items, add, cancel, clear, busy, announcement };
}

/** The queue: each file's name, size, progress or outcome, and the core's reason for a refusal. */
export function UploadList({
  items,
  busy,
  onClear,
  onCancel,
  renderDone,
}: {
  items: readonly UploadItem[];
  busy: boolean;
  onClear: () => void;
  /** Cancels these files, or every one still waiting or uploading without keys. */
  onCancel: (keys?: readonly string[]) => void;
  /** What a finished file links to (the library: Open; the picker: Choose). */
  renderDone?: (item: UploadItem) => ReactNode;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  if (items.length === 0) return null;
  const refused = items.filter((item) => item.state === "refused").length;
  const done = items.filter((item) => item.state === "done").length;
  const cancellable = items.some((item) => item.state === "waiting" || item.state === "uploading");
  return (
    <section className="upload-list" aria-labelledby="upload-list-title" data-testid="upload-list">
      <header className="upload-list-header">
        <h2 id="upload-list-title" className="upload-list-title">
          {busy ? t("assets.upload.busy") : t("assets.upload.title")}
        </h2>
        <span className="muted">{t("assets.upload.summary", { done, refused, count: items.length })}</span>
        {cancellable ? (
          <Button size="sm" variant="quiet" onPress={() => onCancel()} data-testid="upload-cancel-all">
            {t("assets.upload.cancelAll")}
          </Button>
        ) : null}
        {!busy ? (
          <Button size="sm" variant="quiet" onPress={onClear}>
            {t("assets.upload.clear")}
          </Button>
        ) : null}
      </header>
      <ul className="upload-items">
        {items.map((item) => (
          <li key={item.key} className="upload-item" data-state={item.state} data-testid="upload-item">
            <Icon name={item.state === "refused" ? "alert" : item.state === "done" ? "check" : item.state === "cancelled" ? "close" : "upload"} className="upload-icon" />
            <div className="upload-main">
              <div className="upload-line">
                <span className="upload-name">{item.name}</span>
                <span className="upload-size muted">{sizeText(item.size, i18n.number)}</span>
              </div>
              {item.state === "uploading" || item.state === "waiting" || item.state === "creating" ? (
                <>
                  <progress
                    className="upload-progress"
                    max={Math.max(item.size, 1)}
                    value={item.loaded}
                    aria-label={t("assets.upload.progressOf", { name: item.name })}
                    aria-valuetext={t("assets.upload.percent", { percent: item.size > 0 ? Math.round((item.loaded / item.size) * 100) : 0 })}
                  />
                  <span className="upload-status muted">
                    {item.state === "waiting"
                      ? t("assets.upload.waiting")
                      : item.state === "creating"
                        ? t("assets.upload.creating")
                        : t("assets.upload.percent", { percent: item.size > 0 ? Math.round((item.loaded / item.size) * 100) : 0 })}
                  </span>
                </>
              ) : null}
              {item.state === "refused" && item.problem ? (
                <p className="upload-problem">
                  <strong>{t("assets.upload.refused")}</strong> {item.problem.message}
                  {item.problem.hint ? <span className="upload-hint"> {item.problem.hint}</span> : null}
                </p>
              ) : null}
              {item.state === "done" ? <span className="upload-status">{renderDone ? renderDone(item) : t("assets.upload.uploaded")}</span> : null}
              {item.state === "cancelled" ? <span className="upload-status muted">{t("assets.upload.cancelled")}</span> : null}
            </div>
            {item.state === "waiting" || item.state === "uploading" ? (
              <Button size="sm" variant="quiet" onPress={() => onCancel([item.key])} aria-label={t("assets.upload.cancelOf", { name: item.name })} data-testid="upload-cancel">
                {t("common.cancel")}
              </Button>
            ) : null}
          </li>
        ))}
      </ul>
    </section>
  );
}

/**
 * Leaving a page while files upload: the router asks first (and the browser on unload); leaving cancels them, staying
 * lets them finish. A filter or view change (the same page) doesn't ask. Returns the dialog to render.
 */
export function useUploadLeaveCheck(busy: boolean, cancel: () => void): ReactNode {
  const { t } = useI18n();
  // Leaving the page, not changing its filters or view (the same path with another search).
  const blocker = useBlocker({ shouldBlockFn: ({ current, next }) => busy && next.pathname !== current.pathname, enableBeforeUnload: () => busy, withResolver: true });
  const open = blocker.status === "blocked";
  return (
    <ModalOverlay className="modal-overlay" isOpen={open} onOpenChange={(next) => (next ? undefined : blocker.reset?.())} isDismissable>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="upload-leave-dialog">
          <Heading slot="title" className="dialog-title">
            {t("assets.upload.leave.title")}
          </Heading>
          <div className="dialog-body">
            <p>{t("assets.upload.leave.text")}</p>
          </div>
          <div className="dialog-actions">
            <Button onPress={() => blocker.reset?.()} data-testid="upload-leave-stay">
              {t("assets.upload.leave.stay")}
            </Button>
            <Button
              variant="danger"
              onPress={() => {
                cancel();
                blocker.proceed?.();
              }}
              data-testid="upload-leave-go"
            >
              {t("assets.upload.leave.go")}
            </Button>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
