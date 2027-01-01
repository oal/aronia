// When ["schema"] is replaced, the next warm and preload decide from the new content model, not the one shown before
// (13, Pages that load when opened).
import { act, cleanup, fireEvent, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { manifest } from "../testing/fixtures.js";
import { redirectTypeDef } from "../testing/statisticsFixtures.js";
import { redirectsHost } from "../testing/redirectFixtures.js";
import { fakeHost, renderAt, sizeWindow, type Json } from "./harness.js";

const redirects = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  const state = { imports: 0 };
  return { gate, state, release: () => release() };
});

vi.mock("../src/pages/content/Redirects.js", async () => {
  redirects.state.imports++;
  await redirects.gate;
  const { createElement } = await import("react");
  return { Redirects: () => createElement("h1", null, "Slow redirects") };
});

const schemaWith = (redirectsFlag: boolean): { [key: string]: Json } => ({
  hash: redirectsFlag ? "h-redirects" : "h-plain",
  applied: true,
  appliedHash: redirectsFlag ? "h-redirects" : "h-plain",
  manifest: {
    ...(manifest as { [key: string]: Json }),
    types: [...(manifest as { types: Json[] }).types, { ...(redirectTypeDef as { [key: string]: Json }), redirects: redirectsFlag }],
  },
});

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

async function flush(times = 10) {
  for (let i = 0; i < times; i++) {
    await act(async () => {
      await Promise.resolve();
    });
  }
}

describe("a replaced content model", () => {
  it("updates whether a type warms and preloads the redirects view", async () => {
    const { router, queries } = renderAt("/admin/content", fakeHost(redirectsHost()));
    const link = await screen.findByRole("link", { name: "Redirect" });

    // The model now says redirects are not of the redirects view: a pointer over the link does not warm its script.
    act(() => {
      queries.setQueryData(["schema"], schemaWith(false));
      fireEvent.pointerOver(link);
    });
    await flush();
    expect(redirects.state.imports).toBe(0);

    // A type without redirects opens as an ordinary list.
    act(() => {
      void router.navigate({ to: "/content/types/$type", params: { type: "article" }, search: {} });
    });
    await screen.findByRole("heading", { level: 1, name: "Article" });
    expect(redirects.state.imports).toBe(0);

    // The model now says the type has redirects: the next preload loads the view before opening it.
    act(() => {
      queries.setQueryData(["schema"], schemaWith(true));
      void router.navigate({ to: "/content/types/$type", params: { type: "redirect" }, search: {} });
    });
    await flush();
    expect(redirects.state.imports).toBe(1);
    redirects.release();
    expect(await screen.findByRole("heading", { level: 1, name: "Slow redirects" })).toBeTruthy();
  });
});
