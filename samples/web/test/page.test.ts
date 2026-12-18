import { AroniaError } from "@aronia-cms/client";
import { beforeEach, describe, expect, it, vi } from "vitest";

// The catch-all route's server function, outside Start: `createServerFn` hands back its handler, and the response status
// it sets is recorded. The page is loaded through the sample's real client (`src/server/cms.ts`), its `fetch` failing
// the way it does when nothing listens on ARONIA_URL.
const status = vi.hoisted(() => ({ set: vi.fn<(code: number) => void>() }));
// The client takes the global fetch when it is made, so a fetch that asks the test what to answer goes in first.
const host = vi.hoisted(() => {
  const state = { answer: (): Promise<Response> => Promise.reject(new TypeError("fetch failed")) };
  globalThis.fetch = () => state.answer();
  return state;
});

vi.mock("@tanstack/react-start", () => ({
  createServerFn: () => {
    const builder = {
      validator: () => builder,
      handler: <T>(handler: (input: { data: string }) => Promise<T>) => handler,
    };
    return builder;
  },
}));
vi.mock("@tanstack/react-start/server", () => ({ setResponseStatus: (code: number) => status.set(code) }));
vi.mock("@aronia-cms/tanstack-start/server", () => ({
  pathInput: (path: unknown) => path,
  // The real loader reads the request through Start and binds the client to the request's site; here it resolves the
  // path through the same client, bound to the main site.
  loadPage: (cms: { forSite: (site: string) => { resolve: (path: string) => Promise<unknown> } }, path: string) => cms.forSite("main").resolve(path),
}));

import { resolvePage as serverFunction } from "../src/server/page";

const resolvePage = serverFunction as unknown as (input: { data: string }) => Promise<unknown>;

const problem = (status: number, code: string) =>
  new Response(JSON.stringify({ title: code, status, code, reason: null, detail: null, hint: null, fix: null, errors: [] }), {
    status,
    headers: { "content-type": "application/problem+json" },
  });

describe("the page's server function", () => {
  beforeEach(() => status.set.mockClear());

  it("answers 503 when the CMS can't be reached", async () => {
    host.answer = () => Promise.reject(new TypeError("fetch failed"));
    const error = await resolvePage({ data: "/journal" }).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(AroniaError);
    expect((error as AroniaError).code).toBe("unavailable");
    expect(status.set).toHaveBeenCalledWith(503);
  });

  it("answers 503 when the CMS is rate limiting", async () => {
    host.answer = () => Promise.resolve(problem(429, "rate_limited"));
    await expect(resolvePage({ data: "/journal" })).rejects.toBeInstanceOf(AroniaError);
    expect(status.set).toHaveBeenCalledWith(503);
  });

  it("leaves other failures alone", async () => {
    host.answer = () => Promise.resolve(problem(404, "not_found"));
    await expect(resolvePage({ data: "/nowhere" })).rejects.toBeInstanceOf(AroniaError);
    expect(status.set).not.toHaveBeenCalled();
  });
});
