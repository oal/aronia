// The `<aronia-preview>` element AroniaPreview.astro renders in preview: the badge, the visual-editing overlay and the
// bridge, for as long as the element is on the page. A module of its own, so that only a page with the element loads it.

import { mountPreviewOverlay, reloadPreview, startPreviewBridge, type PreviewSession } from "@aronia-cms/preview";

/** Defines the element, once. The elements on the page mount then; one taken off the page before that never does. */
export function definePreviewElement(): void {
  if (customElements.get("aronia-preview")) return;

  class AroniaPreviewElement extends HTMLElement {
    #stop: (() => void) | undefined;

    connectedCallback() {
      const session = JSON.parse(this.dataset["session"] ?? "null") as PreviewSession | null;
      if (!session) return;
      const exitUrl = this.dataset["exitUrl"];
      const streamUrl = this.dataset["streamUrl"];
      const unmount = mountPreviewOverlay({ session, ...(exitUrl ? { exitUrl } : {}) });
      // A full reload (naming the admin pane's slot): the server renders the page (server islands included) with the new draft.
      const stop = startPreviewBridge({ position: session.position, refresh: () => reloadPreview(), ...(streamUrl ? { streamUrl } : {}) });
      this.#stop = () => {
        stop();
        unmount();
      };
    }

    disconnectedCallback() {
      this.#stop?.();
    }
  }

  customElements.define("aronia-preview", AroniaPreviewElement);
}
