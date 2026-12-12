// @vitest-environment happy-dom
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, expect, it, vi } from "vitest";

// The script the .NET package embeds, as it is served: the committed bundle, not the source.
const script = readFileSync(join(import.meta.dirname, "../../../src/Aronia.Razor/bundle/overlay.js"), "utf8");

class FakeEventSource extends EventTarget {
  static opened: FakeEventSource[] = [];
  closed = false;
  constructor(readonly url: string) {
    super();
    FakeEventSource.opened.push(this);
  }
  close() {
    this.closed = true;
  }
}

afterEach(() => vi.unstubAllGlobals());

it("mounts the badge and the stream for the element the page renders, and takes them down with it", async () => {
  vi.stubGlobal("EventSource", FakeEventSource);
  const element = document.createElement("aronia-preview");
  element.dataset["session"] = JSON.stringify({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: null });
  document.body.append(element);
  await import(/* @vite-ignore */ `data:text/javascript;base64,${Buffer.from(script).toString("base64")}`);

  expect(FakeEventSource.opened.map((s) => s.url)).toEqual([expect.stringContaining("/__aronia/preview/stream")]);
  const added = document.body.querySelectorAll("*").length;
  expect(added).toBeGreaterThan(1);

  element.remove();
  expect(FakeEventSource.opened[0]!.closed).toBe(true);
});
