// @vitest-environment happy-dom
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, expect, it, vi } from "vitest";

// The script the .NET package embeds, as it is served: the build, not the source.
const script = readFileSync(join(import.meta.dirname, "../dist/overlay.js"), "utf8");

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

  // A page rendered before what its stream starts at missed a change: it reloads, once.
  const reload = vi.spyOn(window.location, "reload").mockImplementation(() => {});
  const behind = (cursor: string) => {
    element.dataset["session"] = JSON.stringify({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: null, cursor });
    document.body.append(element);
    const source = FakeEventSource.opened.at(-1)!;
    source.dispatchEvent(new MessageEvent("ready", { data: JSON.stringify({ position: 11, changed: !source.url.endsWith("since=11") }), lastEventId: "11" }));
  };
  behind("11");
  await new Promise((r) => setTimeout(r, 250));
  expect(reload).not.toHaveBeenCalled();
  element.remove();
  behind("10");
  await vi.waitFor(() => expect(reload).toHaveBeenCalledTimes(1));
  element.remove();
});
