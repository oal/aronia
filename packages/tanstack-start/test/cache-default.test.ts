import { describe, expect, it, vi } from "vitest";
import { createTagCache } from "@aronia-cms/client";

// The page cache's default follows isDevelopment(): a dev server renders every request, so a changed template shows.
const state = vi.hoisted(() => ({ development: false }));
vi.mock("@aronia-cms/client", async (importOriginal) => ({ ...(await importOriginal<object>()), isDevelopment: () => state.development }));
vi.mock("@tanstack/react-start/server", () => ({
  getRequestHeader: () => undefined,
  getRequestUrl: () => new URL("https://www.example.com/"),
  getResponseHeader: () => undefined,
  setResponseHeader: () => undefined,
  setResponseStatus: () => undefined,
}));
const { aroniaHandler } = await import("../src/server.js");

const secret = "whsec_" + btoa("a-secret-of-thirty-two-bytes-ok!");

/** Renders `/` twice through the handler and says what each render showed. */
async function twice(handler: ReturnType<typeof aroniaHandler>): Promise<string[]> {
  const shown: string[] = [];
  for (const template of ["old template", "new template"]) {
    const app = async () => new Response(template, { headers: { "Cache-Tag": "e:0195-home,r:main:en" } });
    shown.push(await (await handler(new Request("https://www.example.com/"), app)).text());
  }
  return shown;
}

describe("the page cache's default", () => {
  const options = { baseUrl: "https://cms.example.com", revalidateSecret: secret };

  it("keeps pages outside development when a revalidate secret is configured", async () => {
    state.development = false;
    expect(await twice(aroniaHandler(options))).toEqual(["old template", "old template"]);
  });

  it("is none in development, so a changed template shows on the next request", async () => {
    state.development = true;
    expect(await twice(aroniaHandler(options))).toEqual(["old template", "new template"]);
  });

  it("is the cache passed in development too", async () => {
    state.development = true;
    expect(await twice(aroniaHandler({ ...options, cache: createTagCache() }))).toEqual(["old template", "old template"]);
  });
});
