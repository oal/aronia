// The forms fixture site (forms-fixture/): a real Astro build over a fake CMS, read over HTTP and in a real browser
// with and without JavaScript, from a cached page, with an error, in preview and with the CMS stopped. The shared unit
// tests of the middleware are in forms.test.ts; the contract is docs/spec/14-forms.md.
import { spawn } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync } from "node:fs";
import { createServer as createNetServer } from "node:net";
import type { AddressInfo } from "node:net";
import { createRequire } from "node:module";
import { homedir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Server } from "node:http";
import { request as httpRequest } from "node:http";
import { afterAll, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { Window } from "happy-dom";
import type { Browser, BrowserContextOptions, Locator, Page } from "playwright-core";
import { FORM_ID } from "./forms-fixture/src/form.js";
import { FormsFakeCms, PREVIEW_TOKEN } from "./forms-cms.js";
import { startBuiltServer, type BuiltServer } from "./built-server.js";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "forms-fixture");
const repoRoot = join(here, "../../..");
const shots = join(repoRoot, "artifacts/forms-astro");
const require = createRequire(import.meta.url);

let cms: FormsFakeCms;
let cmsServer: Server;
let cmsUrl: string;
let built: BuiltServer;
let buildOutput: string;
let site: string;

function build(): Promise<string> {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [join(here, "build-fixture.mjs"), root, "warn"], {
      env: { ...process.env, ASTRO_TELEMETRY_DISABLED: "1", CMS_ADDRESS: cmsUrl },
    });
    let output = "";
    child.stdout?.on("data", (data: Buffer) => (output += data.toString()));
    child.stderr?.on("data", (data: Buffer) => (output += data.toString()));
    child.on("close", (code) => (code === 0 ? resolve(output) : reject(new Error(`astro build failed:\n${output}`))));
  });
}

/** A free loopback port, so the Node adapter's fallback URL has the same port as the Host header it is served at. */
function freePort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const probe = createNetServer();
    probe.once("error", reject);
    probe.listen(0, "127.0.0.1", () => {
      const port = (probe.address() as AddressInfo).port;
      probe.close(() => resolve(port));
    });
  });
}

async function get(path: string, init: RequestInit = {}): Promise<Response> {
  return fetch(`${site}${path}`, { redirect: "manual", ...init });
}

interface RawAnswer {
  status: number;
  headers: Record<string, string | string[] | undefined>;
  body: string;
}

/** An HTTP request that can set Host, as a proxy forwards it. */
function rawRequest(url: string, init: { method?: string; headers?: Record<string, string>; body?: string } = {}): Promise<RawAnswer> {
  return new Promise((resolve, reject) => {
    const target = new URL(url);
    const request = httpRequest({
      hostname: target.hostname,
      port: target.port,
      path: target.pathname + target.search,
      method: init.method ?? "POST",
      headers: init.headers ?? {},
    }, (response) => {
      const chunks: Buffer[] = [];
      response.on("data", (chunk: Buffer) => chunks.push(chunk));
      response.on("end", () => resolve({ status: response.statusCode ?? 0, headers: response.headers, body: Buffer.concat(chunks).toString("utf8") }));
    });
    request.on("error", reject);
    if (init.body !== undefined) request.write(init.body);
    request.end();
  });
}

function docOf(html: string): Document {
  const window = new Window();
  window.document.write(html);
  return window.document as unknown as Document;
}

function plainBody(fields: Record<string, string | string[]> = {}, extra: Record<string, string> = {}): string {
  const params = new URLSearchParams();
  params.append("form", FORM_ID);
  params.append("locale", extra["locale"] ?? "en");
  params.append("page", extra["page"] ?? "/contact");
  params.append("instance", extra["instance"] ?? "0");
  const all: Record<string, string | string[]> = { "answers[name]": "Plain Ada", "answers[email]": "plain@example.com", "answers[topic]": "order", "answers[agree]": "true", ...fields };
  for (const [name, value] of Object.entries(all)) for (const item of Array.isArray(value) ? value : [value]) params.append(name, item);
  return params.toString();
}

function jsonBody(answers: Record<string, unknown> = { name: "Ada", email: "ada@example.com", topic: "order", agree: "true" }, extra: Record<string, unknown> = {}): string {
  return JSON.stringify({
    id: "0195f0e0-0000-7000-8000-000000000002",
    form: FORM_ID,
    locale: "en",
    page: "/contact",
    instance: "0",
    answers,
    hidden: "",
    ...extra,
  });
}

function postPlain(body: string, headers: Record<string, string> = {}): Promise<Response> {
  return get("/__aronia/form", {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded", Origin: site, "Sec-Fetch-Site": "same-origin", ...headers },
    body,
  });
}

function postJson(body: string, headers: Record<string, string> = {}): Promise<Response> {
  return get("/__aronia/form", {
    method: "POST",
    headers: { "Content-Type": "application/json", Accept: "application/json", Origin: site, "Sec-Fetch-Site": "same-origin", ...headers },
    body,
  });
}

beforeAll(async () => {
  cms = new FormsFakeCms();
  const listening = await cms.listen();
  cmsUrl = listening.url;
  cmsServer = listening.server;
  buildOutput = await build();
  const port = await freePort();
  cms.origin = `http://localhost:${port}`;
  built = await startBuiltServer(join(root, "dist/server/entry.mjs"), {
    CMS_ADDRESS: cmsUrl,
    ARONIA_FORMS_TOKEN: "ars_fixture_token",
    PORT: String(port),
  });
  // The Node adapter falls back to localhost when no allowedDomains are configured; use that origin so it is
  // the request's own, without configuring a trusted proxy (X-Forwarded-For stays untrusted).
  site = `http://localhost:${port}`;
  mkdirSync(shots, { recursive: true });
}, 180_000);

afterAll(async () => {
  built?.child.kill();
  cmsServer?.close();
  for (const made of ["dist", "node_modules", ".astro"]) rmSync(join(root, made), { recursive: true, force: true });
});

beforeEach(() => {
  cms.down = false;
  cms.previewStatus = 200;
  cms.submissions.length = 0;
  cms.submitHandler = null;
  cms.requireTopic = false;
});

describe("the forms fixture site over HTTP", () => {
  it("draws the form on a cached page with the contract's markup, classes, ids and one external script", async () => {
    const first = await get("/contact");
    expect(first.status).toBe(200);
    const firstBody = await first.text();
    expect(firstBody).toContain("data-aronia-form");
    const second = await get("/contact");
    expect(second.status).toBe(200);
    expect(second.headers.get("x-aronia-cache")).toBe("hit");
    const html = await second.text();
    expect(html).not.toContain('class="aronia-form-errors"');
    expect(html).not.toContain('class="aronia-form-sent"');
    const doc = docOf(html);
    const wrapper = doc.querySelector(".aronia-form");
    expect(wrapper).not.toBeNull();
    const form = doc.querySelector("form.aronia-form-form")!;
    expect(form.getAttribute("method")).toBe("post");
    expect(form.getAttribute("action")).toBe("/__aronia/form");
    expect(form.hasAttribute("novalidate")).toBe(true);
    expect(form.getAttribute("data-aronia-form")).toBe("");
    expect(form.getAttribute("data-aronia-endpoint")).toBe("/__aronia/form");
    expect(form.getAttribute("data-aronia-try-again")).toBe("Something went wrong. Your answers are still here. Please try again.");
    expect(form.getAttribute("data-aronia-cannot-send")).toBe("The form could not be sent. Please check the page and try again.");
    expect(form.getAttribute("data-aronia-summary")).toBe("There are problems with your answers.");
    expect(form.getAttribute("data-aronia-summary-id")).toBe("aronia-form-0195f0e0000070008000000000000001-0-errors");
    expect(Array.from(form.querySelectorAll('input[type="hidden"]')).map((input) => [input.getAttribute("name"), input.getAttribute("value")])).toEqual([
      ["form", FORM_ID],
      ["locale", "en"],
      ["page", "/contact"],
      ["instance", "0"],
    ]);
    const honeypot = form.querySelector(".aronia-form-protection")!;
    expect([honeypot.hasAttribute("hidden"), honeypot.getAttribute("aria-hidden")]).toEqual([true, "true"]);
    const trap = honeypot.querySelector("input")!;
    expect([trap.getAttribute("type"), trap.getAttribute("name"), trap.getAttribute("tabindex"), trap.getAttribute("autocomplete"), trap.getAttribute("aria-hidden")]).toEqual(["text", "hidden", "-1", "off", "true"]);

    const name = form.querySelector('input[name="answers[name]"]')!;
    expect(name.getAttribute("id")).toBe("aronia-form-0195f0e0000070008000000000000001-0-1");
    expect(name.getAttribute("type")).toBe("text");
    expect(name.hasAttribute("required")).toBe(true);
    expect(name.getAttribute("autocomplete")).toBe("name");
    expect(name.getAttribute("minlength")).toBe("2");
    expect(name.getAttribute("maxlength")).toBe("100");
    expect(form.querySelector(`label[for="${name.getAttribute("id")}"] .aronia-form-required`)?.getAttribute("aria-hidden")).toBe("true");

    const email = form.querySelector('input[name="answers[email]"]')!;
    expect(email.getAttribute("type")).toBe("email");
    expect(email.getAttribute("autocomplete")).toBe("email");
    expect(email.getAttribute("inputmode")).toBe("email");
    expect(email.getAttribute("maxlength")).toBe("254");
    const phone = form.querySelector('input[name="answers[phone]"]')!;
    expect([phone.getAttribute("type"), phone.getAttribute("autocomplete"), phone.getAttribute("inputmode"), phone.getAttribute("maxlength")]).toEqual(["tel", "tel", "tel", "32"]);
    const people = form.querySelector('input[name="answers[people]"]')!;
    expect([people.getAttribute("type"), people.getAttribute("inputmode"), people.getAttribute("step"), people.getAttribute("min"), people.getAttribute("max")]).toEqual(["number", "decimal", "any", "1", "10"]);
    const date = form.querySelector('input[name="answers[date]"]')!;
    expect([date.getAttribute("type"), date.getAttribute("min"), date.getAttribute("max")]).toEqual(["date", "2026-01-01", "2026-12-31"]);
    expect(date.hasAttribute("autocomplete")).toBe(false);

    const topic = form.querySelector('fieldset[id="aronia-form-0195f0e0000070008000000000000001-0-6-group"]')!;
    expect([topic.getAttribute("role"), topic.getAttribute("aria-required"), topic.getAttribute("aria-describedby")]).toEqual(["radiogroup", "true", "aronia-form-0195f0e0000070008000000000000001-0-6-help"]);
    expect(topic.querySelector("legend .aronia-form-required")?.getAttribute("aria-hidden")).toBe("true");
    expect(topic.querySelector(".aronia-form-help")?.textContent).toBe("What is it about?");
    expect(Array.from(topic.querySelectorAll('input[type="radio"]')).map((input) => [input.getAttribute("id"), input.getAttribute("value")])).toEqual([
      ["aronia-form-0195f0e0000070008000000000000001-0-6", "order"],
      ["aronia-form-0195f0e0000070008000000000000001-0-6-1", "other"],
    ]);
    const products = form.querySelector('fieldset[id="aronia-form-0195f0e0000070008000000000000001-0-7-group"]')!;
    expect(products.hasAttribute("aria-required")).toBe(false);
    expect(products.querySelector("legend .aronia-form-required")).toBeNull();
    expect(Array.from(products.querySelectorAll('input[type="checkbox"]')).map((input) => input.getAttribute("value"))).toEqual(["clothing", "books"]);

    const message = form.querySelector('textarea[name="answers[message]"]')!;
    expect([message.getAttribute("rows"), message.getAttribute("minlength"), message.getAttribute("maxlength")]).toEqual(["5", "1", "1000"]);
    const agree = form.querySelector('input[name="answers[agree]"]')!;
    expect([agree.getAttribute("type"), agree.getAttribute("value"), agree.getAttribute("aria-invalid")]).toEqual(["checkbox", "true", "false"]);
    expect(agree.hasAttribute("required")).toBe(true);
    expect(form.querySelector(`label[for="${agree.getAttribute("id")}"]`)?.textContent?.trim()).toBe("I agree that you may contact me by email. Required");
    expect(form.querySelector(".aronia-form-field.aronia-form-text")?.textContent?.trim()).toBe("Tell us what you need.");
    expect(form.querySelector(".aronia-form-field.aronia-form-text .aronia-form-text p")?.textContent).toBe("Tell us what you need.");
    expect(form.querySelector('button[type="submit"]')?.textContent).toBe("Send");

    const scripts = Array.from(doc.querySelectorAll("script"));
    expect(scripts.length).toBeGreaterThan(0);
    for (const script of scripts) {
      expect(script.textContent?.trim() ?? "").toBe("");
      expect(script.getAttribute("src")).toMatch(/^\/_astro\/.+\.js$/);
    }
    const policy = second.headers.get("content-security-policy") ?? "";
    expect(policy).toMatch(/script-src 'self'/);
    expect(policy).not.toMatch(/script-src[^;]*unsafe-inline/);
    expect(html).not.toContain("nonce=");
  });

  it("numbers two copies of one form 0 and 1 and puts a plain post's state on the posted copy only", async () => {
    const page = await get("/two");
    expect(page.status).toBe(200);
    const doc = docOf(await page.text());
    expect(doc.querySelectorAll(".aronia-form")).toHaveLength(2);
    expect(Array.from(doc.querySelectorAll('#first input[name="instance"]')).map((i) => i.getAttribute("value"))).toEqual(["0"]);
    expect(Array.from(doc.querySelectorAll('#second input[name="instance"]')).map((i) => i.getAttribute("value"))).toEqual(["1"]);
    expect(doc.querySelector('#first input[name="answers[email]"]')?.getAttribute("id")).toBe("aronia-form-0195f0e0000070008000000000000001-0-2");
    expect(doc.querySelector('#second input[name="answers[email]"]')?.getAttribute("id")).toBe("aronia-form-0195f0e0000070008000000000000001-1-2");

    const answer = await postPlain(plainBody({ "answers[name]": "Second Ada", "answers[email]": "bad" }, { page: "/two", instance: "1" }));
    expect(answer.status).toBe(422);
    expect(answer.headers.get("cache-control")).toBe("no-store");
    const posted = docOf(await answer.text());
    expect(posted.querySelectorAll("#first .aronia-form-error")).toHaveLength(0);
    expect(posted.querySelectorAll("#second .aronia-form-error")).toHaveLength(1);
    expect(posted.querySelector('#first input[name="answers[name]"]')?.getAttribute("value")).toBe("");
    expect(posted.querySelector('#second input[name="answers[name]"]')?.getAttribute("value")).toBe("Second Ada");
    expect(posted.querySelectorAll("#first .aronia-form-errors")).toHaveLength(0);
    expect(posted.querySelectorAll("#second .aronia-form-errors")).toHaveLength(1);
    expect(posted.querySelector("#second .aronia-form-errors a")?.getAttribute("href")).toBe("#aronia-form-0195f0e0000070008000000000000001-1-2");
  });

  it("keeps explicit copy instances when two async copies finish in the other order on the 422 page", async () => {
    const firstDraw = docOf(await (await get("/timed?slow=first")).text());
    expect(Array.from(firstDraw.querySelectorAll('#first input[name="instance"]')).map((i) => i.getAttribute("value"))).toEqual(["0"]);
    expect(Array.from(firstDraw.querySelectorAll('#second input[name="instance"]')).map((i) => i.getAttribute("value"))).toEqual(["1"]);
    expect(firstDraw.querySelector('#first input[name="answers[email]"]')?.getAttribute("id")).toBe("aronia-form-0195f0e0000070008000000000000001-0-2");
    expect(firstDraw.querySelector('#second input[name="answers[email]"]')?.getAttribute("id")).toBe("aronia-form-0195f0e0000070008000000000000001-1-2");

    const posted = await postPlain(plainBody({ "answers[name]": "Timed Ada", "answers[email]": "bad" }, { page: "/timed?slow=second", instance: "1" }));
    expect(posted.status).toBe(422);
    const postedDoc = docOf(await posted.text());
    expect(postedDoc.querySelectorAll("#first .aronia-form-error")).toHaveLength(0);
    expect(postedDoc.querySelectorAll("#second .aronia-form-error")).toHaveLength(1);
    expect(postedDoc.querySelector('#first input[name="answers[name]"]')?.getAttribute("value")).toBe("");
    expect(postedDoc.querySelector('#second input[name="answers[name]"]')?.getAttribute("value")).toBe("Timed Ada");
  });

  it("defaults an omitted instance to 0, as React does, and warns in development when two copies share it", async () => {
    const duplicated = docOf(await (await get("/duplicate")).text());
    expect(Array.from(duplicated.querySelectorAll('input[name="instance"]')).map((i) => i.getAttribute("value"))).toEqual(["0", "0"]);

    const development = await startBuiltServer(join(root, "dist/server/entry.mjs"), {
      CMS_ADDRESS: cmsUrl,
      ARONIA_FORMS_TOKEN: "ars_fixture_token",
      NODE_ENV: "development",
      PORT: String(await freePort()),
    });
    try {
      const address = `http://localhost:${new URL(development.site).port}`;
      const answer = await fetch(`${address}/duplicate`);
      expect(answer.status).toBe(200);
      await answer.text();
      await new Promise((resolve) => setTimeout(resolve, 30));
      expect(development.output()).toContain(`Aronia: two forms with the id "${FORM_ID}" and the instance "0" are drawn on this page.`);
    } finally {
      development.child.kill();
    }
  });

  it("does not let a page that rewrites fill the cache while a posted page is drawn", async () => {
    const first = await postPlain(plainBody({ "answers[name]": "Rewrite Ada", "answers[email]": "bad" }, { page: "/rewrites" }));
    expect(first.status).toBe(422);
    const firstText = await first.text();
    expect(firstText).toContain('value="Rewrite Ada"');
    expect(firstText).toContain("Enter a valid email address.");

    const ordinary = await get("/contact?from=rewrites");
    expect(ordinary.status).toBe(200);
    expect(ordinary.headers.get("x-aronia-cache")).not.toBe("hit");
    const ordinaryText = await ordinary.text();
    expect(ordinaryText).not.toContain("Rewrite Ada");
    expect(ordinaryText).not.toContain('class="aronia-form-errors"');

    const second = await postPlain(plainBody({ "answers[name]": "Second Ada", "answers[email]": "bad" }, { page: "/rewrites" }));
    expect(second.status).toBe(422);
    const secondText = await second.text();
    expect(secondText).toContain('value="Second Ada"');
    expect(secondText).not.toContain("Rewrite Ada");
  });

  it("draws a form on a prerendered page without reading a request it doesn't have", async () => {
    const page = await get("/prerendered");
    expect(page.status).toBe(200);
    expect(docOf(await page.text()).querySelector("form[data-aronia-form]")).not.toBeNull();
    expect(buildOutput).not.toContain("Astro.request.headers");
  });

  it("keeps a line break that a long answer starts with, which a browser drops after <textarea>", async () => {
    const answer = await postPlain(plainBody({ "answers[email]": "bad", "answers[message]": "\nSecond line" }));
    expect(answer.status).toBe(422);
    expect(await answer.text()).toMatch(/<textarea[^>]*>\n\r?\nSecond line<\/textarea>/);
  });

  it("runs an endpoint at a posted page address only as a GET of its own address", async () => {
    const answer = await postPlain(plainBody({ "answers[name]": "Endpoint Ada", "answers[email]": "bad" }, { page: "/endpoint-target" }));
    expect(answer.status).toBe(422);
    const text = await answer.text();
    expect(text).toContain("endpoint GET /endpoint-target");
    expect(text).not.toContain("POST /__aronia/form");
  });

  it("accepts a plain post behind a TLS proxy with the public host in allowedDomains and no Sec-Fetch-Site", async () => {
    const answer = await rawRequest(`${site}/__aronia/form`, {
      method: "POST",
      headers: {
        Host: "www.example.com",
        Origin: "https://www.example.com",
        "X-Forwarded-Host": "www.example.com",
        "X-Forwarded-Proto": "https",
        "Content-Type": "application/x-www-form-urlencoded",
      },
      body: plainBody({ "answers[name]": "Proxy Plain Ada" }),
    });
    expect(answer.status).toBe(303);
    expect(String(answer.headers["set-cookie"])).toContain("Secure");
    expect(String(answer.headers["location"])).toMatch(/^\/contact\?aronia_form=/);
  });

  it("refuses a spoofed Origin and X-Forwarded-Host without Sec-Fetch-Site", async () => {
    const spoofed = await rawRequest(`${site}/__aronia/form`, {
      method: "POST",
      headers: {
        Host: "www.example.com",
        Origin: "https://evil.example.net",
        "X-Forwarded-Host": "evil.example.net",
        "Content-Type": "application/x-www-form-urlencoded",
      },
      body: plainBody({ "answers[name]": "Spoofed Ada" }),
    });
    expect(spoofed.status).toBe(403);
    // The scheme is part of the origin.
    const wrongScheme = await rawRequest(`${site}/__aronia/form`, {
      method: "POST",
      headers: {
        Host: "www.example.com",
        Origin: "http://www.example.com",
        "Content-Type": "application/x-www-form-urlencoded",
      },
      body: plainBody({ "answers[name]": "Scheme Ada" }),
    });
    expect(wrongScheme.status).toBe(403);
  });

  it("draws a preview's plain post with the preview note on the built site", async () => {
    const slot = "previewslot1234";
    const enter = await fetch(`${site}/__aronia/preview`, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded", Origin: site, "Sec-Fetch-Site": "same-origin" },
      body: new URLSearchParams({ token: PREVIEW_TOKEN, slot, path: "/contact" }).toString(),
      redirect: "manual",
    });
    expect(enter.status).toBe(303);
    const cookie = enter.headers.getSetCookie().map((part) => part.split(";")[0]).join("; ");
    const before = cms.requests.filter((line) => line === "GET /api/query/v1/preview").length;
    const answer = await postPlain(plainBody({ "answers[email]": "bad" }, { page: "/contact" }), {
      Cookie: cookie,
      Referer: `${site}/contact?aronia_slot=${slot}`,
    });
    expect(answer.status).toBe(422);
    const after = cms.requests.filter((line) => line === "GET /api/query/v1/preview").length;
    expect(after - before).toBe(1);
    const doc = docOf(await answer.text());
    expect(doc.querySelector(".aronia-form-preview")?.textContent).toBe("Preview: nothing is sent or stored.");
    expect(cms.submissions.at(-1)?.body["previewToken"]).toBe(PREVIEW_TOKEN);
  });

  it("draws nothing for a form that isn't live, and draws a site's own input or whole form", async () => {
    const notLive = docOf(await (await get("/not-live")).text());
    expect(notLive.querySelector("#draft .aronia-form")).toBeNull();
    expect(notLive.querySelector("#stub .aronia-form")).toBeNull();

    const custom = docOf(await (await get("/custom")).text());
    const customField = custom.querySelector('.aronia-form-field[data-aronia-input="email"] .custom-email');
    expect(customField).not.toBeNull();
    expect(customField?.querySelector("input")?.getAttribute("id")).toMatch(/^custom-aronia-form-/);
    expect(customField?.querySelector(".aronia-form-error")).toBeNull();
    const customError = await postPlain(plainBody({ "answers[email]": "bad" }, { page: "/custom" }));
    expect(customError.status).toBe(422);
    const customErrorDoc = docOf(await customError.text());
    expect(customErrorDoc.querySelector('.custom-email input')?.getAttribute("aria-invalid")).toBe("true");
    expect(customErrorDoc.querySelector('.aronia-form-field[data-aronia-input="email"] > .aronia-form-error')?.textContent).toBe("Enter a valid email address.");

    const whole = docOf(await (await get("/whole")).text());
    expect(whole.querySelector("form[data-aronia-form]")).not.toBeNull();
    expect(whole.querySelector('form[data-aronia-form] [data-aronia-input="name"] input')?.getAttribute("name")).toBe("answers[name]");
    expect(whole.querySelector('form[data-aronia-form] button[type="submit"]')?.textContent).toBe("Send");
    expect(Array.from(whole.querySelectorAll("script")).every((script) => (script.getAttribute("src") ?? "").startsWith("/_astro/"))).toBe(true);
    expect(whole.querySelector("form[data-aronia-form]")?.querySelectorAll('input[type="hidden"]')).toHaveLength(6);
  });

  it("forwards a JSON post with Astro's clientAddress, special answer keys and the middleware's site", async () => {
    const requestBody = JSON.stringify({
      id: "0195f0e0-0000-7000-8000-000000000002",
      form: FORM_ID,
      locale: "en",
      page: "/contact",
      instance: "0",
      answers: { name: "Ada", email: "ada@example.com", topic: "order", agree: "true" },
    }).replace('"answers":{', '"answers":{"__proto__":"proto","constructor":"ctor","toString":"string",');
    const answer = await postJson(requestBody, { "X-Forwarded-For": "198.51.100.1", Forwarded: "for=198.51.100.2" });
    expect(answer.status).toBe(200);
    expect(answer.headers.get("cache-control")).toBe("no-store");
    expect(answer.headers.get("x-content-type-options")).toBe("nosniff");
    expect(answer.headers.get("referrer-policy")).toBe("strict-origin-when-cross-origin");
    expect(await answer.json()).toEqual({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
    expect(cms.submissions).toHaveLength(1);
    const sent = cms.submissions[0]!;
    expect(sent.url).toBe(`${cmsUrl}/api/authoring/v1/forms/submit`);
    expect(sent.headers.get("authorization")).toBe("Bearer ars_fixture_token");
    expect(sent.headers.get("aronia-visitor-address")).toMatch(/^(::ffff:)?127\.0\.0\.1$/);
    expect(sent.headers.get("aronia-visitor-address")).not.toBe("198.51.100.1");
    expect(sent.headers.get("aronia-visitor-address")).not.toBe("198.51.100.2");
    expect(sent.body["site"]).toBe("main");
    expect(Object.entries(sent.body["answers"] as Record<string, unknown>).sort()).toEqual([
      ["__proto__", "proto"],
      ["agree", "true"],
      ["constructor", "ctor"],
      ["email", "ada@example.com"],
      ["name", "Ada"],
      ["toString", "string"],
      ["topic", "order"],
    ]);
  });

  it("answers 405, 403, 415, 400 and 413 over HTTP, with protective headers and nothing sent", async () => {
    const get405 = await get("/__aronia/form");
    expect([get405.status, get405.headers.get("allow"), get405.headers.get("cache-control")]).toEqual([405, "POST", "no-store"]);
    const cross = await postJson(jsonBody(), { "Sec-Fetch-Site": "cross-site", Origin: "https://evil.example.net" });
    expect([cross.status, await cross.json()]).toEqual([403, { status: "error" }]);
    const media = await postJson("x", { "Content-Type": "text/plain" });
    expect(media.status).toBe(415);
    const bad = await postJson("{");
    expect([bad.status, await bad.json()]).toEqual([400, { status: "error" }]);
    const large = await postJson(jsonBody({ name: "a".repeat(256 * 1024) }));
    expect(large.status).toBe(413);
    expect(cms.submissions).toHaveLength(0);
    for (const answer of [get405, cross, media, bad, large]) {
      expect(answer.headers.get("x-content-type-options")).toBe("nosniff");
      expect(answer.headers.get("referrer-policy")).toBe("strict-origin-when-cross-origin");
      expect(answer.headers.get("cache-control")).toBe("no-store");
    }
  });

  it("draws the posted page again with 422, 429 and 503, removing the cache tag and keeping Retry-After", async () => {
    const invalid = await postPlain(plainBody({ "answers[name]": "Plain Ada", "answers[email]": "not an email" }));
    expect(invalid.status).toBe(422);
    expect(invalid.headers.get("cache-control")).toBe("no-store");
    expect(invalid.headers.get("cache-tag")).toBeNull();
    expect(invalid.headers.get("x-aronia-cache")).toBeNull();
    expect(invalid.headers.get("x-content-type-options")).toBe("nosniff");
    const invalidDoc = docOf(await invalid.text());
    expect(invalidDoc.querySelector("h1")?.textContent).toBe("Contact us");
    expect(invalidDoc.querySelector("#own-path")?.textContent).toBe("/contact");
    expect(invalidDoc.querySelector('input[name="answers[name]"]')?.getAttribute("value")).toBe("Plain Ada");
    expect(invalidDoc.querySelector('input[name="answers[email]"]')?.getAttribute("value")).toBe("not an email");
    expect(invalidDoc.querySelector('input[name="answers[email]"]')?.getAttribute("aria-invalid")).toBe("true");
    expect(invalidDoc.querySelector(".aronia-form-errors")?.textContent).toContain("There are problems with your answers.");
    expect(invalidDoc.querySelector(".aronia-form-errors a")?.textContent).toBe("Email: Enter a valid email address.");
    expect(invalidDoc.querySelector(".aronia-form-error")?.getAttribute("data-aronia-error")).toBe("email");

    const tooMany = await postPlain(plainBody({ "answers[name]": "too-many" }));
    expect(tooMany.status).toBe(429);
    expect(tooMany.headers.get("retry-after")).toBe("7");
    expect(tooMany.headers.get("cache-control")).toBe("no-store");
    expect(tooMany.headers.get("cache-tag")).toBeNull();
    const tooManyDoc = docOf(await tooMany.text());
    expect(tooManyDoc.querySelector(".aronia-form-notice")?.textContent).toBe("Something went wrong. Your answers are still here. Please try again.");
    expect(tooManyDoc.querySelector('input[name="answers[name]"]')?.getAttribute("value")).toBe("too-many");

    const down = await postPlain(plainBody({ "answers[name]": "server-error" }));
    expect(down.status).toBe(503);
    expect(down.headers.get("cache-control")).toBe("no-store");
    expect(down.headers.get("cache-tag")).toBeNull();
    expect(down.headers.get("x-content-type-options")).toBe("nosniff");
    expect(down.headers.get("referrer-policy")).toBe("strict-origin-when-cross-origin");
    const downDoc = docOf(await down.text());
    expect(downDoc.querySelector(".aronia-form-notice")?.textContent).toBe("Something went wrong. Your answers are still here. Please try again.");
    expect(downDoc.querySelector('input[name="answers[name]"]')?.getAttribute("value")).toBe("server-error");
  });

  it("draws a form's sent message after a 303 only with the cookie and parameter, and marks the cookie Secure behind a TLS proxy", async () => {
    const sent = await postPlain(plainBody({ "answers[name]": "Sent Ada", "answers[email]": "sent@example.com" }));
    expect(sent.status).toBe(303);
    expect(sent.headers.get("cache-control")).toBe("no-store");
    const location = sent.headers.get("location")!;
    expect(location).toMatch(/^\/contact\?aronia_form=[0-9a-f]{32}$/);
    const cookie = sent.headers.get("set-cookie")!;
    expect(cookie).toBe(`aronia_form_sent=${FORM_ID}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax`);
    const securedProxy = await postPlain(plainBody({ "answers[name]": "Proxy Ada", "answers[email]": "proxy@example.com" }), { "X-Forwarded-Proto": "https" });
    expect(securedProxy.headers.get("set-cookie")).toBe(`aronia_form_sent=${FORM_ID}:0; Max-Age=60; Path=/; HttpOnly; SameSite=Lax; Secure`);

    const sentPage = await get(location, { headers: { Cookie: cookie } });
    expect(sentPage.status).toBe(200);
    expect(sentPage.headers.get("cache-control")).toBe("no-store");
    expect(sentPage.headers.get("x-aronia-cache")).toBeNull();
    expect(sentPage.headers.get("cache-tag")).toBeNull();
    const sentDoc = docOf(await sentPage.text());
    expect(sentDoc.querySelector(".aronia-form-sent")?.textContent).toBe("Thank you for your message.");
    expect([sentDoc.querySelector(".aronia-form-sent")?.getAttribute("role"), sentDoc.querySelector(".aronia-form-sent")?.getAttribute("tabindex"), sentDoc.querySelector(".aronia-form-sent")?.hasAttribute("autofocus")]).toEqual(["status", "-1", true]);
    expect(sentDoc.querySelector("form[data-aronia-form]")).toBeNull();

    const cookieOnly = await get("/contact", { headers: { Cookie: cookie } });
    expect(cookieOnly.headers.get("cache-control")).toBe("no-store");
    expect(cookieOnly.headers.get("cache-tag")).toBeNull();
    expect(await cookieOnly.text()).not.toContain('class="aronia-form-sent"');
    const paramOnly = await get(location);
    expect(paramOnly.headers.get("cache-control")).toBe("no-store");
    expect(paramOnly.headers.get("cache-tag")).toBeNull();
    expect(await paramOnly.text()).not.toContain('class="aronia-form-sent"');
    const fresh = await get("/contact");
    expect(fresh.headers.get("x-aronia-cache")).toBe("hit");
    expect(await fresh.text()).not.toContain('class="aronia-form-sent"');
  });

  it("never follows a success page on another host", async () => {
    const json = await postJson(jsonBody({ name: "evil-page", email: "ada@example.com" }));
    expect(json.status).toBe(200);
    expect(await json.json()).toEqual({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
    const plain = await postPlain(plainBody({ "answers[name]": "evil-page" }));
    expect(plain.status).toBe(303);
    expect(plain.headers.get("location")).toMatch(/^\/contact\?aronia_form=/);
    expect(plain.headers.get("location")).not.toContain("evil.example.net");
    const good = await postPlain(plainBody({ "answers[name]": "success-page" }));
    expect([good.status, good.headers.get("location"), good.headers.get("set-cookie")]).toEqual([303, "/thanks", null]);
  });

  it("sends nothing when a preview can't be checked", async () => {
    cms.previewStatus = 503;
    const answer = await postJson(jsonBody(), { Cookie: `aronia_preview=${PREVIEW_TOKEN}` });
    expect(answer.status).toBe(503);
    expect(answer.headers.get("cache-control")).toBe("no-store");
    expect(cms.submissions).toHaveLength(0);
  });

  it("renders two form posts at the same time as their own pages, answers and errors", async () => {
    cms.submitHandler = async (_request, body) => {
      const answers = (body["answers"] ?? {}) as Record<string, string>;
      const name = answers["name"] ?? "";
      if (name === "Concurrent A") await new Promise((resolve) => setTimeout(resolve, 80));
      return Response.json({ status: "problems", problems: { email: `${name} is wrong.` } }, { status: 422 });
    };
    const [a, b] = await Promise.all([
      postPlain(plainBody({ "answers[name]": "Concurrent A", "answers[email]": "a@example.com" })),
      postPlain(plainBody({ "answers[name]": "Concurrent B", "answers[email]": "b@example.com" })),
    ]);
    expect([a.status, b.status]).toEqual([422, 422]);
    const [aText, bText] = [await a.text(), await b.text()];
    expect(aText).toContain("Concurrent A is wrong.");
    expect(aText).toContain('value="Concurrent A"');
    expect(aText).not.toContain("Concurrent B");
    expect(bText).toContain("Concurrent B is wrong.");
    expect(bText).toContain('value="Concurrent B"');
    expect(bText).not.toContain("Concurrent A");
  });

  it("sends the middleware's site option to the CMS", async () => {
    const second = await startBuiltServer(join(root, "dist/server/entry.mjs"), {
      CMS_ADDRESS: cmsUrl,
      ARONIA_FORMS_TOKEN: "ars_fixture_token",
      ARONIA_SITE: "docs",
      PORT: String(await freePort()),
    });
    try {
      const address = `http://localhost:${new URL(second.site).port}`;
      const answer = await fetch(`${address}/__aronia/form`, {
        method: "POST",
        headers: { "Content-Type": "application/json", Accept: "application/json", Origin: address, "Sec-Fetch-Site": "same-origin" },
        body: jsonBody(),
      });
      expect(answer.status).toBe(200);
      expect(cms.submissions.at(-1)?.body["site"]).toBe("docs");
    } finally {
      second.child.kill();
    }
  });

  it("draws Norwegian visitor messages for a Norwegian locale", async () => {
    const answer = await postPlain(plainBody({ "answers[email]": "bad" }, { locale: "nb", page: "/norwegian" }));
    expect(answer.status).toBe(422);
    const doc = docOf(await answer.text());
    expect(doc.querySelector(".aronia-form-required")?.textContent).toBe("Må fylles ut");
    expect(doc.querySelector(".aronia-form-errors p")?.textContent).toBe("Det er feil i svarene dine.");
  });
});

describe("the forms fixture site in a browser", () => {
  let browser: Browser;
  const axeSource = readFileSync(join(dirname(require.resolve("axe-core/package.json")), "axe.min.js"), "utf8");

  function executable(): string | undefined {
    // An empty XDG_CACHE_HOME is unset, as in the shell: the gate installs Chromium under
    // ${XDG_CACHE_HOME:-$HOME/.cache}/aronia/playwright/browsers.
    const cacheHome = process.env["XDG_CACHE_HOME"] || join(homedir(), ".cache");
    const roots = [
      process.env["PLAYWRIGHT_BROWSERS_PATH"],
      join(cacheHome, "aronia", "playwright", "browsers"),
      join(homedir(), ".cache", "aronia", "playwright", "browsers"),
      join(homedir(), ".cache", "ms-playwright"),
      join(cacheHome, "ms-playwright"),
    ].filter((value): value is string => typeof value === "string" && value.length > 0);
    for (const dir of roots) {
      if (!existsSync(dir)) continue;
      for (const shell of readdirSync(dir).filter((name) => name.startsWith("chromium_headless_shell-")).sort().reverse()) {
        const file = join(dir, shell, "chrome-headless-shell-linux64", "chrome-headless-shell");
        if (existsSync(file)) return file;
      }
      for (const chrome of readdirSync(dir).filter((name) => name.startsWith("chromium-")).sort().reverse()) {
        const file = join(dir, chrome, "chrome-linux64", "chrome");
        if (existsSync(file)) return file;
      }
    }
    return undefined;
  }

  beforeAll(async () => {
    const { chromium } = await import("playwright-core");
    const path = executable();
    browser = await chromium.launch(path === undefined ? {} : { executablePath: path });
  }, 60_000);

  afterAll(async () => {
    await browser?.close();
  });

  async function open(options: BrowserContextOptions = {}) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 }, locale: "en-US", ...options });
    const errors: string[] = [];
    await context.exposeBinding("aroniaViolation", (_source, text: string) => {
      errors.push(`CSP: ${text}`);
    });
    await context.addInitScript(() => {
      document.addEventListener("securitypolicyviolation", (event) => {
        (window as unknown as { aroniaViolation(text: string): void }).aroniaViolation(`${event.violatedDirective} ${event.blockedURI} on ${location.pathname}`);
      });
    });
    const page = await context.newPage();
    page.on("console", (message) => {
      if (message.type() === "error" && !/status of (422|503)/.test(message.text())) errors.push(`${message.text()} (${message.location().url})`);
    });
    page.on("pageerror", (error) => errors.push(String(error)));
    return { context, page, errors };
  }

  async function axe(page: Page, label: string): Promise<void> {
    const found = await page.evaluate(async (source) => {
      const window = globalThis as unknown as { axe?: { run(document: Document, options: unknown): Promise<{ violations: { impact: string; id: string; help: string; nodes: { target: string[] }[] }[] }> } };
      if (!window.axe) (0, eval)(source);
      const run = await window.axe!.run(document, { iframes: false, resultTypes: ["violations"] });
      return run.violations.map((violation) => `${violation.impact} ${violation.id}: ${violation.help} (${violation.nodes.slice(0, 4).map((node) => node.target.join(" ")).join(", ")})`);
    }, axeSource);
    expect(found.filter((violation) => /^(serious|critical) /.test(violation)), `axe on ${label}`).toEqual([]);
  }

  async function fill(page: Page, { name = "Ada", email = "not an email", topic = true }: { name?: string; email?: string; topic?: boolean } = {}): Promise<void> {
    await page.locator('input[name="answers[name]"]').fill(name);
    await page.locator('input[name="answers[email]"]').fill(email);
    if (topic) await page.getByLabel("An order").check();
    await page.getByLabel("I agree that you may contact me by email.").check();
  }

  const textOf = async (locator: Locator): Promise<string> => ((await locator.textContent()) ?? "").replace(/\s+/g, " ").trim();

  it("shows an error in place, sends in place, keeps the cached page clean and passes axe", async () => {
    cms.requireTopic = true;
    // The page is in the page cache before the browser asks for it.
    const warm = await get("/contact");
    expect(warm.status).toBe(200);
    expect((await get("/contact")).headers.get("x-aronia-cache")).toBe("hit");

    const tab = await open();
    await tab.page.goto(`${site}/contact`, { waitUntil: "networkidle" });
    await axe(tab.page, "contact form");
    await tab.page.screenshot({ path: join(shots, "forms-empty.png"), fullPage: true });
    await fill(tab.page, { topic: false });
    await tab.page.getByRole("button", { name: "Send" }).click();
    const summary = tab.page.locator(".aronia-form-errors");
    await summary.waitFor({ timeout: 15_000 });
    expect(new URL(tab.page.url()).pathname).toBe("/contact");
    expect(await textOf(summary)).toContain("There are problems with your answers.");
    expect(await tab.page.locator('input[name="answers[email]"]').inputValue()).toBe("not an email");
    expect(await tab.page.locator('input[name="answers[email]"]').getAttribute("aria-invalid")).toBe("true");
    expect(await tab.page.locator('input[name="answers[name]"]').getAttribute("aria-invalid")).toBeNull();
    expect(await tab.page.getByRole("radiogroup").getAttribute("aria-invalid")).toBe("true");
    expect(await tab.page.evaluate(() => document.activeElement?.classList.contains("aronia-form-errors"))).toBe(true);
    await axe(tab.page, "contact form with errors");
    await tab.page.screenshot({ path: join(shots, "forms-error.png"), fullPage: true });

    await tab.page.getByLabel("An order").check();
    await tab.page.locator('input[name="answers[email]"]').fill("ada@example.com");
    await tab.page.getByRole("button", { name: "Send" }).click();
    const sent = tab.page.locator(".aronia-form-sent");
    await sent.waitFor({ timeout: 15_000 });
    expect(await textOf(sent)).toContain("Thank you for your message.");
    expect(new URL(tab.page.url()).pathname).toBe("/contact");
    expect(await tab.page.locator(".aronia-form-errors").count()).toBe(0);
    await axe(tab.page, "contact form sent");
    await tab.page.screenshot({ path: join(shots, "forms-sent.png"), fullPage: true });
    expect(tab.errors).toEqual([]);
    const after = await get("/contact");
    expect(after.headers.get("x-aronia-cache")).toBe("hit");
    const afterText = await after.text();
    expect(afterText).not.toContain('class="aronia-form-sent"');
    expect(afterText).not.toContain("Ada");
    expect(cms.submissions.at(-1)?.body["answers"]).toMatchObject({ name: "Ada", email: "ada@example.com", topic: "order", agree: "true" });
    await tab.context.close();
  }, 120_000);

  it("without JavaScript draws the posted page with 422 and then the sent message after a 303", async () => {
    const tab = await open({ javaScriptEnabled: false });
    const page = tab.page;
    await page.goto(`${site}/contact`);
    await fill(page, { name: "Plain Ada", email: "not an email" });
    const [invalid] = await Promise.all([page.waitForNavigation(), page.getByRole("button", { name: "Send" }).click()]);
    expect(invalid?.status()).toBe(422);
    expect(invalid?.headers()["cache-control"]).toBe("no-store");
    expect(invalid?.headers()["cache-tag"]).toBeUndefined();
    expect(invalid?.headers()["x-aronia-cache"]).toBeUndefined();
    expect(await textOf(page.locator("h1"))).toBe("Contact us");
    expect(await page.locator('input[name="page"]').inputValue()).toBe("/contact");
    expect(await textOf(page.locator(".aronia-form-errors"))).toContain("There are problems with your answers.");
    expect(await page.locator('input[name="answers[name]"]').inputValue()).toBe("Plain Ada");
    expect(await page.locator('input[name="answers[email]"]').inputValue()).toBe("not an email");
    expect(await page.evaluate(() => document.activeElement?.classList.contains("aronia-form-errors"))).toBe(true);
    await page.screenshot({ path: join(shots, "forms-error-no-js.png"), fullPage: true });

    await page.locator('input[name="answers[email]"]').fill("plain@example.com");
    const [sentReply] = await Promise.all([page.waitForNavigation(), page.getByRole("button", { name: "Send" }).click()]);
    expect(new URL(page.url()).pathname).toBe("/contact");
    expect(new URL(page.url()).searchParams.has("aronia_form")).toBe(true);
    expect(sentReply?.headers()["cache-control"]).toBe("no-store");
    expect(sentReply?.headers()["x-aronia-cache"]).toBeUndefined();
    expect(await textOf(page.locator(".aronia-form-sent"))).toContain("Thank you for your message.");
    await page.screenshot({ path: join(shots, "forms-sent-no-js.png"), fullPage: true });
    expect(tab.errors).toEqual([]);

    const fresh = await get("/contact");
    expect(fresh.headers.get("x-aronia-cache")).toBe("hit");
    expect(await fresh.text()).not.toContain('class="aronia-form-sent"');
    await tab.context.close();
  }, 120_000);

  it("keeps the errors and answers when a form is sent before the page's scripts ran", async () => {
    const tab = await open();
    let blocked = true;
    await tab.page.route(/\.js(\?|$)/, (route) => (blocked ? route.abort() : route.continue()));
    await tab.page.goto(`${site}/contact`);
    await fill(tab.page, { name: "Early Ada", email: "not an email" });
    blocked = false;
    tab.errors.length = 0;
    const [reply] = await Promise.all([tab.page.waitForNavigation({ waitUntil: "networkidle" }), tab.page.getByRole("button", { name: "Send" }).click()]);
    expect(reply?.status()).toBe(422);
    await tab.page.waitForFunction(() => document.documentElement.dataset.aroniaFormsListening === "true", undefined, { timeout: 15_000 });
    expect(new URL(tab.page.url()).pathname).toBe("/contact");
    expect(await tab.page.locator(".aronia-form-errors").count()).toBe(1);
    expect(await tab.page.locator('input[name="answers[name]"]').inputValue()).toBe("Early Ada");
    expect(tab.errors).toEqual([]);
    await tab.context.close();
  }, 120_000);

  it("puts the posted form's page in the address when another form comes first on the page", async () => {
    const tab = await open();
    let blocked = true;
    await tab.page.route(/\.js(\?|$)/, (route) => (blocked ? route.abort() : route.continue()));
    await tab.page.goto(`${site}/two-pages`);
    blocked = false;
    const second = tab.page.locator("#second");
    await second.locator('input[name="answers[name]"]').fill("Second Ada");
    await second.locator('input[name="answers[email]"]').fill("bad");
    const [reply] = await Promise.all([tab.page.waitForNavigation({ waitUntil: "networkidle" }), second.getByRole("button", { name: "Send" }).click()]);
    expect(reply?.status()).toBe(422);
    await tab.page.waitForFunction(() => document.documentElement.dataset.aroniaFormsListening === "true", undefined, { timeout: 15_000 });
    expect(new URL(tab.page.url()).pathname).toBe("/two-pages");
    await tab.context.close();
  }, 120_000);

  it("in preview says so, sends with the preview token and shows the message", async () => {
    const tab = await open();
    await tab.page.goto(`${site}/__aronia/preview?path=%2Fcontact#token=${PREVIEW_TOKEN}`);
    await tab.page.waitForURL((url) => url.pathname === "/contact", { timeout: 15_000 });
    const note = tab.page.locator(".aronia-form-preview");
    await note.waitFor({ timeout: 15_000 });
    expect(await textOf(note)).toBe("Preview: nothing is sent or stored.");
    await fill(tab.page, { name: "Preview Ada", email: "preview@example.com" });
    await tab.page.getByRole("button", { name: "Send" }).click();
    await tab.page.locator(".aronia-form-sent").waitFor({ timeout: 15_000 });
    expect(cms.submissions.at(-1)?.body["previewToken"]).toBe(PREVIEW_TOKEN);
    expect(tab.errors).toEqual([]);
    await tab.context.close();
  }, 120_000);

  it("sends a site's own whole form markup with the shared script", async () => {
    const tab = await open();
    await tab.page.goto(`${site}/whole`, { waitUntil: "networkidle" });
    await tab.page.locator('input[name="answers[name]"]').fill("Whole Ada");
    await tab.page.getByRole("button", { name: "Send" }).click();
    await tab.page.locator(".aronia-form-sent").waitFor({ timeout: 15_000 });
    expect(cms.submissions.at(-1)?.body["answers"]).toMatchObject({ name: "Whole Ada", topic: "order", agree: "true" });
    expect(tab.errors).toEqual([]);
    await tab.context.close();
  }, 120_000);

  it("with the CMS stopped, keeps the cached page and asks the visitor to try again, with and without JavaScript", async () => {
    expect((await get("/contact")).headers.get("x-aronia-cache")).toBe("hit");
    cms.down = true;
    const withJs = await open();
    await withJs.page.goto(`${site}/contact`, { waitUntil: "networkidle" });
    await fill(withJs.page, { name: "Offline Ada", email: "offline@example.com" });
    await withJs.page.getByRole("button", { name: "Send" }).click();
    const notice = withJs.page.locator(".aronia-form-notice");
    await notice.waitFor({ timeout: 20_000 });
    expect(await textOf(notice)).toBe("Something went wrong. Your answers are still here. Please try again.");
    expect(await withJs.page.locator('input[name="answers[name]"]').inputValue()).toBe("Offline Ada");
    expect(await withJs.page.locator('input[name="answers[email]"]').inputValue()).toBe("offline@example.com");
    expect(withJs.errors).toEqual([]);
    await withJs.context.close();

    const noJs = await open({ javaScriptEnabled: false });
    await noJs.page.goto(`${site}/contact`);
    await fill(noJs.page, { name: "Offline Plain Ada", email: "offline@example.com" });
    const [reply] = await Promise.all([noJs.page.waitForNavigation(), noJs.page.getByRole("button", { name: "Send" }).click()]);
    expect(reply?.status()).toBe(503);
    expect(reply?.headers()["cache-control"]).toBe("no-store");
    expect(await noJs.page.locator("body").innerText()).not.toContain("Offline Plain Ada");
    await noJs.context.close();
    cms.down = false;
  }, 120_000);
});
