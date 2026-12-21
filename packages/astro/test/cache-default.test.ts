import { describe, expect, it, vi } from "vitest";
import type { APIContext } from "astro";
import { createClient, createTagCache, signWebhook, type Entry } from "@aronia-cms/client";

// The page cache's default follows isDevelopment(): a dev server renders every request, so a changed template shows.
const state = vi.hoisted(() => ({ development: false }));
vi.mock("@aronia-cms/client", async (importOriginal) => ({ ...(await importOriginal<object>()), isDevelopment: () => state.development }));
const { aroniaMiddleware, resolvePage } = await import("../src/index.js");

type Page = Entry<"landingPage", { heading: string }>;
interface Schema {
  types: { landingPage: Page };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}

const sys = { site: "main", version: "1", status: "published" as const, title: "Home", url: "/", alternates: {}, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: "en" };
const cms: typeof fetch = async (input, init) => {
  const url = new URL(new Request(input, init).url);
  if (url.pathname === "/api/query/v1/sites/main") {
    return Response.json({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://www.example.com", origins: { en: "https://www.example.com" }, indexable: true, meta: { cacheTags: [] } });
  }
  return Response.json(
    { kind: "entry", entry: { id: "0195-home", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [], meta: { cacheTags: ["e:0195-home"] } },
    { headers: { "Cache-Tag": "e:0195-home" } },
  );
};
const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms });
const secret = "whsec_" + btoa("a-secret-of-thirty-two-bytes-ok!");

/** Renders `/` twice through the middleware and says what each render showed. */
async function twice(middleware: ReturnType<typeof aroniaMiddleware>): Promise<string[]> {
  const shown: string[] = [];
  for (const template of ["old template", "new template"]) {
    const context = { request: new Request("https://www.example.com/"), url: new URL("https://www.example.com/"), locals: {}, isPrerendered: false } as unknown as APIContext;
    const response = (await middleware(context, async () => {
      await resolvePage(context);
      return new Response(template, { headers: { "content-type": "text/html" } });
    })) as Response;
    shown.push(await response.text());
  }
  return shown;
}

describe("the page cache's default", () => {
  const options = { baseUrl: "https://cms.example.com", fetch: cms, revalidateSecret: secret };

  it("keeps pages outside development when a revalidate secret is configured", async () => {
    state.development = false;
    expect(await twice(aroniaMiddleware(client, options))).toEqual(["old template", "old template"]);
  });

  it("is none in development, so a changed template shows on the next request", async () => {
    state.development = true;
    expect(await twice(aroniaMiddleware(client, options))).toEqual(["old template", "new template"]);
  });

  it("is the cache passed in development too", async () => {
    state.development = true;
    expect(await twice(aroniaMiddleware(client, { ...options, cache: createTagCache() }))).toEqual(["old template", "old template"]);
  });

  const bare = { baseUrl: "https://cms.example.com", fetch: cms };

  it("says once at the first request that it is off without a revalidate secret, naming the env var and cache: null", async () => {
    state.development = false;
    const previous = process.env["ARONIA_REVALIDATE_SECRET"];
    delete process.env["ARONIA_REVALIDATE_SECRET"];
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      expect(await twice(aroniaMiddleware(client, bare))).toEqual(["old template", "new template"]);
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
      await twice(aroniaMiddleware(client, bare));
      state.development = false;
      await twice(aroniaMiddleware(client, { ...bare, cache: null }));
      await twice(aroniaMiddleware(client, { ...bare, revalidateSecret: secret }));
      expect(warn).not.toHaveBeenCalled();
    } finally {
      warn.mockRestore();
      if (previous !== undefined) process.env["ARONIA_REVALIDATE_SECRET"] = previous;
    }
  });

  it("says nothing for a prerendered page in a static build", async () => {
    state.development = false;
    const previous = process.env["ARONIA_REVALIDATE_SECRET"];
    delete process.env["ARONIA_REVALIDATE_SECRET"];
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      const middleware = aroniaMiddleware(client, bare);
      const context = { request: new Request("https://www.example.com/"), url: new URL("https://www.example.com/"), locals: {}, isPrerendered: true } as unknown as APIContext;
      const response = (await middleware(context, async () => new Response("static", { headers: { "content-type": "text/html" } }))) as Response;
      expect(await response.text()).toBe("static");
      expect(warn).not.toHaveBeenCalled();
      expect(await twice(middleware)).toEqual(["old template", "new template"]);
      expect(warn).toHaveBeenCalledTimes(1);
    } finally {
      warn.mockRestore();
      if (previous !== undefined) process.env["ARONIA_REVALIDATE_SECRET"] = previous;
    }
  });

  it("indexes and purges the configured tag header in the default cache", async () => {
    state.development = false;
    const middleware = aroniaMiddleware(client, { ...options, tagHeader: "Surrogate-Key" });
    const render = async (template: string): Promise<Response> => {
      const context = { request: new Request("https://www.example.com/"), url: new URL("https://www.example.com/"), locals: {}, isPrerendered: false } as unknown as APIContext;
      return (await middleware(context, async () => {
        await resolvePage(context);
        return new Response(template, { headers: { "content-type": "text/html" } });
      })) as Response;
    };
    const first = await render("old template");
    expect(first.headers.get("Surrogate-Key")).toBe("e:0195-home");
    expect(first.headers.get("Cache-Tag")).toBeNull();
    expect(await (await render("new template")).text()).toBe("old template");

    const body = JSON.stringify({ type: "aronia.revalidate", timestamp: "", data: { tags: ["e:0195-home"], event: { id: "e", type: "changeset.published", at: "" }, part: 1, parts: 1 } });
    const now = Math.floor(Date.now() / 1000);
    const request = new Request("https://www.example.com/__aronia/revalidate", {
      method: "POST",
      body,
      headers: { "webhook-id": "msg_1", "webhook-timestamp": String(now), "webhook-signature": await signWebhook(secret, "msg_1", now, body) },
    });
    const context = { request, url: new URL(request.url), locals: {}, isPrerendered: false } as unknown as APIContext;
    expect((await middleware(context, async () => new Response("no")))!.status).toBe(204);
    expect(await (await render("new template")).text()).toBe("new template");
  });
});
