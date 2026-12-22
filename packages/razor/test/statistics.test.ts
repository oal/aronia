// @vitest-environment happy-dom
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, expect, it, vi } from "vitest";

// The script the .NET package embeds, as it is served: the build, not the source.
const script = readFileSync(join(import.meta.dirname, "../dist/statistics.js"), "utf8");

afterEach(() => vi.unstubAllGlobals());

it("is one file without imports, which defines the elements and counts through the site's own origin", async () => {
  expect(script).not.toMatch(/\bimport\b/);
  const posted: { url: string; event: unknown }[] = [];
  vi.stubGlobal("fetch", async (url: string, init: RequestInit) => {
    posted.push({ url, event: JSON.parse(init.body as string) });
    return new Response(null, { status: 204 });
  });
  const entry = "0195f0e0-0000-7000-8000-000000000001";
  document.body.innerHTML = `<aronia-statistics entry="${entry}" locale="en"></aronia-statistics><aronia-search term="leave" locale="en" results="1"><p data-aronia-entry="${entry}"><a href="#x">Leave</a></p></aronia-search>`;
  await import(/* @vite-ignore */ `data:text/javascript;base64,${Buffer.from(script).toString("base64")}`);
  // They count a task after they are connected.
  await new Promise((resolve) => setTimeout(resolve));
  document.querySelector("a")!.click();
  expect(posted.map((p) => p.url)).toEqual(Array(3).fill("/__aronia/collect"));
  expect(posted.map((p) => p.event)).toEqual([
    expect.objectContaining({ type: "view", entry, locale: "en" }),
    { type: "search", term: "leave", locale: "en", results: 1, click: null },
    { type: "searchClick", term: "leave", locale: "en", entry },
  ]);
});
