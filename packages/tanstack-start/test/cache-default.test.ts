import { describe, expect, it, vi } from "vitest";
import { createTagCache, signWebhook } from "@aronia-cms/client";

// The page cache's default follows isDevelopment(): a dev server renders every request, so a changed template shows.
const state = vi.hoisted(() => ({ development: false }));
vi.mock("@aronia-cms/client", async (importOriginal) => ({ ...(await importOriginal<object>()), isDevelopment: () => state.development }));
vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => new Request("https://www.example.com/"),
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

  const bare = { baseUrl: "https://cms.example.com" };

  it("says once at the first request that it is off without a revalidate secret, naming the env var and cache: null", async () => {
    state.development = false;
    const previous = process.env["ARONIA_REVALIDATE_SECRET"];
    delete process.env["ARONIA_REVALIDATE_SECRET"];
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      expect(await twice(aroniaHandler(bare))).toEqual(["old template", "new template"]);
      expect(warn).toHaveBeenCalledTimes(1);
      const line = String(warn.mock.calls[0]![0]);
      expect(line).toContain("ARONIA_REVALIDATE_SECRET");
      expect(line).toContain("cache: null");
      expect(line).not.toContain(secret);
    } finally {
      warn.mockRestore();
      if (previous !== undefined) process.env["ARONIA_REVALIDATE_SECRET"] = previous;
    }
  });

  it("says nothing in development, with cache: null, or when a revalidate secret is configured", async () => {
    const previous = process.env["ARONIA_REVALIDATE_SECRET"];
    delete process.env["ARONIA_REVALIDATE_SECRET"];
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      state.development = true;
      await twice(aroniaHandler(bare));
      state.development = false;
      await twice(aroniaHandler({ ...bare, cache: null }));
      await twice(aroniaHandler({ ...bare, revalidateSecret: secret }));
      expect(warn).not.toHaveBeenCalled();
    } finally {
      warn.mockRestore();
      if (previous !== undefined) process.env["ARONIA_REVALIDATE_SECRET"] = previous;
    }
  });

  it("indexes and purges the configured tag header in the default cache", async () => {
    state.development = false;
    const handler = aroniaHandler({ ...options, tagHeader: "Surrogate-Key" });
    let version = 1;
    const app = async () => new Response(`v${version}`, { headers: { "Surrogate-Key": "e:0195-home,r:main:en" } });
    const first = await handler(new Request("https://www.example.com/"), app);
    expect(first.headers.get("Surrogate-Key")).toBe("e:0195-home,r:main:en");
    expect(first.headers.get("Cache-Tag")).toBeNull();
    version = 2;
    expect(await (await handler(new Request("https://www.example.com/"), app)).text()).toBe("v1");

    const body = JSON.stringify({ type: "aronia.revalidate", timestamp: "", data: { tags: ["e:0195-home"], event: { id: "e", type: "changeset.published", at: "" }, part: 1, parts: 1 } });
    const now = Math.floor(Date.now() / 1000);
    const signed = await handler(
      new Request("https://www.example.com/__aronia/revalidate", {
        method: "POST",
        body,
        headers: { "webhook-id": "msg_1", "webhook-timestamp": String(now), "webhook-signature": await signWebhook(secret, "msg_1", now, body) },
      }),
      app,
    );
    expect(signed.status).toBe(204);
    expect(await (await handler(new Request("https://www.example.com/"), app)).text()).toBe("v2");
  });
});
