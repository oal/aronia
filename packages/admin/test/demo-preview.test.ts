// The demonstration's preview page (demo/public/preview) speaks the preview protocol on its own, as a plain script: run
// here against the pane's own channel and reader, so a change to the protocol that leaves the page behind fails.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { ids } from "../demo/content.js";
import { PreviewChannel, readPreviewMessage } from "../src/editor/preview/link.js";

const folder = join(dirname(fileURLToPath(import.meta.url)), "../demo/public/preview");
const ORIGIN = "https://demo.example.com";

/** The page framed by a pane: what it posts to the admin, and the pane's channel to it. */
function framed() {
  // Without its stylesheet, which happy-dom doesn't load.
  const html = readFileSync(join(folder, "index.html"), "utf8").replace(/<link rel="stylesheet"[^>]*>/, "");
  const page = new DOMParser().parseFromString(html, "text/html");
  const posted: unknown[] = [];
  const parent = { postMessage: (message: unknown, origin: string) => void (origin === ORIGIN && posted.push(message)) };
  const listeners: ((event: object) => void)[] = [];
  const frameWindow = {
    parent,
    addEventListener: (type: string, listener: (event: object) => void) => void (type === "message" && listeners.push(listener)),
    postMessage: (data: unknown, origin: string) => void (origin === ORIGIN && listeners.forEach((listener) => listener({ data, origin, source: parent }))),
  };
  const location = { hash: "#token=demo-shared", search: "?path=/en/journal/bergen", origin: ORIGIN };
  // No BroadcastChannel: the page keeps the article its markup holds.
  new Function("window", "document", "location", "BroadcastChannel", readFileSync(join(folder, "article.js"), "utf8"))(frameWindow, page, location, undefined);
  // The overlay's comments, built beside the page, are there.
  page.dispatchEvent(new CustomEvent("aronia-demo:comments"));
  const channel = new PreviewChannel(ORIGIN);
  channel.attach({ contentWindow: frameWindow } as unknown as HTMLIFrameElement);
  const field = (name: string) => page.querySelector<HTMLElement>(`[data-field="${name}"]`)!;
  const outlined = () => [...page.querySelectorAll(".is-highlighted")].map((el) => el.getAttribute("data-field"));
  return { posted, channel, field, outlined, page };
}

describe("the demonstration's preview page", () => {
  it("says it is ready, naming no feature it doesn't have", () => {
    const { posted } = framed();
    // Focus, highlight, compare's outlines and scrolling (M24), browsing, and comments by the overlay's own code: a feature named here is one the admin relies on (PreviewChannel.has).
    expect(posted.map(readPreviewMessage)).toEqual([{ kind: "ready", path: "/en/journal/bergen", features: ["compare", "browse", "comments"] }]);
  });

  it("outlines the changed fields the compare route names, dashed for before, and clears them", () => {
    const { channel, page } = framed();
    // What the page said it can do (its aronia:ready), as the pane hears it.
    channel.ready(["compare"]);
    channel.outline({ entries: [{ entry: ids.article, paths: ["summary"] }], style: "dashed", labels: {} });
    expect([...page.querySelectorAll(".is-outlined")].map((el) => el.getAttribute("data-field"))).toEqual(["summary"]);
    expect(page.querySelector(".is-outlined")?.classList.contains("is-dashed")).toBe(true);
    channel.outline(null);
    expect(page.querySelectorAll(".is-outlined")).toHaveLength(0);
  });

  it("asks for no field while the person browses, and does again after", () => {
    const { posted, channel, field } = framed();
    channel.ready(["compare", "browse"]);
    posted.length = 0;
    channel.browse(true);
    field("heading").click();
    expect(posted).toEqual([]);
    channel.browse(false);
    field("heading").click();
    expect(posted).toHaveLength(1);
  });

  it("asks for the field of a region clicked", () => {
    const { posted, field } = framed();
    posted.length = 0;
    field("heading").click();
    expect(posted.map(readPreviewMessage)).toEqual([{ kind: "focus", focus: { entry: ids.article, locale: "en", path: "heading" } }]);
  });

  it("outlines the field the admin highlights, and clears it", () => {
    const { channel, outlined } = framed();
    channel.highlight({ entry: ids.article, path: "heading" });
    expect(outlined()).toEqual(["heading"]);
    channel.highlight({ entry: ids.article, path: "body" });
    expect(outlined()).toEqual(["body"]);
    channel.highlight({ entry: null });
    expect(outlined()).toEqual([]);
  });
});
