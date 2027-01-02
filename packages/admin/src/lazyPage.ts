// The pages that are chunks of their own (docs/spec/13-admin.md#pages-that-load-when-opened). Their files are named by
// their content, so a tab opened before an upgrade asks the upgraded host for names it no longer has. The page then
// loads itself again at the address that was asked for, with the new build. It never does so twice for one build, nor
// while something only this page's memory holds would go: then, or when the host can't be reached, the page says so
// (components/PageError.tsx) and the person reloads when they are ready.
//
// A page is loaded before the router shows it (router.tsx calls `preload` on the route components), so opening a page
// whose script arrives quickly never shows a loading state: React's Suspense would keep its fallback up for 300 ms
// (FALLBACK_THROTTLE_MS) once shown. A page that isn't preloaded by its route still shows itself as soon as its script
// arrives, and `fallback` after PAGE_PENDING_MS when it doesn't. `warm` loads only the script, for a pointer or focus
// that may not lead to the page, and never reloads the admin by itself.
import { createElement, useEffect, useState, useSyncExternalStore, type ComponentProps, type ComponentType } from "react";

/** How long a page may take before a loading state is shown, so that a fast page doesn't flash one. */
export const PAGE_PENDING_MS = 200;

/** A page's script couldn't be loaded, and loading the admin again by itself wasn't right. */
export class PageLoadError extends Error {
  override readonly name = "PageLoadError";
}

const holds = new Set<symbol>();

/** Says what a reload would lose now, though leaving the page doesn't (the assistant's text and turn). Returns the undo. */
export function holdReload(): () => void {
  const hold = Symbol();
  holds.add(hold);
  return () => void holds.delete(hold);
}

/** What a route component carries so the router can load its pages before showing it, and a pointer or focus can warm them. */
export interface PageLoads {
  /** Loads the page's script, and reloads the admin when an upgrade left it behind. */
  preload: () => Promise<void>;
  /** Loads the page's script only, without the upgrade check: for a pointer or focus that may not lead to the page. `params` are the link's route params. */
  warm: (params?: Record<string, string>) => void;
}

/** A page loaded on first use, with the loading hooks a route asks for. */
export type LazyPage<T extends ComponentType<any>> = T & PageLoads;

/**
 * A page loaded on first use: one whose script is gone since an upgrade loads the admin again. The router calls
 * `preload` before changing the page, so a fast script never shows a fallback; `fallback` is drawn when the page is
 * shown without that (after PAGE_PENDING_MS) and its script is still not there.
 */
export function lazyPage<T extends ComponentType<any>>(load: () => Promise<{ default: T }>, fallback?: ComponentType): LazyPage<T> {
  let Component: T | null = null;
  let imported: Promise<T> | null = null;
  let settled: Promise<void> | null = null;
  let failure: { error: unknown } | null = null;
  let warmFailed = false;
  let revision = 0;
  const listeners = new Set<() => void>();
  const notify = () => {
    revision++;
    for (const listener of listeners) listener();
  };
  const subscribe = (listener: () => void) => {
    listeners.add(listener);
    return () => void listeners.delete(listener);
  };
  const importPage = (): Promise<T> => {
    if (Component !== null) return Promise.resolve(Component);
    if (imported === null) {
      imported = load().then(
        (module) => {
          Component = module.default;
          notify();
          return module.default;
        },
        (cause: unknown) => {
          // A failed import may be tried again (a script that was gone, then a host that came back).
          imported = null;
          throw cause;
        },
      );
    }
    return imported;
  };
  const preload = (): Promise<void> => {
    if (Component !== null) return Promise.resolve();
    if (failure !== null) return Promise.reject(failure.error);
    if (settled === null) {
      const asked = window.location.pathname;
      settled = importPage().then(
        () => {},
        async (cause: unknown) => {
          if (!(await upgraded(asked))) {
            failure = { error: new PageLoadError("The page's script couldn't be loaded.", { cause }) };
            notify();
            throw failure.error;
          }
          window.location.reload();
          return new Promise<void>(() => {});
        },
      );
    }
    return settled;
  };
  const warm = (): void => {
    if (Component !== null || failure !== null || warmFailed) return;
    void importPage().catch(() => {
      // A pointer that passes over a link isn't tried again on every move; a navigation still tries it.
      warmFailed = true;
    });
  };
  const Page = ((props: ComponentProps<T>) => {
    const shown = useSyncExternalStore(
      subscribe,
      () => revision,
      () => revision,
    );
    const [late, setLate] = useState(false);
    useEffect(() => {
      if (Component !== null || failure !== null) return;
      void preload().catch(() => {});
    }, []);
    useEffect(() => {
      if (Component !== null || failure !== null || fallback === undefined || late) return;
      const timer = setTimeout(() => setLate(true), PAGE_PENDING_MS);
      return () => clearTimeout(timer);
    }, [shown, late]);
    if (Component !== null) return createElement(Component, props);
    if (failure !== null) throw failure.error;
    return late && fallback !== undefined ? createElement(fallback) : null;
  }) as T & PageLoads;
  Page.preload = preload;
  Page.warm = warm;
  return Page;
}

/** Whether the host now serves another build than this tab runs, which this tab may load by itself for the page asked for. */
export async function upgraded(asked: string): Promise<boolean> {
  const build = document.querySelector('script[type="module"][src]')?.getAttribute("src");
  if (!build) return false;
  try {
    const page = await fetch(window.location.href, { cache: "no-store", signal: AbortSignal.timeout(10_000) });
    const html = await page.text();
    // Another page than the admin's (a proxy's, while the host is down) is no build either.
    if (!page.ok || !html.includes('name="aronia-config"') || html.includes(build)) return false;
    // The person has gone on to another page meanwhile, where they may be writing, or something here would go.
    if (window.location.pathname !== asked || holds.size > 0) return false;
    // Once for each build, so hosts that answer with different ones in turn can't keep a tab reloading.
    const key = `aronia:reloaded:${build}`;
    if (sessionStorage.getItem(key) !== null) return false;
    sessionStorage.setItem(key, "1");
    return true;
  } catch {
    // The host doesn't answer, or the browser keeps nothing for the tab.
    return false;
  }
}
