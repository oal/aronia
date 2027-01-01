// The pages that are chunks of their own (docs/spec/13-admin.md#pages-that-load-when-opened). Their files are named by
// their content, so a tab opened before an upgrade asks the upgraded host for names it no longer has. The page then
// loads itself again at the address that was asked for, with the new build. It never does so twice for one build, nor
// while something only this page's memory holds would go: then, or when the host can't be reached, the page says so
// (components/PageError.tsx) and the person reloads when they are ready.
import { lazy } from "react";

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

/** `React.lazy` for a page: one whose script is gone since an upgrade loads the admin again. */
export const lazyPage: typeof lazy = (load) =>
  lazy(() => {
    const asked = window.location.pathname;
    return load().catch(async (cause: unknown): Promise<never> => {
      if (!(await upgraded(asked))) throw new PageLoadError("The page's script couldn't be loaded.", { cause });
      window.location.reload();
      return new Promise(() => {});
    });
  });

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
