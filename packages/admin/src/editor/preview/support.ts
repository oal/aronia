// Whether a site's preview overlay keeps two frames of one tab apart (M24, docs/spec/07-frontend.md#comparing-two-frames-m24):
// an overlay that names `compare` in its `aronia:ready` keeps each frame's slot state in the frame's own `window.name`; an
// older one keeps it in the tab's `sessionStorage` only, which two frames of one site share, so whichever loaded last would
// decide the slot both read. The admin loads a second frame of a site only once a first said `compare`; until then, and for
// an older overlay, one at a time. What a frame said is kept for the page's life (a reload asks again, in case the site was
// updated), per preview link and site. Holds no rule.
import { useSyncExternalStore } from "react";

/** What the site's overlay said: it compares (two frames at once), or it is older (one at a time). */
export type FrameSupport = "compares" | "older";

/** What the admin knows of each site's overlay, from the first frame of it that said `aronia:ready`. */
export class PreviewSupport {
  private readonly known = new Map<string, FrameSupport>();
  private readonly listeners = new Set<() => void>();

  /** What the site's overlay said, or undefined before a frame of it was ready. */
  get(key: string): FrameSupport | undefined {
    return this.known.get(key);
  }

  /** A frame of the site said `aronia:ready`, naming `compare` or not. */
  set(key: string, support: FrameSupport): void {
    if (this.known.get(key) === support) return;
    this.known.set(key, support);
    for (const listener of this.listeners) listener();
  }

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => void this.listeners.delete(listener);
  };

  /** Forgets everything (tests). */
  clear(): void {
    this.known.clear();
    for (const listener of this.listeners) listener();
  }
}

/** The page's: the compare route and the changeset page's pictures share it. */
export const PREVIEW_SUPPORT = new PreviewSupport();

/** The key a site's overlay is known by: the preview link's template and the site. */
export function supportKey(template: string, site: string): string {
  return `${site}\n${template}`;
}

/** What is known of the site's overlay (undefined until a frame of it was ready). */
export function usePreviewSupport(key: string | null): FrameSupport | undefined {
  return useSyncExternalStore(PREVIEW_SUPPORT.subscribe, () => (key === null ? undefined : PREVIEW_SUPPORT.get(key)));
}
