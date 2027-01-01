// The /__aronia/form endpoint, framework-free: the statuses and headers of the contract, the same-origin check, the
// visitor's address and groups from the site, the 10 second wait, preview, the sent cookie and the page drawn again
// after a plain post.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  createFormEndpoint,
  FORM_ENDPOINT,
  MAX_CMS_TIMEOUT_MS,
  SENT_COOKIE,
  VISITOR_ADDRESS_HEADER,
  VISITOR_GROUPS_HEADER,
  type FormEndpointOptions,
  type FormPost,
} from "../src/index.js";

const FORM = "0195f0e0-0000-7000-8000-000000000001";
const SITE = "https://www.example.com";

interface FixtureResponse {
  name: string;
  kind: "json" | "html";
  outcome: string;
  status: number;
  contentType?: string;
  cacheControl: string;
  body?: unknown;
}
const answersFixture = JSON.parse(readFileSync(join(import.meta.dirname, "../../../tests/fixtures/forms/answers.json"), "utf8")) as {
  responses: FixtureResponse[];
};

interface Call {
  url: string;
  headers: Headers;
  body: Record<string, unknown>;
}

function jsonBody(answers: Record<string, unknown> = { name: "Ada", email: "ada@example.com" }, extra: Record<string, unknown> = {}): string {
  return JSON.stringify({ id: "0195f0e0-0000-7000-8000-000000000002", form: FORM, locale: "en", page: "/contact", instance: "0", answers, ...extra });
}

function plainBody(fields: Record<string, string | string[]> = {}): string {
  const params = new URLSearchParams();
  params.append("form", FORM);
  params.append("locale", "en");
  params.append("page", "/contact");
  params.append("instance", "0");
  const all: Record<string, string | string[]> = { "answers[name]": "Plain Ada", "answers[email]": "plain@example.com", ...fields };
  for (const [key, value] of Object.entries(all)) for (const item of Array.isArray(value) ? value : [value]) params.append(key, item);
  return params.toString();
}

function post(path: string, body: string, contentType = "application/json", headers: Record<string, string> = {}): Request {
  return new Request(`${path.startsWith("http") ? path : SITE + path}`, { method: "POST", headers: { "Content-Type": contentType, ...headers }, body });
}

function setup(answer: (call: Call) => Response | Promise<Response>, options: Partial<FormEndpointOptions> = {}) {
  const calls: Call[] = [];
  const fetchImpl: typeof fetch = async (input, init) => {
    const request = new Request(input, init);
    const body = request.body === null ? "" : await request.text();
    const call = { url: request.url, headers: request.headers, body: body.length === 0 ? {} : (JSON.parse(body) as Record<string, unknown>) };
    calls.push(call);
    return answer(call);
  };
  const rendered: { request: Request; post: FormPost }[] = [];
  const endpoint = createFormEndpoint({
    cmsUrl: "https://cms.example.com",
    fetch: fetchImpl,
    token: "ars_test_token",
    visitorAddress: () => "203.0.113.50",
    renderPage: async (request, post) => {
      rendered.push({ request, post });
      return new Response(`<html lang="${post.locale}"><body><form data-aronia-form=""></form></body></html>`, {
        status: 200,
        headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Tag": "e:1", "X-Aronia-Cache": "miss" },
      });
    },
    ...options,
  });
  return { endpoint, calls, rendered };
}

const sentAnswer = () => Response.json({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
const problemsAnswer = () => Response.json({ status: "problems", problems: { email: "Enter a valid email address." } }, { status: 422 });

afterEach(() => {
  vi.restoreAllMocks();
});

describe("/__aronia/form basics", () => {
  it("answers 405 with Allow: POST for anything but a post, and null for other paths", async () => {
    const { endpoint } = setup(sentAnswer);
    for (const method of ["GET", "HEAD", "PUT"]) {
      const response = await endpoint(new Request(`${SITE}${FORM_ENDPOINT}`, { method }));
      expect(response?.status).toBe(405);
      expect(response?.headers.get("Allow")).toBe("POST");
      expect(response?.headers.get("Cache-Control")).toBe("no-store");
    }
    expect(await endpoint(new Request(`${SITE}/contact`))).toBeNull();
  });

  it("needs a visitorAddress function with no default", () => {
    expect(() => createFormEndpoint({ cmsUrl: "https://cms.example.com", token: "x", visitorAddress: undefined as unknown as FormEndpointOptions["visitorAddress"] })).toThrow(TypeError);
  });

  it("sends every answer with no-store and the protective headers, never Referrer-Policy: no-referrer", async () => {
    const { endpoint } = setup(problemsAnswer);
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody({ email: "bad" })));
    expect(response?.status).toBe(422);
    expect(response?.headers.get("Cache-Control")).toBe("no-store");
    expect(response?.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(response?.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
    expect(response?.headers.get("Content-Type")).toBe("application/json; charset=utf-8");
  });

  it("refuses another origin with 403 before reading the body or asking for the address", async () => {
    let asked = 0;
    const { endpoint, calls } = setup(sentAnswer, { visitorAddress: () => (asked++, "203.0.113.50") });
    const cross = await endpoint(post(FORM_ENDPOINT, jsonBody(), "application/json", { "Sec-Fetch-Site": "cross-site", Origin: SITE }));
    expect(cross?.status).toBe(403);
    const noFetchMetadata = await endpoint(post(FORM_ENDPOINT, jsonBody(), "application/json", { Origin: "https://evil.example.net" }));
    expect(noFetchMetadata?.status).toBe(403);
    expect(await cross?.json()).toEqual({ status: "error" });
    expect(cross?.headers.get("Cache-Control")).toBe("no-store");
    expect(asked).toBe(0);
    expect(calls).toHaveLength(0);
    const plain = await endpoint(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded", { Origin: "https://evil.example.net" }));
    expect(plain?.status).toBe(403);
    expect(await plain?.text()).toBe("");
    // An untrusted X-Forwarded-Host never makes another origin the site's own.
    const spoofed = await endpoint(post(FORM_ENDPOINT, jsonBody(), "application/json", { Origin: "https://evil.example.net", "X-Forwarded-Host": "evil.example.net" }));
    expect(spoofed?.status).toBe(403);
    const forwarded = await endpoint(post(FORM_ENDPOINT, jsonBody(), "application/json", { Origin: "https://public.example.com", "X-Forwarded-Host": "public.example.com, internal.example.com" }));
    expect(forwarded?.status).toBe(403);
    // The scheme is part of the origin too.
    const scheme = await endpoint(post(FORM_ENDPOINT, jsonBody(), "application/json", { Origin: "http://www.example.com" }));
    expect(scheme?.status).toBe(403);
  });

  it("takes a configured public origin behind a proxy, but still not an untrusted forwarded host", async () => {
    const { endpoint } = setup(sentAnswer, { publicOrigins: ["https://public.example.com"] });
    const trusted = await endpoint(post(FORM_ENDPOINT, jsonBody(), "application/json", { Origin: "https://public.example.com" }));
    expect(trusted?.status).toBe(200);
    const wrongScheme = await endpoint(post(FORM_ENDPOINT, jsonBody(), "application/json", { Origin: "http://public.example.com" }));
    expect(wrongScheme?.status).toBe(403);
    const spoofed = await endpoint(post(FORM_ENDPOINT, jsonBody(), "application/json", { Origin: "https://evil.example.net", "X-Forwarded-Host": "evil.example.net" }));
    expect(spoofed?.status).toBe(403);
  });

  it("answers 415 for a media type neither accepts, 400 for a malformed body, and 413 over 256 KiB", async () => {
    const { endpoint } = setup(sentAnswer);
    const text = await endpoint(post(FORM_ENDPOINT, "x", "text/plain"));
    expect(text?.status).toBe(415);
    expect(await text?.text()).toBe("");
    const jsonFetch = await endpoint(post(FORM_ENDPOINT, "x", "text/plain", { Accept: "application/json" }));
    expect(jsonFetch?.status).toBe(415);
    expect(await jsonFetch?.json()).toEqual({ status: "error" });

    const malformed = await endpoint(post(FORM_ENDPOINT, "{", "application/json"));
    expect((malformed?.status ?? 0)).toBe(400);
    expect(await malformed?.json()).toEqual({ status: "error" });
    const plainMalformed = await endpoint(post(FORM_ENDPOINT, "form=not-a-uuid", "application/x-www-form-urlencoded"));
    expect(plainMalformed?.status).toBe(400);
    expect(await plainMalformed?.text()).toBe("");

    const tooLarge = jsonBody({ name: "a".repeat(256 * 1024) });
    const large = await endpoint(post(FORM_ENDPOINT, tooLarge));
    expect(large?.status).toBe(413);
    expect(await large?.json()).toEqual({ status: "error" });
    const plainLarge = await endpoint(post(FORM_ENDPOINT, `form=${FORM}&locale=en&page=/contact&answers[name]=${"a".repeat(256 * 1024)}`, "application/x-www-form-urlencoded"));
    expect(plainLarge?.status).toBe(413);
  });

  it("refuses a page that isn't a same-site path", async () => {
    const { endpoint } = setup(sentAnswer);
    for (const page of ["https://evil.example.net/", "//evil.example.net/x", "/ok/../away"]) {
      const response = await endpoint(post(FORM_ENDPOINT, jsonBody({ name: "Ada" }, { page })));
      expect(response?.status).toBe(400);
      expect(await response?.json()).toEqual({ status: "error" });
    }
  });
});

describe("sending to the CMS", () => {
  it("sends to the CMS's submit endpoint with the token, site, visitor address and generated id for a plain post", async () => {
    const { endpoint, calls } = setup(sentAnswer);
    const response = await endpoint(post(FORM_ENDPOINT, plainBody({ "answers[topics]": ["a", "b"], "answers[note]": "" }), "application/x-www-form-urlencoded", { "X-Forwarded-For": "198.51.100.1" }));
    expect(response?.status).toBe(303);
    expect(calls).toHaveLength(1);
    const call = calls[0]!;
    expect(call.url).toBe("https://cms.example.com/api/authoring/v1/forms/submit");
    expect(call.headers.get("Authorization")).toBe("Bearer ars_test_token");
    expect(call.headers.get("Content-Type")).toBe("application/json");
    expect(call.headers.get(VISITOR_ADDRESS_HEADER)).toBe("203.0.113.50");
    expect(call.headers.get(VISITOR_GROUPS_HEADER)).toBeNull();
    expect(call.body).toEqual({
      id: expect.stringMatching(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/),
      form: FORM,
      site: "main",
      locale: "en",
      page: "/contact",
      answers: { name: "Plain Ada", email: "plain@example.com", topics: ["a", "b"], note: "" },
    });
  });

  it("uses the accepted CMS URL as given, the site option or function, and the visitor groups", async () => {
    const { endpoint, calls } = setup(sentAnswer, {
      cmsUrl: "https://cms.example.com/custom/submit",
      site: () => "shop",
      visitorGroups: () => ["members", "staff"],
    });
    await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(calls[0]!.url).toBe("https://cms.example.com/custom/submit");
    expect(calls[0]!.body["site"]).toBe("shop");
    expect(calls[0]!.headers.get(VISITOR_GROUPS_HEADER)).toBe("members,staff");
    const calls2: string[] = [];
    const second = createFormEndpoint({
      cmsUrl: "https://cms.example.com",
      fetch: async (input, init) => {
        calls2.push(new Request(input, init).headers.get(VISITOR_GROUPS_HEADER) ?? "none");
        return sentAnswer();
      },
      token: "t",
      visitorAddress: () => null,
      visitorGroups: () => [],
    });
    await second(post(FORM_ENDPOINT, jsonBody()));
    expect(calls2).toEqual(["signedIn"]);
  });

  it("answers JSON 200 with the message or the page", async () => {
    const { endpoint } = setup(() => Response.json({ status: "sent", successMessage: "Thanks!", successPage: "/thanks" }));
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(response?.status).toBe(200);
    expect(response?.headers.get("Cache-Control")).toBe("no-store");
    expect(await response?.json()).toEqual({ status: "sent", successMessage: "Thanks!", successPage: "/thanks" });
  });

  it("answers JSON 422 with the problems, sorted by key", async () => {
    const { endpoint } = setup(() => Response.json({ status: "problems", problems: { name: "Required.", email: "Email." } }, { status: 422 }));
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(response?.status).toBe(422);
    expect(await response?.text()).toBe('{"status":"problems","problems":{"email":"Email.","name":"Required."}}');
  });

  it("sends a JSON answer's successPage only when it is a same-site path", async () => {
    const { endpoint } = setup(() => Response.json({ status: "sent", successMessage: "Thanks!", successPage: "https://evil.example.net/thanks" }));
    const json = await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(json?.status).toBe(200);
    expect(await json?.json()).toEqual({ status: "sent", successMessage: "Thanks!", successPage: null });
    const { endpoint: plain } = setup(() => Response.json({ status: "sent", successMessage: "Thanks!", successPage: "https://evil.example.net/thanks" }));
    const page = await plain(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(page?.status).toBe(303);
    expect(page?.headers.get("Location")).toMatch(/^\/contact\?aronia_form=/);
    expect(page?.headers.get("Set-Cookie")).toContain(SENT_COOKIE);
  });

  it("answers 429, 503, 401, 403 and 404 as the contract says for JSON", async () => {
    const cases: [number, Response, number, unknown][] = [
      [429, Response.json({}, { status: 429, headers: { "Retry-After": "30" } }), 429, { status: "retry", message: "Something went wrong. Your answers are still here. Please try again." }],
      [503, Response.json({}, { status: 503 }), 503, { status: "retry", message: "Something went wrong. Your answers are still here. Please try again." }],
      [401, Response.json({}, { status: 401 }), 503, { status: "retry", message: "Something went wrong. Your answers are still here. Please try again." }],
      [403, Response.json({}, { status: 403 }), 503, { status: "retry", message: "Something went wrong. Your answers are still here. Please try again." }],
      [404, Response.json({ status: "unavailable" }, { status: 404 }), 404, { status: "unavailable" }],
      [400, Response.json({}, { status: 400 }), 400, { status: "error" }],
      [413, Response.json({}, { status: 413 }), 413, { status: "error" }],
    ];
    for (const [, answer, status, expected] of cases) {
      const { endpoint } = setup(() => answer);
      const response = await endpoint(post(FORM_ENDPOINT, jsonBody()));
      expect(response?.status).toBe(status);
      expect(response?.headers.get("Cache-Control")).toBe("no-store");
      expect(await response?.json()).toEqual(expected);
      if (status === 429) expect(response?.headers.get("Retry-After")).toBe("30");
    }
  });

  it("answers 503 when the CMS doesn't answer in time, without logging an answer", async () => {
    const warnings: string[] = [];
    vi.spyOn(console, "warn").mockImplementation((...args: unknown[]) => void warnings.push(args.map(String).join(" ")));
    const secret = "UNIQUE-FORM-SECRET-830";
    const endpoint = createFormEndpoint({
      cmsUrl: "https://cms.example.com",
      token: "t",
      visitorAddress: () => null,
      timeoutMs: 30,
      fetch: (_input, init) =>
        new Promise<Response>((_resolve, reject) => {
          init?.signal?.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError")));
        }),
    });
    const started = Date.now();
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody({ name: secret })));
    expect(response?.status).toBe(503);
    expect(Date.now() - started).toBeLessThan(3000);
    expect(await response?.json()).toEqual({ status: "retry", message: "Something went wrong. Your answers are still here. Please try again." });
    expect(warnings.join("\n")).not.toContain(secret);
  });

  it("waits at most ten seconds for the CMS", async () => {
    const delays: number[] = [];
    const realSetTimeout = globalThis.setTimeout;
    vi.spyOn(globalThis, "setTimeout").mockImplementation(((handler: TimerHandler, timeout?: number, ...args: unknown[]) => {
      delays.push(Number(timeout));
      return realSetTimeout(handler, 0, ...args);
    }) as typeof setTimeout);
    const { endpoint } = setup(sentAnswer, { timeoutMs: 60_000 });
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(response?.status).toBe(200);
    expect(delays).toContain(MAX_CMS_TIMEOUT_MS);
    expect(Math.max(...delays)).toBe(10_000);
  });

  it("answers 503 when the token is missing or the CMS refuses it", async () => {
    const { endpoint } = setup(sentAnswer, { token: () => undefined });
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(response?.status).toBe(503);
    expect(await response?.json()).toEqual({ status: "retry", message: "Something went wrong. Your answers are still here. Please try again." });
  });
});

describe("plain form posts", () => {
  it("redirects 303 with the sent cookie and a fresh query parameter, and to the success page when there is one", async () => {
    const { endpoint } = setup(sentAnswer);
    const first = await endpoint(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(first?.status).toBe(303);
    expect(first?.headers.get("Cache-Control")).toBe("no-store");
    expect(first?.headers.get("Location")).toMatch(/^\/contact\?aronia_form=[0-9a-f]{32}$/);
    const cookie = first?.headers.get("Set-Cookie");
    expect(cookie).toBe(`${SENT_COOKIE}=${FORM}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax; Secure`);
    const second = await endpoint(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(second?.headers.get("Location")).not.toBe(first?.headers.get("Location"));
    // On plain HTTP the cookie has no Secure flag.
    const http = await endpoint(post("http://www.example.com" + FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(http?.headers.get("Set-Cookie")).toBe(`${SENT_COOKIE}=${FORM}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax`);

    const { endpoint: withPage } = setup(() => Response.json({ status: "sent", successMessage: "Thanks!", successPage: "/thanks" }));
    const page = await withPage(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(page?.status).toBe(303);
    expect(page?.headers.get("Location")).toBe("/thanks");
    expect(page?.headers.get("Set-Cookie")).toBeNull();
  });

  it("draws the posted page again with 422, the errors and the answers, no-store and no cache tag", async () => {
    const { endpoint, rendered } = setup(problemsAnswer);
    const response = await endpoint(post(FORM_ENDPOINT, plainBody({ "answers[email]": "bad" }), "application/x-www-form-urlencoded"));
    expect(response?.status).toBe(422);
    expect(response?.headers.get("Cache-Control")).toBe("no-store");
    expect(response?.headers.get("Cache-Tag")).toBeNull();
    expect(response?.headers.get("X-Aronia-Cache")).toBeNull();
    expect(await response?.text()).toBe('<html lang="en"><body><form data-aronia-form=""></form></body></html>');
    expect(rendered).toHaveLength(1);
    expect(rendered[0]!.post).toEqual({
      formId: FORM,
      instance: "0",
      page: "/contact",
      locale: "en",
      answers: { name: ["Plain Ada"], email: ["bad"] },
      problems: { email: "Enter a valid email address." },
      notice: false,
    });
  });

  it("draws the posted page again with 429 or 503 and the notice, keeping the answers", async () => {
    for (const [cmsStatus, expected] of [[429, 429], [503, 503]] as const) {
      const { endpoint, rendered } = setup(() => Response.json({}, { status: cmsStatus, headers: { "Retry-After": "7" } }));
      const response = await endpoint(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
      expect(response?.status).toBe(expected);
      expect(response?.headers.get("Cache-Control")).toBe("no-store");
      expect(rendered).toHaveLength(1);
      expect(rendered[0]!.post.notice).toBe(true);
      expect(rendered[0]!.post.problems).toEqual({});
      expect(rendered[0]!.post.answers).toEqual({ name: ["Plain Ada"], email: ["plain@example.com"] });
      if (expected === 429) expect(response?.headers.get("Retry-After")).toBe("7");
    }
  });

  it("answers a bare status when the page can't be drawn", async () => {
    const endpoint = createFormEndpoint({
      cmsUrl: "https://cms.example.com",
      fetch: async () => problemsAnswer(),
      token: "t",
      visitorAddress: () => null,
    });
    const response = await endpoint(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(response?.status).toBe(422);
    expect(await response?.text()).toBe("");
    expect(response?.headers.get("Cache-Control")).toBe("no-store");
    expect(response?.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(response?.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
  });

  it("puts the protective headers and Retry-After on every way out of a drawn-again page, and removes the configured tag header", async () => {
    const { endpoint } = setup(problemsAnswer, {
      tagHeader: "Surrogate-Key",
      renderPage: async () => new Response("<html><body>page</body></html>", {
        status: 200,
        headers: { "Content-Type": "text/html; charset=utf-8", "Surrogate-Key": "e:1", "Cache-Tag": "e:1", "X-Aronia-Cache": "miss" },
      }),
    });
    const response = await endpoint(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(response?.status).toBe(422);
    expect(response?.headers.get("Cache-Control")).toBe("no-store");
    expect(response?.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(response?.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
    expect(response?.headers.get("Surrogate-Key")).toBeNull();
    expect(response?.headers.get("Cache-Tag")).toBeNull();
    expect(response?.headers.get("X-Aronia-Cache")).toBeNull();
    expect(await response?.text()).toBe("<html><body>page</body></html>");

    // With no page to draw, 429 still carries the protective headers and Retry-After.
    const bare = createFormEndpoint({
      cmsUrl: "https://cms.example.com",
      fetch: async () => new Response("{}", { status: 429, headers: { "Content-Type": "application/json", "Retry-After": "7" } }),
      token: "t",
      visitorAddress: () => null,
    });
    const tooMany = await bare(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(tooMany?.status).toBe(429);
    expect(tooMany?.headers.get("Retry-After")).toBe("7");
    expect(tooMany?.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(tooMany?.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");

    // A page that throws is the same: status, headers and Retry-After.
    const throwing = createFormEndpoint({
      cmsUrl: "https://cms.example.com",
      fetch: async () => new Response("{}", { status: 429, headers: { "Content-Type": "application/json", "Retry-After": "5" } }),
      token: "t",
      visitorAddress: () => null,
      renderPage: () => {
        throw new Error("boom");
      },
    });
    const failed = await throwing(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(failed?.status).toBe(429);
    expect(failed?.headers.get("Retry-After")).toBe("5");
    expect(failed?.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(failed?.headers.get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
  });

  it("keeps answer keys that are Object.prototype members when forwarding", async () => {
    const { endpoint, calls } = setup(sentAnswer);
    const plain = await endpoint(post(FORM_ENDPOINT, "form=0195f0e0-0000-7000-8000-000000000001&locale=en&page=%2Fcontact&answers%5B__proto__%5D=proto&answers%5Bconstructor%5D=ctor&answers%5BtoString%5D=string", "application/x-www-form-urlencoded"));
    expect(plain?.status).toBe(303);
    expect(Object.entries(calls[0]!.body["answers"] as object).sort()).toEqual([["__proto__", "proto"], ["constructor", "ctor"], ["toString", "string"]]);
    // A plain post with only such keys is sent, never refused with 503.
    expect(plain?.headers.get("Cache-Control")).toBe("no-store");
    const special = Object.fromEntries([["__proto__", "proto"], ["constructor", "ctor"], ["toString", "string"]]);
    const json = await endpoint(post(FORM_ENDPOINT, JSON.stringify({ form: FORM, locale: "en", page: "/contact", answers: special })));
    expect(json?.status).toBe(200);
    expect(Object.entries(calls[1]!.body["answers"] as object).sort()).toEqual([["__proto__", "proto"], ["constructor", "ctor"], ["toString", "string"]]);
  });

  it("passes a problem on for an input key that is an Object.prototype member", async () => {
    const { endpoint } = setup(() => new Response('{"status":"problems","problems":{"__proto__":"Required."}}', { status: 422 }));
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(await response?.text()).toBe('{"status":"problems","problems":{"__proto__":"Required."}}');
  });

  it("keeps Retry-After when the posted page is gone", async () => {
    const { endpoint } = setup(() => Response.json({}, { status: 429, headers: { "Retry-After": "9" } }), { renderPage: () => new Response("gone", { status: 404 }) });
    const response = await endpoint(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect([response?.status, response?.headers.get("Retry-After"), await response?.text()]).toEqual([429, "9", ""]);
  });

  it("marks the sent cookie Secure behind a proxy that ends TLS", async () => {
    const { endpoint } = setup(sentAnswer);
    const response = await endpoint(post("http://www.example.com" + FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded", { "X-Forwarded-Proto": "https" }));
    expect(response?.headers.get("Set-Cookie")).toMatch(/; Secure$/);
  });

  it("answers 404 for an unavailable form", async () => {
    const { endpoint } = setup(() => Response.json({ status: "unavailable" }, { status: 404 }));
    const response = await endpoint(post(FORM_ENDPOINT, plainBody(), "application/x-www-form-urlencoded"));
    expect(response?.status).toBe(404);
    expect(await response?.text()).toBe("");
  });
});

describe("answers.json", () => {
  it("answers every response listed in tests/fixtures/forms/answers.json", async () => {
    for (const expected of answersFixture.responses) {
      let cmsStatus = 200;
      let cmsBody: unknown = {};
      let options: Partial<FormEndpointOptions> = {};
      let contentType = "application/json";
      let body = jsonBody();
      const headers: Record<string, string> = {};
      if (expected.kind === "html") {
        contentType = "application/x-www-form-urlencoded";
        body = plainBody();
      } else {
        headers["Accept"] = "application/json";
      }
      switch (expected.outcome) {
        case "sent-message":
          cmsBody = { status: "sent", successMessage: "Thank you for your message.", successPage: null };
          break;
        case "sent-page":
          cmsBody = { status: "sent", successMessage: "Thank you for your message.", successPage: "/thanks" };
          break;
        case "problems":
          cmsStatus = 422;
          cmsBody = { status: "problems", problems: { email: "Enter a valid email address." } };
          break;
        case "too-many":
          if (expected.kind === "json") {
            options = { beforeRead: () => true };
          } else {
            cmsStatus = 429;
          }
          break;
        case "cms-unavailable":
          cmsStatus = 503;
          break;
        case "unavailable":
          cmsStatus = 404;
          cmsBody = { status: "unavailable" };
          break;
        case "cross-origin":
          headers["Origin"] = "https://evil.example.net";
          headers["Sec-Fetch-Site"] = "cross-site";
          break;
        case "malformed":
          body = expected.kind === "json" ? "{" : "form=not-a-uuid";
          break;
        case "too-large":
          body = expected.kind === "json"
            ? jsonBody({ name: "a".repeat(256 * 1024) })
            : `form=${FORM}&locale=en&page=/contact&answers[name]=${"a".repeat(256 * 1024)}`;
          break;
        case "unsupported-media-type":
          contentType = "text/plain";
          body = "x";
          break;
        default:
          throw new Error(`no scenario for ${expected.name}`);
      }
      const { endpoint } = setup(
        () => new Response(JSON.stringify(cmsBody), { status: cmsStatus, headers: { "Content-Type": "application/json" } }),
        options,
      );
      const response = await endpoint(new Request(`${SITE}${FORM_ENDPOINT}`, { method: "POST", headers: { "Content-Type": contentType, ...headers }, body }));
      expect(response, expected.name).not.toBeNull();
      expect(response!.status, expected.name).toBe(expected.status);
      expect(response!.headers.get("Cache-Control"), expected.name).toBe(expected.cacheControl);
      expect(response!.headers.get("X-Content-Type-Options"), expected.name).toBe("nosniff");
      expect(response!.headers.get("Referrer-Policy"), expected.name).toBe("strict-origin-when-cross-origin");
      if (expected.contentType !== undefined) expect(response!.headers.get("Content-Type"), expected.name).toBe(expected.contentType);
      if (expected.kind === "json" && expected.body !== undefined) {
        expect(await response!.json(), expected.name).toEqual(expected.body);
      }
      if (expected.kind === "html" && expected.outcome === "sent-message") {
        expect(response!.headers.get("Set-Cookie"), expected.name).toContain(`${SENT_COOKIE}=${FORM}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax`);
        expect(response!.headers.get("Location"), expected.name).toMatch(/^\/contact\?aronia_form=[0-9a-f]{32}$/);
      }
      if (expected.kind === "html" && expected.outcome === "sent-page") {
        expect(response!.headers.get("Location"), expected.name).toBe("/thanks");
        expect(response!.headers.get("Set-Cookie"), expected.name).toBeNull();
      }
    }
  });
});

describe("preview and secrets", () => {
  it("passes the site's preview token to the CMS and takes the preview's site, leaving the visitor's groups out", async () => {
    const { endpoint, calls } = setup(sentAnswer, {
      previewToken: () => ({ token: "arp_preview_token", site: "docs" }),
      site: () => "main",
      visitorGroups: () => ["members", "staff"],
    });
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(response?.status).toBe(200);
    expect(calls[0]!.body["previewToken"]).toBe("arp_preview_token");
    expect(calls[0]!.body["site"]).toBe("docs");
    expect(calls[0]!.headers.get(VISITOR_GROUPS_HEADER)).toBeNull();
  });

  it("takes the body's previewToken when it sends one, and leaves the field out when neither the site nor the body has one", async () => {
    const { endpoint, calls } = setup(sentAnswer, { previewToken: () => null });
    await endpoint(post(FORM_ENDPOINT, jsonBody({ name: "Ada" }, { previewToken: "posted_token" })));
    expect(calls[0]!.body["previewToken"]).toBe("posted_token");
    const { endpoint: plain, calls: plainCalls } = setup(sentAnswer, { previewToken: () => null });
    await plain(post(FORM_ENDPOINT, jsonBody()));
    expect(plainCalls[0]!.body).not.toHaveProperty("previewToken");
  });

  it("sends nothing when the site's preview can't be checked", async () => {
    vi.spyOn(console, "warn").mockImplementation(() => {});
    const { endpoint, calls } = setup(sentAnswer, { previewToken: () => { throw new Error("timeout"); } });
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(response?.status).toBe(503);
    expect(calls).toHaveLength(0);
  });

  it("says in the log that the service token is missing", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const { endpoint } = setup(sentAnswer, { token: () => undefined });
    await endpoint(post(FORM_ENDPOINT, jsonBody()));
    expect(String(warn.mock.calls[0]?.[0])).toContain("forms:submit");
  });

  it("never puts an answer in a log", async () => {
    const warnings: string[] = [];
    const errors: string[] = [];
    vi.spyOn(console, "warn").mockImplementation((...args: unknown[]) => void warnings.push(args.map(String).join(" ")));
    vi.spyOn(console, "error").mockImplementation((...args: unknown[]) => void errors.push(args.map(String).join(" ")));
    const secret = "UNIQUE-FORM-ANSWER-830";
    const { endpoint } = setup(() => problemsAnswer());
    const response = await endpoint(post(FORM_ENDPOINT, jsonBody({ email: secret })));
    expect(response?.status).toBe(422);
    expect(await response?.text()).not.toContain(secret);
    const bad = await endpoint(post(FORM_ENDPOINT, `{"form":"${FORM}","locale":"en","page":"/contact","answers":{"name":"${secret}"`, "application/json"));
    expect(bad?.status).toBe(400);
    expect(await bad?.text()).not.toContain(secret);
    expect([...warnings, ...errors].join("\n")).not.toContain(secret);
  });
});
