// @vitest-environment happy-dom
import { afterEach, expect, it, vi } from "vitest";
import { definePreviewElement } from "../src/preview-element.js";

class FakeEventSource extends EventTarget {
  static opened: FakeEventSource[] = [];
  constructor(readonly url: string) {
    super();
    FakeEventSource.opened.push(this);
  }
  close() {}
}

afterEach(() => vi.unstubAllGlobals());

it("reloads once when a draft was saved after the page was rendered and before its stream opened", async () => {
  vi.stubGlobal("EventSource", FakeEventSource);
  const reload = vi.spyOn(window.location, "reload").mockImplementation(() => {});
  definePreviewElement();
  const open = (position: number) => {
    const element = document.createElement("aronia-preview");
    element.dataset["session"] = JSON.stringify({ kind: "preview", site: "main", changesets: [], shared: true, position, expiresAt: null, adminOrigin: null });
    document.body.append(element);
    FakeEventSource.opened.at(-1)!.dispatchEvent(new MessageEvent("ready", { data: JSON.stringify({ position: 11 }) }));
    return element;
  };
  const current = open(11);
  await new Promise((r) => setTimeout(r, 250));
  expect(reload).not.toHaveBeenCalled();
  current.remove();
  open(10).id = "behind";
  await vi.waitFor(() => expect(reload).toHaveBeenCalledTimes(1));
  document.querySelector("#behind")!.remove();
});
