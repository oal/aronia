// Preview on a page rendered by Aronia.Razor (docs/spec/07-frontend.md#preview): the badge, the visual-editing overlay, and
// the bridge, which reloads the page when a draft in the stack changes so the host renders the new draft. The page's
// PageView renders <aronia-preview data-session="…"> and loads this only in preview. The same as Astro's AroniaPreview.
import { mountPreviewOverlay, reloadPreview, startPreviewBridge, type PreviewSession } from "@aronia-cms/preview";

class AroniaPreviewElement extends HTMLElement {
  #stop: (() => void) | undefined;

  connectedCallback() {
    const session = JSON.parse(this.dataset["session"] ?? "null") as PreviewSession | null;
    if (!session) return;
    const unmount = mountPreviewOverlay({ session });
    // A full reload that names the admin pane's slot: what the visitor sees is always what the host renders.
    const stop = startPreviewBridge({ position: session.position, refresh: () => reloadPreview() });
    this.#stop = () => {
      stop();
      unmount();
    };
  }

  disconnectedCallback() {
    this.#stop?.();
  }
}

if (!customElements.get("aronia-preview")) customElements.define("aronia-preview", AroniaPreviewElement);
