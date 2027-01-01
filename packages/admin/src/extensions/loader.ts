// Loads an admin extension's stylesheets and entry script on first show (ADR 0047, docs/spec/13-admin.md#extensions).
// One import serves every field that uses the extension. Stylesheets finish loading before the editor shows. The
// bare imports inside the extension (`react`, `react-dom`, `react/jsx-runtime`, `@aronia-cms/admin-extensions`)
// resolve through the page's import map to this build's files.
import { useCallback, useSyncExternalStore } from "react";
import type { AdminExtension } from "@aronia-cms/admin-extensions";
import type { AdminExtensionConfig } from "../config.js";

/** How long an extension has to load, stylesheets and entry script together, before the built-in editor takes over. */
export const EXTENSION_LOAD_TIMEOUT_MS = 10_000;

export type ExtensionLoadState =
  | { readonly status: "loading" }
  | { readonly status: "ready"; readonly module: AdminExtension }
  | { readonly status: "failed"; readonly reason: string; readonly error?: unknown };

interface Entry {
  state: ExtensionLoadState;
  listeners: Set<() => void>;
  timer: ReturnType<typeof setTimeout> | null;
}

/**
 * The dynamic import of an extension's entry script. A test (or another loader) may replace `importScript` to hold
 * the import, make it fail, or count the requests.
 */
export const extensionLoader = {
  importScript(url: string): Promise<unknown> {
    return import(/* @vite-ignore */ url);
  },
};

const entries = new Map<string, Entry>();
const styleLoads = new Map<string, Promise<void>>();
let revision = 0;
const revisionListeners = new Set<() => void>();

/** The key a config's loaded module is kept under: the base, script and styles it names. */
export function extensionKey(config: AdminExtensionConfig): string {
  return [config.name, config.base, config.script, config.styles.join(",")].join("\u001f");
}

/** A file's address under the extension's base. */
export function extensionFileUrl(config: AdminExtensionConfig, file: string): string {
  return `${config.base}${file}`;
}

/** Puts one stylesheet in the page once, resolving when it has loaded (or failed: an unstyled editor is better than none). */
export function loadExtensionStyle(url: string): Promise<void> {
  const known = styleLoads.get(url);
  if (known !== undefined) return known;
  const promise = new Promise<void>((resolve) => {
    if (typeof document === "undefined") {
      resolve();
      return;
    }
    const existing = [...document.querySelectorAll("link[data-aronia-extension-style]")].find((link) => link.getAttribute("data-aronia-extension-style") === url);
    if (existing !== undefined && existing !== null) {
      resolve();
      return;
    }
    const link = document.createElement("link");
    link.rel = "stylesheet";
    link.href = url;
    link.setAttribute("data-aronia-extension-style", url);
    let settled = false;
    const finish = () => {
      if (settled) return;
      settled = true;
      resolve();
    };
    link.addEventListener("load", finish, { once: true });
    link.addEventListener(
      "error",
      () => {
        console.error(`Admin extension stylesheet '${url}' failed to load.`);
        link.remove();
        styleLoads.delete(url);
        finish();
      },
      { once: true },
    );
    document.head.appendChild(link);
  });
  styleLoads.set(url, promise);
  return promise;
}

function settle(entry: Entry, state: ExtensionLoadState): void {
  if (entry.state.status !== "loading") return;
  entry.state = state;
  if (entry.timer !== null) {
    clearTimeout(entry.timer);
    entry.timer = null;
  }
  revision++;
  for (const listener of revisionListeners) listener();
  for (const listener of entry.listeners) listener();
}

function startTimer(entry: Entry, config: AdminExtensionConfig): void {
  if (entry.state.status !== "loading" || entry.timer !== null) return;
  entry.timer = setTimeout(() => {
    entry.timer = null;
    if (entry.state.status !== "loading") return;
    const reason = `it didn't load within ${EXTENSION_LOAD_TIMEOUT_MS / 1000} seconds`;
    console.error(`Admin extension '${config.name}' cannot be used: ${reason}.`);
    settle(entry, { status: "failed", reason });
  }, EXTENSION_LOAD_TIMEOUT_MS);
}

/** Starts (once) the extension's stylesheets and entry script, and returns the shared entry. */
export function loadExtension(config: AdminExtensionConfig): Entry {
  const key = extensionKey(config);
  const known = entries.get(key);
  if (known !== undefined) return known;
  const entry: Entry = { state: { status: "loading" }, listeners: new Set(), timer: null };
  entries.set(key, entry);
  const styles = Promise.all(config.styles.map((file) => loadExtensionStyle(extensionFileUrl(config, file))));
  const script = extensionLoader.importScript(extensionFileUrl(config, config.script)).then((loaded: unknown) => {
    const module =
      typeof loaded === "object" && loaded !== null && "default" in loaded
        ? (loaded as { default?: unknown }).default
        : undefined;
    if (typeof module !== "object" || module === null) {
      throw new Error(`Admin extension '${config.name}' has no default export.`);
    }
    return module as AdminExtension;
  });
  Promise.all([styles, script])
    .then(([, module]) => {
      if (entry.state.status === "loading") settle(entry, { status: "ready", module });
    })
    .catch((error: unknown) => {
      if (entry.state.status !== "loading") return;
      const reason = error instanceof Error ? error.message : String(error);
      console.error(`Admin extension '${config.name}' cannot be used: ${reason}`, error);
      settle(entry, { status: "failed", reason, error });
    });
  return entry;
}

const WAITING: ExtensionLoadState = { status: "loading" };

/** The state of an extension, subscribing while a field is shown and starting its 10-second limit then. Null: not to be loaded yet. */
export function useExtension(config: AdminExtensionConfig | null): ExtensionLoadState {
  const subscribe = useCallback(
    (listener: () => void) => {
      if (config === null) return () => undefined;
      const entry = loadExtension(config);
      entry.listeners.add(listener);
      startTimer(entry, config);
      return () => {
        entry.listeners.delete(listener);
        if (entry.listeners.size > 0) return;
        if (entry.timer !== null) {
          clearTimeout(entry.timer);
          entry.timer = null;
        }
        // A load that failed is over when nothing shows its fallback any more: the next form tries again.
        const key = extensionKey(config);
        if (entry.state.status === "failed" && entries.get(key) === entry) entries.delete(key);
      };
    },
    [config],
  );
  const getSnapshot = () => (config === null ? WAITING : loadExtension(config).state);
  return useSyncExternalStore(subscribe, getSnapshot, getSnapshot);
}

/**
 * Re-renders when an extension's load state changes, so a row re-reads its editor's labelling. Active only for a
 * field that names an extension editor.
 */
export function useExtensionRevision(active: boolean): number {
  const subscribe = useCallback(
    (listener: () => void) => {
      if (!active) return () => undefined;
      revisionListeners.add(listener);
      return () => {
        revisionListeners.delete(listener);
      };
    },
    [active],
  );
  return useSyncExternalStore(
    subscribe,
    () => (active ? revision : 0),
    () => (active ? revision : 0),
  );
}

/** The editor's labelling from a loaded extension, if it has one. */
export function extensionLabelling(config: AdminExtensionConfig, editorName: string): "input" | "group" | undefined {
  const entry = entries.get(extensionKey(config));
  if (entry?.state.status !== "ready") return undefined;
  const labelling = entry.state.module.editors?.[editorName]?.labelling;
  return labelling === "input" || labelling === "group" ? labelling : undefined;
}

/** Drops every loaded extension, stylesheet and timer. For tests only; the admin loads each one once per page. */
export function resetExtensionsForTests(): void {
  for (const entry of entries.values()) {
    if (entry.timer !== null) clearTimeout(entry.timer);
    entry.listeners.clear();
  }
  entries.clear();
  styleLoads.clear();
  revision = 0;
  revisionListeners.clear();
  if (typeof document !== "undefined") {
    for (const link of document.querySelectorAll("link[data-aronia-extension-style]")) link.remove();
  }
}
