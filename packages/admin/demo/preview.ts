// The demonstration's stand-in for a front end reading drafts with a preview token: the preview page (demo/public/
// preview) asks this page for the article in its token's layer and locale over a BroadcastChannel, and is told to ask
// again after every write. Its own channel and message names, apart from the real preview protocol (aronia:ready,
// aronia:focus and aronia:highlight, which the page speaks to the pane as a real site's bridge does). Never imported
// by the app.
import type { DemoStore } from "./host.js";

export const PREVIEW_CHANNEL = "aronia-demo:preview";

/** `id` is this page load's own: a second tab of the demo (its own store) answers only its own preview pages. */
export function servePreview(store: DemoStore, id: string): void {
  if (typeof BroadcastChannel === "undefined") return;
  const channel = new BroadcastChannel(`${PREVIEW_CHANNEL}:${id}`);
  channel.addEventListener("message", (event: MessageEvent) => {
    const data: unknown = event.data;
    if (typeof data !== "object" || data === null) return;
    const m = data as { type?: unknown; token?: unknown; locale?: unknown };
    if (m.type !== "ask" || typeof m.token !== "string" || typeof m.locale !== "string") return;
    // The token's secret names its layer (demo/host.ts makes it): `demo-shared` or `demo-<changeset>`.
    const layer = m.token.startsWith("demo-") ? m.token.slice(5) : "shared";
    channel.postMessage({ type: "draft", token: m.token, locale: m.locale, fields: store.preview(layer, m.locale) });
  });
  store.subscribe(() => channel.postMessage({ type: "changed" }));
}
