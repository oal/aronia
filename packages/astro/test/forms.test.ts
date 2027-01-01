// ASTRO FORMS: the /__aronia/form endpoint in the middleware, the page drawn again after a plain
// post, the request's form scope, the sent cookie and page cache bypass, and the shared contract's
// cases (docs/spec/14-forms.md). The fixture site and its browser tests are test/forms-fixture.test.ts.
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { APIContext } from "astro";
import { createClient, createTagCache } from "@aronia-cms/client";
import {
  ENGLISH_MESSAGES,
  FORM_ENDPOINT,
  NORWEGIAN_MESSAGES,
  SENT_COOKIE,
  VISITOR_ADDRESS_HEADER,
  VISITOR_GROUPS_HEADER,
  messagesFor,
  summaryItemText,
} from "@aronia-cms/forms";
import { warnOnDuplicateForm, withFormRequestScope } from "@aronia-cms/forms/server";
import { aroniaMiddleware, aroniaOf, formStateOf, type AroniaMiddlewareOptions } from "../src/index.js";
import { FORM_ID } from "./forms-fixture/src/form.js";
import { FormsFakeCms, PREVIEW_TOKEN } from "./forms-cms.js";

const SITE = "https://www.example.com";

function clientFor(cms: FormsFakeCms) {
  return createClient({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch });
}

function contextFor(request: Request, clientAddress = "203.0.113.50"): APIContext {
  return { request, url: new URL(request.url), locals: {}, isPrerendered: false, clientAddress } as unknown as APIContext;
}

interface Seen {
  method: string;
  path: string;
  cookie: string | null;
  previewHeader: string | null;
  stateName: string | null;
  stateEmail: string | null;
  stateError: string | null;
  stateProto: string | null;
  stateNotice: boolean;
  stateSent: boolean;
}

interface Harness {
  cms: FormsFakeCms;
  middleware: ReturnType<typeof aroniaMiddleware>;
  seen: Seen[];
  options: AroniaMiddlewareOptions;
}

function make(options: Partial<AroniaMiddlewareOptions> = {}, cms = new FormsFakeCms()): Harness {
  const seen: Seen[] = [];
  const full: AroniaMiddlewareOptions = {
    baseUrl: "https://cms.example.com",
    fetch: cms.fetch,
    cache: null,
    statistics: false,
    forms: {},
    ...options,
  };
  const middleware = aroniaMiddleware(clientFor(cms) as never, full);
  return { cms, middleware, seen, options: full };
}

async function run(harn: Harness, request: Request, page?: (request: Request) => Response | Promise<Response>): Promise<Response> {
  const locals: Record<string, unknown> = {};
  const execute = async (current: Request): Promise<Response> => {
    const context = {
      request: current,
      url: new URL(current.url),
      locals,
      isPrerendered: false,
      clientAddress: "203.0.113.50",
      rewrite: (payload: unknown) => {
        const target = payload instanceof Request ? payload : new Request(new URL(String(payload), current.url));
        return execute(target);
      },
    } as unknown as APIContext;
    const next = async (payload?: unknown): Promise<Response> => {
      const target = payload instanceof Request
        ? payload
        : payload !== undefined
          ? new Request(new URL(String(payload), current.url))
          : current;
      const state = formStateOf(target, FORM_ID, 0);
      const seen: Seen = {
        method: target.method,
        path: new URL(target.url).pathname + new URL(target.url).search,
        cookie: target.headers.get("cookie"),
        previewHeader: target.headers.get("aronia-preview-slot"),
        stateName: state?.answers?.["name"]?.[0] ?? null,
        stateEmail: state?.answers?.["email"]?.[0] ?? null,
        stateError: state?.problems?.["email"] ?? null,
        stateProto: state?.problems?.["__proto__"] ?? null,
        stateNotice: state?.notice === true,
        stateSent: state?.sent === true,
      };
      harn.seen.push(seen);
      if (page !== undefined) return page(target);
      return new Response(
        `<html lang="en"><body><form data-aronia-form=""><input name="answers[name]" value="${seen.stateName ?? ""}">` +
          `<p class="aronia-form-error">${seen.stateError ?? ""}</p><p class="aronia-form-proto">${seen.stateProto ?? ""}</p>` +
          `<p class="aronia-form-notice">${seen.stateNotice ? "try again" : ""}</p><p class="aronia-form-sent">${seen.stateSent ? "sent" : ""}</p></form></body></html>`,
        { status: 200, headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Tag": "e:form" } },
      );
    };
    const response = await harn.middleware(context, next);
    if (!(response instanceof Response)) throw new Error("the middleware answered nothing");
    return response;
  };
  return execute(request);
}

function jsonPost(answers: Record<string, unknown> = { name: "Ada", email: "ada@example.com" }, extra: Record<string, unknown> = {}, headers: Record<string, string> = {}): Request {
  const body = JSON.stringify({
    id: "0195f0e0-0000-7000-8000-000000000002",
    form: FORM_ID,
    locale: "en",
    page: "/contact",
    instance: "0",
    answers,
    hidden: "",
    ...extra,
  });
  return new Request(`${SITE}${FORM_ENDPOINT}`, { method: "POST", headers: { "Content-Type": "application/json", ...headers }, body });
}

function plainPost(fields: Record<string, string | string[]> = {}, headers: Record<string, string> = {}): Request {
  const params = new URLSearchParams();
  params.append("form", FORM_ID);
  params.append("locale", "en");
  params.append("page", "/contact");
  params.append("instance", "0");
  const all: Record<string, string | string[]> = { "answers[name]": "Plain Ada", "answers[email]": "plain@example.com", ...fields };
  for (const [key, value] of Object.entries(all)) for (const item of Array.isArray(value) ? value : [value]) params.append(key, item);
  return new Request(`${SITE}${FORM_ENDPOINT}`, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded", ...headers },
    body: params.toString(),
  });
}

beforeEach(() => {
  process.env["ARONIA_FORMS_TOKEN"] = "ars_test_token";
});

afterEach(() => {
  vi.restoreAllMocks();
  delete process.env["ARONIA_FORMS_TOKEN"];
});

describe("POST /__aronia/form in the middleware", () => {
  it("mounts the endpoint with the environment's token and sends Astro's clientAddress, never a header", async () => {
    const harn = make();
    const request = jsonPost({ name: "Ada", email: "ada@example.com" }, {}, { "X-Forwarded-For": "198.51.100.1", Forwarded: "for=198.51.100.2" });
    const answer = await run(harn, request);
    expect(answer.status).toBe(200);
    expect(answer.headers.get("Cache-Control")).toBe("no-store");
    expect(answer.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(answer.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
    expect(await answer.json()).toEqual({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
    expect(harn.cms.submissions).toHaveLength(1);
    const sent = harn.cms.submissions[0]!;
    expect(sent.url).toBe("https://cms.example.com/api/authoring/v1/forms/submit");
    expect(sent.headers.get("Authorization")).toBe("Bearer ars_test_token");
    expect(sent.headers.get(VISITOR_ADDRESS_HEADER)).toBe("203.0.113.50");
    expect(sent.body).toMatchObject({ form: FORM_ID, site: "main", locale: "en", page: "/contact", answers: { name: "Ada", email: "ada@example.com" } });
  });

  it("sends the middleware's site option, and forms.site wins over it", async () => {
    const fromMiddleware = make({ site: "shop" });
    await run(fromMiddleware, jsonPost());
    expect(fromMiddleware.cms.submissions[0]!.body["site"]).toBe("shop");

    const fromForms = make({ site: "shop", forms: { site: "docs" } });
    await run(fromForms, jsonPost());
    expect(fromForms.cms.submissions[0]!.body["site"]).toBe("docs");
  });

  it("passes publicOrigins to the form endpoint and the preview entry behind a proxy", async () => {
    const origin = "https://public.example.com";
    const other = "https://other.example.org";
    const internal = "http://internal.example";
    const formAt = (url: string, sentBy = origin) =>
      new Request(url + FORM_ENDPOINT, {
        method: "POST",
        headers: { "Content-Type": "application/json", Origin: sentBy },
        body: JSON.stringify({
          id: "0195f0e0-0000-7000-8000-000000000002",
          form: FORM_ID,
          locale: "en",
          page: "/contact",
          instance: "0",
          answers: { name: "Ada", email: "ada@example.com" },
          hidden: "",
        }),
      });
    const previewAt = (url: string, sentBy = origin) =>
      new Request(url + "/__aronia/preview", {
        method: "POST",
        headers: { "Content-Type": "application/x-www-form-urlencoded", Origin: sentBy },
        body: new URLSearchParams({ token: PREVIEW_TOKEN, path: "/contact" }).toString(),
      });

    const without = make();
    expect((await run(without, formAt(internal))).status).toBe(403);
    expect((await run(without, previewAt(internal))).status).toBe(403);

    const withOrigins = make({ publicOrigins: [origin] });
    expect((await run(withOrigins, formAt(internal))).status).toBe(200);
    expect((await run(withOrigins, previewAt(internal))).status).toBe(303);
    expect((await run(withOrigins, formAt(internal, other))).status).toBe(403);
    expect((await run(withOrigins, previewAt(internal, other))).status).toBe(403);
  });

  it("answers 405, 403, 415, 400 and 413 with no-store, protective headers and nothing sent", async () => {
    const harn = make();
    const get = await run(harn, new Request(`${SITE}${FORM_ENDPOINT}`));
    expect([get.status, get.headers.get("Allow"), get.headers.get("Cache-Control")]).toEqual([405, "POST", "no-store"]);
    const cross = await run(harn, jsonPost({ name: "Ada" }, {}, { "Sec-Fetch-Site": "cross-site" }));
    expect([cross.status, await cross.json()]).toEqual([403, { status: "error" }]);
    const crossOrigin = await run(harn, jsonPost({ name: "Ada" }, {}, { Origin: "https://evil.example.net" }));
    expect(crossOrigin.status).toBe(403);
    const media = await run(harn, new Request(`${SITE}${FORM_ENDPOINT}`, { method: "POST", headers: { "Content-Type": "text/plain" }, body: "x" }));
    expect(media.status).toBe(415);
    const bad = await run(harn, new Request(`${SITE}${FORM_ENDPOINT}`, { method: "POST", headers: { "Content-Type": "application/json" }, body: "{" }));
    expect([bad.status, await bad.json()]).toEqual([400, { status: "error" }]);
    const largeBody = JSON.stringify({ form: FORM_ID, locale: "en", page: "/contact", answers: { name: "a".repeat(256 * 1024) } });
    const large = await run(harn, new Request(`${SITE}${FORM_ENDPOINT}`, { method: "POST", headers: { "Content-Type": "application/json" }, body: largeBody }));
    expect(large.status).toBe(413);
    expect(harn.cms.submissions).toHaveLength(0);
    for (const response of [get, cross, crossOrigin, media, bad, large]) {
      expect(response.headers.get("X-Content-Type-Options")).toBe("nosniff");
      expect(response.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
    }
  });

  it("sends the visitor groups from the middleware's visitor hook, and none of them in preview", async () => {
    const harn = make({ visitor: () => ({ groups: ["members", "staff"] }) });
    await run(harn, jsonPost());
    expect(harn.cms.submissions[0]!.headers.get(VISITOR_GROUPS_HEADER)).toBe("members,staff");
    const empty = make({ visitor: () => ({ groups: [] }) });
    await run(empty, jsonPost());
    expect(empty.cms.submissions[0]!.headers.get(VISITOR_GROUPS_HEADER)).toBe("signedIn");
    const preview = make({ visitor: () => ({ groups: ["members"] }) });
    await run(preview, jsonPost({ name: "Ada" }, {}, { Cookie: `aronia_preview=${PREVIEW_TOKEN}` }));
    expect(preview.cms.submissions[0]!.headers.get(VISITOR_GROUPS_HEADER)).toBeNull();
  });

  it("sends the preview token and the preview's site, and sends nothing when the preview can't be checked", async () => {
    const harn = make();
    const inPreview = await run(harn, jsonPost({ name: "Ada" }, {}, { Cookie: `aronia_preview=${PREVIEW_TOKEN}` }));
    expect(inPreview.status).toBe(200);
    expect(harn.cms.submissions).toHaveLength(1);
    expect(harn.cms.submissions[0]!.body["previewToken"]).toBe(PREVIEW_TOKEN);
    expect(harn.cms.submissions[0]!.body["site"]).toBe("main");

    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const failing = make();
    failing.cms.previewStatus = 503;
    const answer = await run(failing, jsonPost({ name: "Ada" }, {}, { Cookie: `aronia_preview=${PREVIEW_TOKEN}` }));
    expect(answer.status).toBe(503);
    expect(answer.headers.get("Cache-Control")).toBe("no-store");
    expect(failing.cms.submissions).toHaveLength(0);
    expect(warn).toHaveBeenCalled();
  });

  it("resolves the visitor hook and the preview check once for a plain post", async () => {
    let visitorCalls = 0;
    const harn = make({
      visitor: () => {
        visitorCalls++;
        if (visitorCalls > 1) throw new Error("the second visitor call must not happen");
        return { groups: ["members"] };
      },
    });
    const answer = await run(harn, plainPost({ "answers[email]": "bad" }));
    expect(answer.status).toBe(422);
    expect(await answer.text()).toContain("Plain Ada");
    expect(visitorCalls).toBe(1);
    expect(harn.cms.submissions).toHaveLength(1);
    expect(harn.cms.submissions[0]!.headers.get(VISITOR_GROUPS_HEADER)).toBe("members");

    const preview = make();
    const previewAnswer = await run(preview, plainPost({ "answers[email]": "bad" }, { Cookie: `aronia_preview=${PREVIEW_TOKEN}` }));
    expect(previewAnswer.status).toBe(422);
    expect(await previewAnswer.text()).toContain("Plain Ada");
    expect(preview.cms.requests.filter((line) => line === "GET /api/query/v1/preview")).toHaveLength(1);
  });

  it("warns once in development when two copies of a form on a page share an instance", () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const before = process.env["NODE_ENV"];
    try {
      process.env["NODE_ENV"] = "development";
      withFormRequestScope(null, () => {
        expect(warnOnDuplicateForm(FORM_ID, 0)).toBe(false);
        expect(warnOnDuplicateForm(FORM_ID, 0)).toBe(true);
        expect(warnOnDuplicateForm(FORM_ID, 0)).toBe(false);
        expect(warnOnDuplicateForm(FORM_ID, 1)).toBe(false);
        expect(warnOnDuplicateForm("0195f0e0-0000-7000-8000-000000000099", 0)).toBe(false);
      });
      expect(warn).toHaveBeenCalledTimes(1);
      expect(String(warn.mock.calls[0]![0])).toContain(FORM_ID);
      expect(String(warn.mock.calls[0]![0])).toContain('instance "0"');

      process.env["NODE_ENV"] = "production";
      withFormRequestScope(null, () => {
        warnOnDuplicateForm(FORM_ID, 0);
        warnOnDuplicateForm(FORM_ID, 0);
      });
      expect(warn).toHaveBeenCalledTimes(1);
    } finally {
      if (before === undefined) delete process.env["NODE_ENV"];
      else process.env["NODE_ENV"] = before;
    }
  });
});

describe("the page drawn again after a plain post", () => {
  it("draws the posted page with 422, the answers and errors, no cache tag and no-store", async () => {
    const harn = make();
    const answer = await run(harn, plainPost({ "answers[email]": "not an email" }));
    expect(answer.status).toBe(422);
    expect(answer.headers.get("Cache-Control")).toBe("no-store");
    expect(answer.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(answer.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
    expect(answer.headers.get("Cache-Tag")).toBeNull();
    expect(answer.headers.get("X-Aronia-Cache")).toBeNull();
    const html = await answer.text();
    expect(html).toContain("Plain Ada");
    expect(html).toContain("Enter a valid email address.");
    expect(harn.seen).toHaveLength(1);
    expect(harn.seen[0]).toMatchObject({ method: "GET", path: "/contact", stateName: "Plain Ada", stateEmail: "not an email", stateError: "Enter a valid email address." });
  });

  it("keeps Retry-After and draws the notice again for 429 and 503, keeping the answers", async () => {
    const tooMany = make();
    const answer429 = await run(tooMany, plainPost({ "answers[name]": "too-many" }));
    expect(answer429.status).toBe(429);
    expect(answer429.headers.get("Retry-After")).toBe("7");
    expect(answer429.headers.get("Cache-Control")).toBe("no-store");
    expect(await answer429.text()).toContain("try again");
    expect(tooMany.seen[0]!.stateName).toBe("too-many");

    const down = make();
    const answer503 = await run(down, plainPost({ "answers[name]": "server-error" }));
    expect(answer503.status).toBe(503);
    expect(answer503.headers.get("Cache-Control")).toBe("no-store");
    expect(answer503.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(answer503.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
    expect(await answer503.text()).toContain("try again");
    expect(down.seen[0]!.stateName).toBe("server-error");
  });

  it("removes the configured tag header from the page drawn again", async () => {
    const harn = make({ tagHeader: "Surrogate-Key" });
    const answer = await run(harn, plainPost({ "answers[email]": "bad" }));
    expect(answer.status).toBe(422);
    expect(answer.headers.get("Surrogate-Key")).toBeNull();
    expect(answer.headers.get("Cache-Tag")).toBeNull();
    expect(answer.headers.get("X-Aronia-Cache")).toBeNull();
  });

  it("draws two posts at the same time as their own pages, answers and errors", async () => {
    const cms = new FormsFakeCms();
    const delayedFetch: typeof fetch = async (input, init) => {
      const request = new Request(input, init);
      if (new URL(request.url).pathname === "/api/authoring/v1/forms/submit") {
        const body = (await request.clone().json()) as { answers?: Record<string, string> };
        if (body.answers?.["name"] === "UNIQUE-A") await new Promise((resolve) => setTimeout(resolve, 60));
      }
      return cms.fetch(request);
    };
    const seen: Record<string, string> = {};
    const middleware = aroniaMiddleware(clientFor(cms) as never, {
      baseUrl: "https://cms.example.com",
      fetch: delayedFetch,
      cache: null,
      statistics: false,
      forms: {},
    });
    const render = async (request: Request): Promise<Response> => {
      const locals: Record<string, unknown> = {};
      const execute = async (current: Request): Promise<Response> => {
        const context = {
          ...contextFor(current),
          locals,
          rewrite: (payload: unknown) => execute(payload instanceof Request ? payload : new Request(new URL(String(payload), current.url))),
        } as unknown as APIContext;
        const answer = await middleware(context, async (payload) => {
          const page = payload instanceof Request ? payload : current;
          const state = formStateOf(page, FORM_ID, 0);
          const name = state?.answers?.["name"]?.[0] ?? "";
          if (name.length > 0) seen[name] = page.method;
          return new Response(`page ${name} error ${state?.problems?.["email"] ?? ""}`, {
            headers: { "Content-Type": "text/html; charset=utf-8" },
          });
        });
        if (!(answer instanceof Response)) throw new Error("the middleware answered nothing");
        return answer;
      };
      return execute(request);
    };
    const [a, b] = await Promise.all([
      render(plainPost({ "answers[name]": "UNIQUE-A", "answers[email]": "bad-a" })),
      render(plainPost({ "answers[name]": "UNIQUE-B", "answers[email]": "bad-b" })),
    ]);
    expect(a.status).toBe(422);
    expect(b.status).toBe(422);
    expect(await a.text()).toContain("page UNIQUE-A error Enter a valid email address.");
    expect(await b.text()).toContain("page UNIQUE-B error Enter a valid email address.");
    expect(seen).toEqual({ "UNIQUE-A": "GET", "UNIQUE-B": "GET" });
  });

  it("draws a preview's plain post with the preview forwarded to the posted page", async () => {
    const harn = make();
    const answer = await run(harn, plainPost({ "answers[email]": "bad" }, { Cookie: `aronia_preview=${PREVIEW_TOKEN}` }));
    expect(answer.status).toBe(422);
    expect(harn.seen[0]!.cookie).toContain(`aronia_preview=${PREVIEW_TOKEN}`);
    expect(harn.seen[0]!.stateError).toBe("Enter a valid email address.");
  });

  it("keeps an answer key such as __proto__ as an ordinary key", async () => {
    const cms = new FormsFakeCms();
    cms.submitHandler = () => new Response('{"status":"problems","problems":{"__proto__":"Required."}}', { status: 422, headers: { "Content-Type": "application/json" } });
    const harn = make({}, cms);
    const answer = await run(harn, plainPost({ "answers[__proto__]": "proto", "answers[constructor]": "ctor" }));
    expect(answer.status).toBe(422);
    expect(await answer.text()).toContain("Required.");
    expect(harn.seen[0]!.stateProto).toBe("Required.");
  });
});

describe("answers, the sent cookie and redirects", () => {
  it("answers a plain send with 303, the sent cookie and a fresh query parameter; Secure behind a proxy that ends TLS", async () => {
    const harn = make();
    const plain = await run(harn, plainPost());
    expect(plain.status).toBe(303);
    expect(plain.headers.get("Cache-Control")).toBe("no-store");
    expect(plain.headers.get("Location")).toMatch(/^\/contact\?aronia_form=[0-9a-f]{32}$/);
    expect(plain.headers.get("Set-Cookie")).toBe(`${SENT_COOKIE}=${FORM_ID}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax; Secure`);
    const local = await run(harn, new Request(`http://www.example.com${FORM_ENDPOINT}`, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: "form=0195f0e0-0000-7000-8000-000000000001&locale=en&page=/contact&answers[name]=Ada",
    }));
    expect(local.headers.get("Set-Cookie")).toBe(`${SENT_COOKIE}=${FORM_ID}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax`);
    const secure = await run(harn, new Request(`http://www.example.com${FORM_ENDPOINT}`, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded", "X-Forwarded-Proto": "https" },
      body: "form=0195f0e0-0000-7000-8000-000000000001&locale=en&page=/contact&answers[name]=Ada",
    }));
    expect(secure.headers.get("Set-Cookie")).toMatch(/; Secure$/);
  });

  it("never follows a success page on another host, in JSON or with 303", async () => {
    const harn = make();
    const json = await run(harn, jsonPost({ name: "evil-page", email: "ada@example.com" }));
    expect(await json.json()).toEqual({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
    const plain = await run(harn, plainPost({ "answers[name]": "evil-page" }));
    expect(plain.status).toBe(303);
    expect(plain.headers.get("Location")).toMatch(/^\/contact\?aronia_form=/);
    expect(plain.headers.get("Set-Cookie")).toContain(SENT_COOKIE);
    const good = await run(harn, plainPost({ "answers[name]": "success-page" }));
    expect(good.status).toBe(303);
    expect(good.headers.get("Location")).toBe("/thanks");
    expect(good.headers.get("Set-Cookie")).toBeNull();
  });

  it("keeps a request with the sent cookie or query parameter out of the page cache and no-store, and shows the message only with both", async () => {
    const harn = make({ cache: createTagCache() });
    const get = (path: string, cookie?: string) => run(harn, new Request(SITE + path, cookie ? { headers: { Cookie: cookie } } : {}));
    const first = await get("/contact");
    expect(first.headers.get("X-Aronia-Cache")).toBe("miss");
    const second = await get("/contact");
    expect(second.headers.get("X-Aronia-Cache")).toBe("hit");
    const cookie = `${SENT_COOKIE}=${FORM_ID}:0`;
    const withParameter = await get("/contact?aronia_form=abc123");
    expect(withParameter.headers.get("X-Aronia-Cache")).toBeNull();
    expect(withParameter.headers.get("Cache-Control")).toBe("no-store");
    expect(withParameter.headers.get("Cache-Tag")).toBeNull();
    expect(await withParameter.text()).not.toContain('<p class="aronia-form-sent">sent</p>');
    const withCookie = await get("/contact", cookie);
    expect(withCookie.headers.get("X-Aronia-Cache")).toBeNull();
    expect(withCookie.headers.get("Cache-Control")).toBe("no-store");
    expect(withCookie.headers.get("Cache-Tag")).toBeNull();
    const sent = await get("/contact?aronia_form=abc123", cookie);
    expect(sent.headers.get("X-Aronia-Cache")).toBeNull();
    expect(sent.headers.get("Cache-Control")).toBe("no-store");
    expect(sent.headers.get("Cache-Tag")).toBeNull();
    expect(harn.seen.at(-1)!.stateSent).toBe(true);
    const cachedAgain = await get("/contact");
    expect(cachedAgain.headers.get("X-Aronia-Cache")).toBe("hit");

    withFormRequestScope(null, () => {
      const read = (url: string, c?: string) => formStateOf(new Request(SITE + url, c ? { headers: { Cookie: c } } : {}), FORM_ID, 0);
      expect(read("/contact?aronia_form=abc", cookie)).toEqual({ instance: "0", sent: true, answers: {}, problems: {}, notice: false });
      expect(read("/contact", cookie)).toBeNull();
      expect(read("/contact?aronia_form=abc")).toBeNull();
      expect(read("/contact?aronia_form=abc", `${SENT_COOKIE}=other:0`)).toBeNull();
      expect(read("/contact?aronia_form=abc", `${SENT_COOKIE}=${FORM_ID}:1`)).toBeNull();
    });
  });
});

describe("a page that rewrites, and what one request may keep for another", () => {
  type PageOf = (context: APIContext) => Response | Promise<Response>;

  /** Runs a request through the middleware as Astro does: a rewrite is another pass with the same locals. */
  function visit(middleware: ReturnType<typeof aroniaMiddleware>, pages: Record<string, PageOf>, request: Request, locals: object = {}): Promise<Response> {
    const cookies = new Map<string, string>();
    for (const part of (request.headers.get("cookie") ?? "").split("; ")) {
      const at = part.indexOf("=");
      if (at > 0) cookies.set(part.slice(0, at), part.slice(at + 1));
    }
    const execute = async (current: Request): Promise<Response> => {
      const context = {
        ...contextFor(current),
        locals,
        cookies,
        // Astro keeps the headers of the request and takes the address from the path alone.
        rewrite: (payload: string | Request) => execute(payload instanceof Request ? payload : new Request(new URL(payload, current.url), { headers: current.headers })),
      } as unknown as APIContext;
      const answer = await middleware(context, async () => pages[new URL(current.url).pathname]!(context));
      if (!(answer instanceof Response)) throw new Error("the middleware answered nothing");
      return answer;
    };
    return execute(request);
  }

  const html = (text: string): Response => new Response(text, { headers: { "Content-Type": "text/html", "Cache-Tag": "e:page" } });
  const byCookie: AroniaMiddlewareOptions["visitor"] = (context) => {
    const who = (context.cookies as unknown as Map<string, string>).get("who");
    return who === undefined ? null : { groups: [who] };
  };

  it("asks the visitor hook again for the page a sign-out or sign-in rewrites to", async () => {
    const asked: string[] = [];
    const { middleware } = make({
      cache: createTagCache(),
      visitor: async (context) => {
        const visitor = (await byCookie(context)) ?? null;
        asked.push(`${context.url.pathname} ${visitor?.groups.join() ?? "nobody"}`);
        return visitor;
      },
    });
    const pages: Record<string, PageOf> = {
      "/sign-out": (context) => {
        (context.cookies as unknown as Map<string, string>).delete("who");
        return context.rewrite("/home");
      },
      "/sign-in": (context) => {
        (context.cookies as unknown as Map<string, string>).set("who", "staff");
        return context.rewrite("/home");
      },
      "/home": () => html("home"),
    };
    await visit(middleware, pages, new Request(`${SITE}/sign-out`, { headers: { Cookie: "who=staff" } }));
    const signedIn = await visit(middleware, pages, new Request(`${SITE}/sign-in`));
    expect(asked).toEqual(["/sign-out staff", "/home nobody", "/sign-in nobody", "/home staff"]);
    expect(signedIn.headers.get("X-Aronia-Cache")).not.toBe("hit");
  });

  it("asks once for a posted page, and again when that page rewrites", async () => {
    const asked: string[] = [];
    const { middleware } = make({
      visitor: async (context) => {
        asked.push(context.url.pathname);
        return byCookie(context);
      },
    });
    const pages: Record<string, PageOf> = { "/contact": (context) => context.rewrite("/en/contact"), "/en/contact": () => html("contact") };
    const answer = await visit(middleware, pages, plainPost({ "answers[email]": "bad" }));
    expect([answer.status, await answer.text()]).toEqual([422, "contact"]);
    expect(asked).toEqual([FORM_ENDPOINT, "/en/contact"]);
  });

  it("keeps no visitor or preview for a later request, also when a server gives every request the same locals", async () => {
    const harn = make({ visitor: byCookie });
    const shared = {};
    const pages: Record<string, PageOf> = {
      "/home": (context) => {
        const aronia = aroniaOf(context.locals as never);
        aronia.tags.add(["e:home"]);
        return html(aronia.preview === null ? "public" : "preview");
      },
    };
    const member = await visit(harn.middleware, pages, new Request(`${SITE}/home`, { headers: { Cookie: "who=staff" } }), shared);
    expect(member.headers.get("Cache-Control")).toBe("private, max-age=0");
    const other = await visit(harn.middleware, pages, new Request(`${SITE}/home`), shared);
    expect(other.headers.get("Cache-Control")).toMatch(/^public/);

    const previews = {};
    const preview = await visit(harn.middleware, pages, new Request(`${SITE}/home`, { headers: { Cookie: `aronia_preview=${PREVIEW_TOKEN}` } }), previews);
    expect(await preview.text()).toBe("preview");
    const visitor = await visit(harn.middleware, pages, new Request(`${SITE}/home`), previews);
    expect(await visitor.text()).toBe("public");
  });

  it("shows the sent message on a page that rewrites, and keeps that page out of the cache", async () => {
    const { middleware } = make({ cache: createTagCache() });
    const pages: Record<string, PageOf> = {
      "/contact": (context) => context.rewrite("/en/contact"),
      // A rewrite with a request of its own, without the visitor's cookies.
      "/bare": (context) => context.rewrite(new Request(`${SITE}/en/contact`)),
      "/en/contact": (context) => html(formStateOf(context.request, FORM_ID)?.sent === true ? "sent" : "form"),
    };
    const cookie = `${SENT_COOKIE}=${FORM_ID}:0`;
    for (const path of ["/contact", "/bare"]) {
      const sent = await visit(middleware, pages, new Request(`${SITE}${path}?aronia_form=abc`, { headers: { Cookie: cookie } }));
      expect([path, await sent.text(), sent.headers.get("Cache-Control"), sent.headers.get("Cache-Tag")]).toEqual([path, "sent", "no-store", null]);
      const others = await visit(middleware, pages, new Request(`${SITE}${path}`));
      expect([path, await others.text()]).toEqual([path, "form"]);
    }
    const parameterOnly = await visit(middleware, pages, new Request(`${SITE}/contact?aronia_form=abc`));
    expect(await parameterOnly.text()).toBe("form");
  });
});

describe("the forms fixtures that apply", () => {
  const root = join(import.meta.dirname, "../../..", "tests/fixtures/forms");
  const fixture = <T>(name: string): T => JSON.parse(readFileSync(join(root, name), "utf8")) as T;

  interface OriginFixture {
    url: string;
    cases: { name: string; headers: Record<string, string>; sameOrigin: boolean }[];
  }

  it("refuses every cross-origin case in origin.json and takes the others", async () => {
    const origin = fixture<OriginFixture>("origin.json");
    for (const c of origin.cases) {
      // A header value outside Latin-1 can't arrive over HTTP; the shared rule's fixture test covers it directly.
      if (Object.values(c.headers).some((value) => [...value].some((char) => char.charCodeAt(0) > 255))) continue;
      const harn = make();
      const request = jsonPost({ name: "Ada", email: "ada@example.com" }, {}, c.headers);
      const answer = await run(harn, request);
      if (c.sameOrigin) expect(answer.status, c.name).not.toBe(403);
      else {
        expect(answer.status, c.name).toBe(403);
        expect(harn.cms.submissions, c.name).toHaveLength(0);
      }
    }
  });

  interface BodiesFixture {
    form: string;
    id: string;
    cases: { name: string; mode: "site" | "cms"; contentType: string; body: string; expectedStatus?: number; expected?: { answers: Record<string, string[]>; instance: string } }[];
  }

  it("forwards the site-mode bodies.json cases with their answers", async () => {
    const bodies = fixture<BodiesFixture>("bodies.json");
    for (const c of bodies.cases.filter((item) => item.mode === "site" && item.expected !== undefined)) {
      const harn = make();
      const answer = await run(harn, new Request(`${SITE}${FORM_ENDPOINT}`, {
        method: "POST",
        headers: { "Content-Type": c.contentType },
        body: c.body,
      }));
      expect(answer.status, c.name).toBe(c.contentType === "application/json" ? 200 : 303);
      expect(harn.cms.submissions, c.name).toHaveLength(1);
      for (const [key, values] of Object.entries(c.expected!.answers)) {
        const forwarded = (harn.cms.submissions[0]!.body["answers"] as Record<string, string | string[]>)[key];
        expect(forwarded, `${c.name}: ${key}`).toEqual(values.length === 1 ? values[0] : values);
      }
    }
  });

  interface AnswersFixture {
    responses: { name: string; kind: "json" | "html"; outcome: string; status: number; contentType?: string; cacheControl: string }[];
  }

  it("gives every answers.json response its status, no-store and protective headers", async () => {
    const answers = fixture<AnswersFixture>("answers.json");
    for (const expected of answers.responses) {
      const cms = new FormsFakeCms();
      let submitStatus = 200;
      let submitBody: unknown = { status: "sent", successMessage: "Thank you for your message.", successPage: null };
      let headers: Record<string, string> = expected.kind === "json"
        ? { "Content-Type": "application/json", Accept: "application/json" }
        : { "Content-Type": "application/x-www-form-urlencoded" };
      let body = expected.kind === "json"
        ? JSON.stringify({ id: "0195f0e0-0000-7000-8000-000000000002", form: FORM_ID, locale: "en", page: "/contact", instance: "0", answers: { name: "Ada", email: "ada@example.com" } })
        : new URLSearchParams({ form: FORM_ID, locale: "en", page: "/contact", instance: "0", "answers[name]": "Ada" }).toString();
      switch (expected.outcome) {
        case "sent-message":
          break;
        case "sent-page":
          submitBody = { status: "sent", successMessage: "Thank you for your message.", successPage: "/thanks" };
          break;
        case "problems":
          submitStatus = 422;
          submitBody = { status: "problems", problems: { email: "Enter a valid email address." } };
          break;
        case "too-many":
          submitStatus = 429;
          submitBody = {};
          break;
        case "cms-unavailable":
          submitStatus = 503;
          submitBody = {};
          break;
        case "unavailable":
          submitStatus = 404;
          submitBody = { status: "unavailable" };
          break;
        case "cross-origin":
          headers = { ...headers, Origin: "https://evil.example.net", "Sec-Fetch-Site": "cross-site" };
          break;
        case "malformed":
          body = expected.kind === "json" ? "{" : "form=not-a-uuid";
          break;
        case "too-large":
          body = expected.kind === "json"
            ? JSON.stringify({ form: FORM_ID, locale: "en", page: "/contact", answers: { name: "a".repeat(256 * 1024) } })
            : `form=${FORM_ID}&locale=en&page=/contact&answers[name]=${"a".repeat(256 * 1024)}`;
          break;
        case "unsupported-media-type":
          headers = { ...headers, "Content-Type": "text/plain" };
          body = "x";
          break;
        default:
          throw new Error(`no scenario for ${expected.name}`);
      }
      cms.submitHandler = () => new Response(JSON.stringify(submitBody), { status: submitStatus, headers: { "Content-Type": "application/json" } });
      const harn = make({}, cms);
      const answer = await run(harn, new Request(`${SITE}${FORM_ENDPOINT}`, { method: "POST", headers, body }));
      expect(answer.status, expected.name).toBe(expected.status);
      expect(answer.headers.get("Cache-Control"), expected.name).toBe(expected.cacheControl);
      expect(answer.headers.get("X-Content-Type-Options"), expected.name).toBe("nosniff");
      expect(answer.headers.get("Referrer-Policy"), expected.name).toBe("strict-origin-when-cross-origin");
      if (expected.contentType !== undefined) expect(answer.headers.get("Content-Type"), expected.name).toBe(expected.contentType);
    }
  });

  it("runs the messages.json and summary.json cases", () => {
    const messages = fixture<{ en: Record<string, string>; nb: Record<string, string> }>("messages.json");
    expect(ENGLISH_MESSAGES).toMatchObject(messages.en);
    expect(NORWEGIAN_MESSAGES).toMatchObject(messages.nb);
    expect(messagesFor("nb-NO")).toEqual(NORWEGIAN_MESSAGES);
    const summary = fixture<{ cases: { label: string; message: string; text: string }[] }>("summary.json");
    for (const c of summary.cases) expect(summaryItemText(c.label, c.message)).toBe(c.text);
  });
});
