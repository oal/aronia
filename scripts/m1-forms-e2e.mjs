// The sample's contact form on the TanStack Start front end (samples/web), run by scripts/e2e-m1.sh:
//
//   node scripts/m1-forms-e2e.mjs forms        the cached page, with JavaScript (an error, sending, keyboard) and without it (422, then 303)
//   node scripts/m1-forms-e2e.mjs preview      in preview: the note, a send that stores nothing
//   node scripts/m1-forms-e2e.mjs forms-down   with the CMS stopped: 503 and the try-again notice, answers kept with JavaScript
//
// Needs E2E_WEB (the front end), E2E_PLAYWRIGHT (the folder with playwright-core), and E2E_SHOTS for the pictures.
// E2E_PREVIEW_TOKEN is the preview token of the preview flow.
import { mkdirSync } from "node:fs";
import { createRequire } from "node:module";
import { gotoQuiet, quiet, trackNetwork } from "./quiet.mjs";

const env = (name, fallback) => process.env[name] ?? fallback;
const WEB = env("E2E_WEB", "http://127.0.0.1:3192");
const SHOTS = env("E2E_SHOTS", "artifacts/e2e-m1/shots");
const CONTACT = "/contact";
const require = createRequire(env("E2E_PLAYWRIGHT", `${process.env.HOME}/.cache/aronia/playwright`) + "/node_modules/");
const { chromium } = require("playwright-core");
const { source: axeSource } = createRequire(new URL("../packages/admin/package.json", import.meta.url))("axe-core");

mkdirSync(SHOTS, { recursive: true });
const ok = (text) => console.log(`  ok: ${text}`);
const fail = (text) => {
  throw new Error(text);
};
const expect = (condition, text) => condition || fail(text);

/** Fetches a path without following a redirect. */
async function get(base, path) {
  const response = await fetch(base + path, { redirect: "manual" });
  return { status: response.status, headers: response.headers, body: await response.text() };
}

async function open(options = {}) {
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, colorScheme: "light", locale: "en-US", ...options });
  const errors = [];
  await context.exposeBinding("aroniaViolation", (_, text) => errors.push(`CSP: ${text}`));
  await context.addInitScript(() => document.addEventListener("securitypolicyviolation", (e) => window.aroniaViolation(`${e.violatedDirective} ${e.blockedURI} on ${location.pathname}`)));
  const page = await context.newPage();
  page.on("console", (m) => m.type() === "error" && !/status of (422|503)/.test(m.text()) && errors.push(`${m.text()} (${m.location().url})`));
  page.on("pageerror", (e) => errors.push(String(e)));
  return { context, page, errors };
}

async function axe(page, label) {
  const found = await page.evaluate(async (source) => {
    if (!window.axe) (0, eval)(source);
    const run = await window.axe.run(document, { iframes: false, resultTypes: ["violations"] });
    return run.violations.map((v) => `${v.impact} ${v.id}: ${v.help} (${v.nodes.slice(0, 4).map((n) => n.target.join(" ")).join(", ")})`);
  }, axeSource);
  const serious = found.filter((v) => /^(serious|critical) /.test(v));
  expect(serious.length === 0, `axe on ${label}: ${serious.join(" | ")}`);
  for (const note of found) console.log(`  note: axe on ${label}: ${note}`);
}

const textOf = async (locator) => ((await locator.textContent()) ?? "").replace(/\s+/g, " ").trim();
const pathOf = (url) => new URL(url).pathname;

const browser = await chromium.launch();
try {
  const mode = process.argv[2];
  if (mode === "forms") await forms();
  else if (mode === "preview") await preview();
  else if (mode === "forms-down") await formsDown();
  else fail(`no flow ${mode}`);
} finally {
  await browser.close();
}

async function fill(page, { name = "Ada", email = "ada@example.com", message = "Hello from the browser.", groups = true } = {}) {
  await page.locator('input[name="answers[name]"]').fill(name);
  await page.locator('input[name="answers[email]"]').fill(email);
  if (groups) {
    await page.getByLabel("An order").check();
    await page.getByLabel("Clothing").check();
  }
  await page.locator('textarea[name="answers[message]"]').fill(message);
  if (groups) await page.getByLabel("I agree that you may contact me by email.").check();
}

async function forms() {
  // The page with the form is kept in the page cache, with no answers and no message in it.
  const first = await get(WEB, CONTACT);
  expect(first.status === 200 && first.body.includes("data-aronia-form"), `${CONTACT} has no form`);
  expect(!first.body.includes('class="aronia-form-errors"') && !first.body.includes('class="aronia-form-sent"'), "the form page holds an answer or a message");
  const cached = await get(WEB, CONTACT);
  expect(cached.headers.get("x-aronia-cache") === "hit", `${CONTACT} is not kept in the page cache (${cached.headers.get("x-aronia-cache")})`);
  expect(!cached.body.includes('class="aronia-form-errors"') && !cached.body.includes('class="aronia-form-sent"'), "the cached page holds an answer or a message");
  ok("the contact form's page is kept in the page cache, with no answers or message in it");

  // With JavaScript: an error in place, then the message in place, and the cached page unchanged.
  const tab = await open();
  await gotoQuiet(tab.page, WEB + CONTACT);
  await axe(tab.page, "contact form");
  await tab.page.screenshot({ path: `${SHOTS}/forms-empty.png`, fullPage: true });
  await fill(tab.page, { email: "not an email", groups: false });
  await tab.page.getByRole("button", { name: "Send" }).click();
  const summary = tab.page.locator(".aronia-form-errors");
  await summary.waitFor({ timeout: 15_000 });
  expect(pathOf(tab.page.url()) === CONTACT, `sending an invalid form navigated to ${tab.page.url()}`);
  expect((await textOf(summary)).includes("There are problems with your answers."), `the summary says ${await textOf(summary)}`);
  expect((await tab.page.locator('input[name="answers[email]"]').inputValue()) === "not an email", "the invalid answer was lost");
  expect((await tab.page.locator('input[name="answers[email]"]').getAttribute("aria-invalid")) === "true", "the email field is not marked invalid");
  expect((await tab.page.locator('input[name="answers[name]"]').getAttribute("aria-invalid")) === null, "the name field is marked invalid");
  expect((await tab.page.getByRole("radiogroup").getAttribute("aria-invalid")) === "true", "the one-choice group is not marked invalid");
  expect(await tab.page.evaluate(() => document.activeElement?.classList.contains("aronia-form-errors")), "the error summary did not take focus");
  await axe(tab.page, "contact form with errors");
  await tab.page.screenshot({ path: `${SHOTS}/forms-error.png`, fullPage: true });
  await tab.page.getByLabel("An order").check();
  await tab.page.getByLabel("Clothing").check();
  await tab.page.getByLabel("I agree that you may contact me by email.").check();
  await tab.page.locator('input[name="answers[email]"]').fill("ada@example.com");
  await tab.page.getByRole("button", { name: "Send" }).click();
  const sent = tab.page.locator(".aronia-form-sent");
  await sent.waitFor({ timeout: 15_000 });
  expect((await textOf(sent)).includes("Thank you for your message."), `the sent message says ${await textOf(sent)}`);
  expect(pathOf(tab.page.url()) === CONTACT, `sending navigated to ${tab.page.url()}`);
  expect((await tab.page.locator(".aronia-form-errors").count()) === 0, "the error summary stayed after sending");
  await tab.page.screenshot({ path: `${SHOTS}/forms-sent.png`, fullPage: true });
  const after = await get(WEB, CONTACT);
  expect(after.headers.get("x-aronia-cache") === "hit" && !after.body.includes('class="aronia-form-sent"') && !after.body.includes("Browser Ada"), "the sent message reached the cached page or another visitor");
  expect(tab.errors.length === 0, `the page logged ${tab.errors.join(" | ")}`);
  ok("with JavaScript the error shows in place and the form sends without loading the page again; the cached page is unchanged");
  await tab.context.close();

  // Keyboard only: Tab to each field, type, Tab to the button, Enter.
  const keys = await open();
  await gotoQuiet(keys.page, WEB + CONTACT);
  const focused = () => keys.page.evaluate(() => ({
    name: document.activeElement?.getAttribute("name") ?? null,
    tag: document.activeElement?.tagName ?? null,
    type: document.activeElement?.getAttribute("type") ?? null,
  }));
  const tabTo = async (test) => {
    for (let i = 0; i < 30; i++) {
      await keys.page.keyboard.press("Tab");
      if (test(await focused())) return true;
    }
    return false;
  };
  expect(await tabTo((at) => at.name === "answers[name]"), "Tab never reached the name field");
  await keys.page.keyboard.type("Keyboard Ada");
  expect(await tabTo((at) => at.name === "answers[email]"), "Tab never reached the email field");
  await keys.page.keyboard.type("keyboard@example.com");
  expect(await tabTo((at) => at.name === "answers[topic]"), "Tab never reached the one-choice group");
  await keys.page.keyboard.press("Space");
  expect(await tabTo((at) => at.name === "answers[products]"), "Tab never reached the several-choices group");
  await keys.page.keyboard.press("Space");
  expect(await tabTo((at) => at.name === "answers[message]"), "Tab never reached the message field");
  await keys.page.keyboard.type("Typed with the keyboard.");
  expect(await tabTo((at) => at.name === "answers[agree]"), "Tab never reached the checkbox");
  await keys.page.keyboard.press("Space");
  expect(await tabTo((at) => at.tag === "BUTTON" && at.type === "submit"), "Tab never reached the send button");
  await keys.page.keyboard.press("Enter");
  await keys.page.locator(".aronia-form-sent").waitFor({ timeout: 15_000 });
  expect((await textOf(keys.page.locator(".aronia-form-sent"))).includes("Thank you for your message."), "the keyboard-only send did not show the message");
  expect(keys.errors.length === 0, `the keyboard pass logged ${keys.errors.join(" | ")}`);
  ok("a keyboard-only pass reaches and sends the form");
  await keys.context.close();

  // Without JavaScript: the posted page again with 422, the errors and the answers; then a 303 to the page with the message.
  const plain = await open({ javaScriptEnabled: false });
  const plainPage = plain.page;
  await plainPage.goto(WEB + CONTACT);
  await fill(plainPage, { name: "Plain Ada", email: "not an email", message: "Without JavaScript.", groups: false });
  const [invalidReply] = await Promise.all([plainPage.waitForNavigation(), plainPage.getByRole("button", { name: "Send" }).click()]);
  expect(invalidReply?.status() === 422, `the plain invalid post answered ${invalidReply?.status()}`);
  expect(invalidReply?.headers()["cache-control"] === "no-store", `the plain 422 page is ${invalidReply?.headers()["cache-control"]}`);
  await plainPage.locator(".aronia-form-errors").waitFor({ timeout: 15_000 });
  expect((await textOf(plainPage.locator("h1"))) === "Contact us", `a plain invalid post did not render the form's page: ${plainPage.url()}`);
  expect((await plainPage.locator('form input[name="page"][value="/contact"]').count()) === 1, "the plain page's form has the wrong page");
  expect((await textOf(plainPage.locator(".aronia-form-errors"))).includes("There are problems with your answers."), "the plain form has no error summary");
  expect((await plainPage.locator('input[name="answers[name]"]').inputValue()) === "Plain Ada", "the plain form lost the name");
  expect((await plainPage.locator('input[name="answers[email]"]').inputValue()) === "not an email", "the plain form lost the invalid email");
  expect(await plainPage.evaluate(() => document.activeElement?.classList.contains("aronia-form-errors")), "the summary did not take focus without JavaScript");
  await plainPage.screenshot({ path: `${SHOTS}/forms-error-no-js.png`, fullPage: true });
  await plainPage.getByLabel("An order").check();
  await plainPage.getByLabel("Clothing").check();
  await plainPage.getByLabel("I agree that you may contact me by email.").check();
  await plainPage.locator('input[name="answers[email]"]').fill("plain@example.com");
  const [sentReply] = await Promise.all([plainPage.waitForNavigation(), plainPage.getByRole("button", { name: "Send" }).click()]);
  expect(pathOf(plainPage.url()) === CONTACT, `a plain valid post went to ${plainPage.url()}`);
  expect(new URL(plainPage.url()).searchParams.has("aronia_form"), "the page after the 303 has no aronia_form parameter");
  expect(sentReply?.headers()["cache-control"] === "no-store", `the page after the 303 is ${sentReply?.headers()["cache-control"]}`);
  expect(!sentReply?.headers()["x-aronia-cache"], "the page after the 303 came from the page cache");
  await plainPage.locator(".aronia-form-sent").waitFor({ timeout: 15_000 });
  expect((await textOf(plainPage.locator(".aronia-form-sent"))).includes("Thank you for your message."), "the plain form post did not show the message");
  await plainPage.screenshot({ path: `${SHOTS}/forms-sent-no-js.png`, fullPage: true });
  // A fresh visitor still gets the plain cached form, never the message.
  const fresh = await get(WEB, CONTACT);
  expect(fresh.headers.get("x-aronia-cache") === "hit" && !fresh.body.includes('class="aronia-form-sent"'), "a fresh visitor got the sent page or missed the cache");
  ok("without JavaScript the posted page comes back with 422, its errors and answers, and then the 303 page shows the message");
  await plain.context.close();

  // Sent before the page's scripts ran: the answer's scripts then start on the page's own address and keep what it shows.
  const early = await open();
  let blocked = true;
  await early.page.route(/\.js(\?|$)/, (route) => (blocked ? route.abort() : route.continue()));
  await early.page.goto(WEB + CONTACT);
  await fill(early.page, { name: "Early Ada", email: "not an email", groups: false });
  blocked = false;
  early.errors.length = 0;
  trackNetwork(early.page);
  const [earlyReply] = await Promise.all([early.page.waitForNavigation({ waitUntil: "load" }), early.page.getByRole("button", { name: "Send" }).click()]);
  await quiet(early.page);
  expect(earlyReply?.status() === 422, `the early post answered ${earlyReply?.status()}`);
  await early.page.waitForFunction(() => document.documentElement.dataset.aroniaFormsListening === "true", null, { timeout: 15_000 });
  expect(pathOf(early.page.url()) === CONTACT, `the early post's page is at ${early.page.url()}`);
  expect((await early.page.locator(".aronia-form-errors").count()) === 1, "the error summary went away when the page's scripts started");
  expect((await early.page.locator('input[name="answers[name]"]').inputValue()) === "Early Ada", "the answers went away when the page's scripts started");
  expect(early.errors.length === 0, `the early post's page logged ${early.errors.join(" | ")}`);
  ok("a form sent before the page's scripts ran keeps its errors and answers when they start");
  await early.context.close();
}

async function preview() {
  const token = env("E2E_PREVIEW_TOKEN", "");
  expect(token.length > 0, "E2E_PREVIEW_TOKEN isn't set");
  const tab = await open();
  await tab.page.goto(`${WEB}/__aronia/preview?path=${encodeURIComponent(CONTACT)}#token=${token}`);
  await tab.page.waitForURL((url) => url.pathname === CONTACT, { timeout: 15_000 });
  const note = tab.page.locator(".aronia-form-preview");
  await note.waitFor({ timeout: 15_000 });
  expect((await textOf(note)).includes("Preview: nothing is sent or stored."), `the preview note says ${await textOf(note)}`);
  await axe(tab.page, "contact form in preview");
  await tab.page.screenshot({ path: `${SHOTS}/forms-preview.png`, fullPage: true });
  await fill(tab.page, { name: "Preview Ada", email: "preview@example.com", message: "In preview." });
  await tab.page.getByRole("button", { name: "Send" }).click();
  await tab.page.locator(".aronia-form-sent").waitFor({ timeout: 15_000 });
  expect((await textOf(tab.page.locator(".aronia-form-sent"))).includes("Thank you for your message."), "a preview send did not show the message");
  expect(tab.errors.length === 0, `the preview page logged ${tab.errors.join(" | ")}`);
  ok("in preview the form says so and a send shows the message without storing anything");
  await tab.context.close();
}

async function formsDown() {
  // The page may still come from the page cache while the CMS is stopped; the form itself stays in the browser.
  const cached = await get(WEB, CONTACT);
  expect(cached.status === 200 && cached.body.includes("data-aronia-form"), `${CONTACT} is not served while the CMS is stopped`);
  const tab = await open();
  await gotoQuiet(tab.page, WEB + CONTACT);
  await fill(tab.page, { name: "Offline Ada", email: "offline@example.com", message: "The CMS is stopped." });
  await tab.page.getByRole("button", { name: "Send" }).click();
  const notice = tab.page.locator(".aronia-form-notice");
  await notice.waitFor({ timeout: 20_000 });
  expect((await textOf(notice)).includes("Something went wrong. Your answers are still here. Please try again."), `the notice says ${await textOf(notice)}`);
  expect((await tab.page.locator('input[name="answers[name]"]').inputValue()) === "Offline Ada", "the answers were not kept when the CMS was stopped");
  expect((await tab.page.locator('input[name="answers[email]"]').inputValue()) === "offline@example.com", "the email was not kept when the CMS was stopped");
  await tab.page.screenshot({ path: `${SHOTS}/forms-cms-stopped.png`, fullPage: true });
  expect(tab.errors.length === 0, `the page logged ${tab.errors.join(" | ")}`);
  ok("with the CMS stopped, the script asks the visitor to try again and keeps the answers");
  await tab.context.close();

  // A plain post with the CMS stopped: 503 and no-store; the form can't be read from the stopped CMS to draw it again.
  const plain = await open({ javaScriptEnabled: false });
  const plainPage = plain.page;
  await plainPage.goto(WEB + CONTACT);
  await fill(plainPage, { name: "Offline Plain Ada", email: "offline@example.com", message: "The CMS is stopped, without JavaScript." });
  const [reply] = await Promise.all([plainPage.waitForNavigation(), plainPage.getByRole("button", { name: "Send" }).click()]);
  expect(reply?.status() === 503, `a plain post with the CMS stopped answered ${reply?.status()}`);
  expect(reply?.headers()["cache-control"] === "no-store", `a plain post with the CMS stopped answered ${reply?.headers()["cache-control"]}`);
  const body = await plainPage.locator("body").innerText();
  expect(!body.includes("Offline Plain Ada"), "the answers reached the answer with the CMS stopped");
  await plain.context.close();
  ok("a plain post with the CMS stopped answers 503 no-store and repeats no answer");
}
