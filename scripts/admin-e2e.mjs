#!/usr/bin/env node
// The person's browser for scripts/e2e-admin.sh (M8-C's done-when, and M11-B's shell): headless Chromium (Playwright)
// with its virtual WebAuthn authenticator. A person registers a passkey from an invitation; the host gets realistic
// work (scripts/admin-shots.mjs seed); she opens the approval URL an assistant got from request_review, sees the
// rendered diff, is asked to step up, approves; publishing then works; an edit after the approval shows it dropped;
// People lists and revokes connections, and Settings adds and removes passkeys; the screenshot tour checks every page with
// axe and for CSP violations in both languages and themes; the host's sign-in, invitation and step-up pages and the
// invitation email in their languages; the entry editor (M12-A: autosave, components, an upload, conflicts between two
// browsers and with another person, leases taken over, the problems panel; M12-B: Add locale, translation mode, history
// and Restore, Discard, a conflict marker, working in a changeset, the picker's Create new; M13-A: rich text); sign-out
// from the person's menu.
//
// ARONIA_E2E_ADMIN_SHARD runs one part of that (E2E_PARTS in admin-shots.mjs): the sign-in and seed, then the part's
// flows only. The sign-in story itself (the approval, Settings, sign-out) is one of the flows.
//
//   node scripts/admin-e2e.mjs <playwright dir> <work dir>
//
// It reads E2E_HOST, E2E_INVITATION, E2E_APPROVAL, E2E_CHANGESET, E2E_DEV_TOKEN, E2E_USER_TOKEN, E2E_KARI_TOKEN and
// E2E_STEP_UP_SECONDS from the environment. Screenshots go to <work dir>/shots and the tour's to
// artifacts/admin-shots/m16 (m11-c before M16-B; the host's own pages' and M12-B's to m12-b, M12-B2's to m12-b2, M13-A's to m13-a, M17-A's to m17-a, the entry editor's to m12-a). Exits non-zero on the first failed check.
import { appendFileSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { caller, commentsFlow, crossSiteFlow, editorFlow, endTimesFlow, extensionsFlow, firstClickFlow, formsFlow, fourEyesFlow, hintsFlow, identityShots, keptFlow, m12b2Flow, m12bFlow, m13aFlow, m13bFlow, m14aFlow, m14bFlow, m15aFlow, m15bFlow, m18cFlow, m20dFlow, m21bFlow, m22aFlow, m22bFlow, m22Flow, m23Flow, m24Flow, matchedFlow, multisiteFlow, pageEditFlow, pageFollowsFlow, phoneFlow, redirectsFlow, reviewAgainFlow, seed, sessionToken, statisticsFlow, stageFlow, stegaFlow, tour, editorTour, sectionsTour, weekFlow, writemodeFlow, checkParts, E2E_FLOWS, E2E_PARTS, newsroom, selected } from "./admin-shots.mjs";
import { withoutTips } from "./quiet.mjs";

const [pwDir, work] = process.argv.slice(2);
const env = (name) => process.env[name] ?? fail(`${name} isn't set`);
const host = env("E2E_HOST");
const invitation = env("E2E_INVITATION");
const approval = env("E2E_APPROVAL");
const changeset = env("E2E_CHANGESET");
const devToken = env("E2E_DEV_TOKEN");
const userToken = env("E2E_USER_TOKEN");
const kariToken = env("E2E_KARI_TOKEN");
const stepUpSeconds = Number(env("E2E_STEP_UP_SECONDS"));
const repo = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const tourOut = join(repo, "artifacts/admin-shots/m16");
const editorOut = join(repo, "artifacts/admin-shots/m12-a");
const m12bOut = join(repo, "artifacts/admin-shots/m12-b");
const m12b2Out = join(repo, "artifacts/admin-shots/m12-b2");
const m13aOut = join(repo, "artifacts/admin-shots/m13-a");
const m13bOut = join(repo, "artifacts/admin-shots/m13-b");
const m14aOut = join(repo, "artifacts/admin-shots/m14-a");
const m14bOut = join(repo, "artifacts/admin-shots/m14-b");
const m15aOut = join(repo, "artifacts/admin-shots/m15-a");
const m15bOut = join(repo, "artifacts/admin-shots/m15-b");
const m17aOut = join(repo, "artifacts/admin-shots/m17-a");
const m17bOut = join(repo, "artifacts/admin-shots/m17-b");
const m17cOut = join(repo, "artifacts/admin-shots/m17-c");
const m18cOut = join(repo, "artifacts/admin-shots/m18-c");
const m20dOut = join(repo, "artifacts/admin-shots/m20-d");
const m21bOut = join(repo, "artifacts/admin-shots/m21-b");
const m22aOut = join(repo, "artifacts/admin-shots/m22-a");
const m23Out = join(repo, "artifacts/admin-shots/m23");
const m24Out = join(repo, "artifacts/admin-shots/m24");
const multisiteOut = join(repo, "artifacts/admin-shots/multisite");
const writemodeOut = join(repo, "artifacts/admin-shots/writemode");
const reviewAgainOut = join(repo, "artifacts/admin-shots/review-again");
const stageOut = join(repo, "artifacts/admin-shots/stage");
const keptOut = join(repo, "artifacts/admin-shots/kept");
const matchedOut = join(repo, "artifacts/shots-matched");
const endTimesOut = join(repo, "artifacts/admin-shots/end-times");
const weekOut = join(repo, "artifacts/admin-shots/week");
const extensionsOut = join(repo, "artifacts/admin-shots/extensions");
const commentsOut = join(repo, "artifacts/admin-shots/comments");
const redirectsOut = join(repo, "artifacts/admin-shots/redirects");
const statisticsOut = join(repo, "artifacts/admin-shots/statistics");
const formsOut = join(repo, "artifacts/admin-shots/forms");
const hintsOut = join(repo, "artifacts/admin-shots/hints");
const firstClickOut = join(repo, "artifacts/admin-shots/first-click");
// E2E_PHASE=assistant: M22-B's assistant, after e2e-admin.sh restarts the host with a model (the scripted one, or a real
// one with E2E_ASSISTANT_LIVE=1, whose shots go to m22-b-live).
const assistantLive = process.env.E2E_ASSISTANT_LIVE === "1";
const m22bOut = join(repo, assistantLive ? "artifacts/admin-shots/m22-b-live" : "artifacts/admin-shots/m22-b");
// M22-C's flow (E2E_ONLY=m22): the assistant pointing at the page on the stage, in the same phase.
const m22cOut = join(repo, assistantLive ? "artifacts/admin-shots/m22-c-live" : "artifacts/admin-shots/m22-c");
// The phone flow, also there: the assistant asks it a question.
const phoneOut = join(repo, "artifacts/admin-shots/phone");
// E2E_PHASE=cross-site: only the preview on another site, with the session and article a main pass saved (e2e-admin.sh
// runs it after restarting the host with its preview site on 127.0.0.1). E2E_ONLY=m14a skips the earlier milestones'
// tours and flows (the sign-in, approval, seed and entry editor still run): a quicker loop while working on M14-A
// (E2E_ONLY=m14b, m15a, m15b, m17a, m17b, m17c, m18c, m20d, m21b, m22a, m22b, m22, phone, m23, m24, multisite, writemode, stage, week, kept, end-times, statistics, redirects, extensions, comments and hints likewise). E2E_PHASE=four-eyes: M15-B's four-eyes flow, after e2e-admin.sh restarts the
// host with Aronia:Approvals:FourEyes, with the session and Ola's passkeys the main pass saved.
const phase = process.env.E2E_PHASE ?? "main";
const only = process.env.E2E_ONLY ?? null;
// ARONIA_E2E_ADMIN_SHARD: one part of the run (E2E_PARTS in admin-shots.mjs), on a host and database of its own.
const shard = process.env.ARONIA_E2E_ADMIN_SHARD || null;
const part = new Set(shard ? (E2E_PARTS[shard] ?? []) : []);
const ran = new Set();
/** Whether a flow runs (`selected`). */
const runs = (flow) => {
  if (!Object.hasOwn(E2E_FLOWS, flow)) fail(`${flow} isn't a flow of E2E_FLOWS`);
  const yes = selected(flow, { shard, only });
  if (yes) ran.add(flow);
  return yes;
};
/**
 * Ends a pass: it must have run every flow of its phase that the run takes, and writes them down, for e2e-admin.sh to
 * check that no pass was left out (`--ran`).
 */
const ranAll = (of) => {
  const missing = Object.keys(E2E_FLOWS).filter((f) => (E2E_FLOWS[f].phase ?? "main") === of && selected(f, { shard, only }) && !ran.has(f));
  if (missing.length > 0) fail(`these flows never ran: ${missing.join(", ")}`);
  appendFileSync(join(work, "ran.txt"), [...ran].map((f) => `${f}\n`).join(""));
};
const shots = join(work, "shots");
mkdirSync(shots, { recursive: true });

function fail(message) {
  console.error(`admin-e2e: FAIL: ${message}`);
  process.exit(1);
}
const ok = (message) => console.error(`  ok: ${message}`);
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
await checkParts();
if (shard && !Object.hasOwn(E2E_PARTS, shard)) fail(`there is no part "${shard}" (the parts: ${Object.keys(E2E_PARTS).join(", ")})`);
if (shard && only !== null) fail("ARONIA_E2E_ADMIN_SHARD and E2E_ONLY can't be used together");

async function api(method, path, token, body) {
  const res = await fetch(`${host}/api/authoring/v1/${path}`, {
    method,
    headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await res.text();
  return { status: res.status, json: text ? JSON.parse(text) : null };
}

const { chromium } = await import(pathToFileURL(join(pwDir, "node_modules/playwright-core/index.mjs")).href);
// No font hinting: the same glyphs in every run, so screenshots compare.
const browser = withoutTips(await chromium.launch({ headless: true, args: ["--font-render-hinting=none"] }));
let failed = false;
if (phase === "four-eyes") {
  try {
    const passkeys = JSON.parse(readFileSync(join(work, "ola-passkeys.json"), "utf8"));
    const noraPasskeys = JSON.parse(readFileSync(join(work, "nora-passkeys.json"), "utf8"));
    runs("four-eyes");
    const files = await fourEyesFlow({ browser, host, storageState: join(work, "state-cross-site.json"), out: m15bOut, dev: devToken, passkeys, noraPasskeys });
    writeFileSync(join(work, "shots-four-eyes.txt"), files.join("\n"));
    ranAll("four-eyes");
  } catch (error) {
    failed = true;
    console.error(`admin-e2e: FAIL: ${error?.stack ?? error}`);
  } finally {
    await browser.close();
  }
  process.exit(failed ? 1 : 0);
}
if (phase === "assistant") {
  try {
    const saved = JSON.parse(readFileSync(join(work, "tour.json"), "utf8"));
    const files = [];
    if (runs("m22b")) files.push(...(await m22bFlow({ browser, host, storageState: join(work, "state-cross-site.json"), out: m22bOut, dev: devToken, article: saved.article, live: assistantLive })));
    if (runs("m22")) files.push(...(await m22Flow({ browser, host, storageState: join(work, "state-cross-site.json"), out: m22cOut, dev: devToken, article: saved.article, live: assistantLive })));
    // The admin on a phone, by touch: a writer's jobs, the assistant's question among them.
    if (runs("phone")) files.push(...(await phoneFlow({ browser, host, storageState: join(work, "state-cross-site.json"), out: phoneOut, dev: devToken, passkeys: JSON.parse(readFileSync(join(work, "ola-passkeys.json"), "utf8")) })));
    writeFileSync(join(work, "shots-assistant.txt"), files.join("\n"));
    ranAll("assistant");
  } catch (error) {
    failed = true;
    console.error(`admin-e2e: FAIL: ${error?.stack ?? error}`);
  } finally {
    await browser.close();
  }
  process.exit(failed ? 1 : 0);
}
if (phase === "cross-site") {
  try {
    const saved = JSON.parse(readFileSync(join(work, "tour.json"), "utf8"));
    runs("cross-site");
    const files = await crossSiteFlow({ browser, host, storageState: join(work, "state-cross-site.json"), out: m14aOut, dev: devToken, article: saved.article, previewSite: env("E2E_PREVIEW_SITE") });
    writeFileSync(join(work, "shots-cross-site.txt"), files.join("\n"));
    ranAll("cross-site");
  } catch (error) {
    failed = true;
    console.error(`admin-e2e: FAIL: ${error?.stack ?? error}`);
  } finally {
    await browser.close();
  }
  process.exit(failed ? 1 : 0);
}
try {
  const context = await browser.newContext({ viewport: { width: 1280, height: 1000 } });
  /** The signed-in session for the flows' own contexts, without the panel's tab: each begins as on a first visit. */
  const saveState = async (path) => {
    const kept = await context.storageState();
    for (const origin of kept.origins) origin.localStorage = origin.localStorage.filter((item) => !item.name.startsWith("aronia:panel:"));
    writeFileSync(path, JSON.stringify(kept));
  };
  await context.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener("securitypolicyviolation", (e) => window.__cspViolations.push(`${e.violatedDirective} ${e.blockedURI}`));
  });
  const page = await context.newPage();
  page.on("dialog", (dialog) => void dialog.accept());
  const errors = [];
  // Refusals the page handles (a 403 asking for a step-up, the 401 after signing out) show as failed loads; anything else counts.
  page.on("console", (m) => m.type() === "error" && !m.text().startsWith("Failed to load resource") && errors.push(m.text()));
  page.on("pageerror", (e) => errors.push(String(e)));
  const cdp = await context.newCDPSession(page);
  await cdp.send("WebAuthn.enable", { enableUI: false });
  const authenticator = async () =>
    (
      await cdp.send("WebAuthn.addVirtualAuthenticator", {
        options: { protocol: "ctap2", ctap2Version: "ctap2_1", transport: "internal", hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true },
      })
    ).authenticatorId;
  const first = await authenticator();
  const text = async (selector) => {
    const locator = page.locator(selector).first();
    await locator.waitFor({ timeout: 15_000 });
    return (await locator.textContent()) ?? "";
  };
  const expectText = async (selector, expected) => {
    const deadline = Date.now() + 15_000;
    let seen = "";
    while (Date.now() < deadline) {
      seen = await page.locator(selector).first().textContent({ timeout: 15_000 }).catch(() => "");
      if (seen?.includes(expected)) return;
      await sleep(200);
    }
    await page.screenshot({ path: join(shots, "failure.png"), fullPage: true });
    fail(`${selector} doesn't say "${expected}" (it says "${seen}"); errors: ${errors.join(" | ")}`);
  };
  /** Clicks Approve; follows the step-up page if the host asks for it; waits until the page says it's approved. */
  const approve = async () => {
    await page.getByTestId("compare-approve").and(page.locator(":enabled")).click({ timeout: 15_000 });
    await page.getByTestId("compare-approve-submit").and(page.locator(":enabled")).click({ timeout: 15_000 });
    const outcome = await Promise.race([
      page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 }).then(() => "step-up"),
      page.getByText("Approved. This request is ready to publish").waitFor({ timeout: 15_000 }).then(() => "approved"),
    ]);
    if (outcome === "step-up") {
      await page.screenshot({ path: join(shots, "step-up.png"), fullPage: true });
      await page.getByRole("button", { name: "Confirm with your passkey" }).click();
      await page.waitForURL(new RegExp(`/admin/changesets/${changeset}`), { timeout: 15_000 });
      await page.getByText("Approved. This request is ready to publish").waitFor({ timeout: 15_000 });
    }
    return outcome;
  };

  // 1. Ola registers a passkey from her invitation (the virtual authenticator answers): signed in, stepped up.
  await page.goto(invitation);
  await page.getByRole("button", { name: "Register a passkey" }).click();
  await page.waitForURL(/\/auth\/done/, { timeout: 15_000 });
  const registeredAt = Date.now();
  ok("ola@example.com registered a passkey from her invitation and is signed in");

  // 1b. Realistic work for the shell's pages, written as Ola (her session's token), Kari, and a writing assistant.
  await page.goto(`${host}/admin/`);
  await page.getByTestId("today").waitFor({ timeout: 15_000 });
  if ((await page.evaluate(() => document.documentElement.lang)) !== "en") fail("<html lang> isn't en for an English browser");
  const seeded = await seed({ host, ola: await sessionToken(page), kari: kariToken, dev: devToken });
  // A part without the story only needs what the flows after it see: the sign-in and the seed, and Claude's edit published.
  const story = runs("story");
  if (shard === null) ran.add("story");
  let olaPasskeys;
  let second;
  if (story) {
    await page.reload();
    await expectText('[data-testid="today-section-waiting"]', "Autumn newsletter");
    await expectText('[data-testid="today-section-writing"]', "Planning a spring garden");
    await expectText('[data-testid="today-section-progress"]', "Writing assistant");
    ok("signing in lands on the site's first page with Today beside it: the review, the person's edits and the agent's changeset show");

    // 2. The approval URL Claude got: the review page with the rendered diff.
    const title = (await api("GET", `changesets/${changeset}`, devToken)).json.title;
    await page.goto(approval);
    await expectText("h1", title);
    await expectText('[data-field="heading"] .side-after', "Welcome from Claude");
    await expectText('[data-field="heading"] .side-before', "Welcome");
    await expectText('[data-field="body"] .rich-diff .block-added', "drafted by an assistant");
    if ((await text('[data-field="body"] .rich-diff .block-added strong')) !== "words") fail("the Markdown's bold isn't rendered as rich text");
    await expectText('[data-field="body"] .rich-diff .block-removed', "The old text.");
    await expectText('[data-testid="state"]', "In review");
    await expectText(".history", "Requested approval");
    await page.screenshot({ path: join(shots, "review.png"), fullPage: true });
    ok("the approval page shows the diff: the heading before and after, the body rendered with the removed and added blocks marked");

    // 3. Publishing needs a person's approval first.
    const early = await api("POST", `changesets/${changeset}/publish`, userToken, {});
    if (early.status !== 403 || early.json?.reason !== "approvalRequired") fail(`publishing before the approval answered ${early.status} ${JSON.stringify(early.json)}`);
    ok("publishing before the approval is refused (approvalRequired)");

    // 4. Approve: the passkey sign-in is older than the step-up window now, so the host asks to step up first.
    const wait = registeredAt + (stepUpSeconds + 1) * 1000 - Date.now();
    if (wait > 0) await sleep(wait);
    if ((await approve()) !== "step-up") fail("approving didn't ask for a step-up after the window");
    await expectText('[data-testid="state"]', "Approved");
    ok("asked to step up, Ola confirmed with her passkey and the page approved the changeset on its return");

    // 5. An edit after the approval drops it: the page, read again, says so.
    const read = await api("GET", `changesets/${changeset}`, devToken);
    const entry = read.json.entries[0].id;
    const edit = await api("PATCH", `entries/${entry}`, devToken, { changeset, locale: "en", set: { heading: "Welcome from Claude, edited" } });
    if (edit.status !== 200) fail(`the edit answered ${edit.status} ${JSON.stringify(edit.json)}`);
    await page.reload();
    await expectText('[data-testid="state"]', "In review");
    await expectText(".badge-stale", "Approval invalidated by newer edits");
    await expectText(".history", "Approval cleared (content changed)");
    await expectText('[data-field="heading"] .side-after', "Welcome from Claude, edited");
    await page.screenshot({ path: join(shots, "dropped.png"), fullPage: true });
    const stale = await api("POST", `changesets/${changeset}/publish`, userToken, {});
    if (stale.status !== 409 || stale.json?.reason !== "approvalStale") fail(`publishing after the edit answered ${stale.status} ${JSON.stringify(stale.json)}`);
    ok("the edit dropped the approval: the page shows it in review with the approval dropped; publishing says the approval is stale");

    // 6. Approved again as it is now, the changeset publishes.
    await approve();
    const published = await api("POST", `changesets/${changeset}/publish`, userToken, {});
    if (published.status !== 200 || published.json?.changeset?.state !== "published") fail(`publishing answered ${published.status} ${JSON.stringify(published.json)}`);
    const live = await (await fetch(`${host}/api/query/v1/sites/main/resolve?path=/`)).json();
    if (live.entry?.fields?.heading !== "Welcome from Claude, edited") fail(`the Query API serves ${JSON.stringify(live.entry?.fields?.heading)}`);
    ok("approved again, the changeset published; the Query API serves it");

    // 7. Connections: everyone's (Ola is an admin), and revoking Claude's.
    await page.goto(`${host}/admin/people/connections`);
    await expectText("table.list", "Claude");
    await page.screenshot({ path: join(shots, "connections.png"), fullPage: true });
    await page.getByRole("button", { name: "Revoke Claude" }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Revoke" }).click();
    await expectText("main", "No active connections.");
    ok("People's connected apps listed Claude's connection and revoked it");

    // 8. Passkeys: add one (a second authenticator, as on a phone) within a fresh step-up, then remove it once that is too old.
    await page.goto(`${host}/auth/step-up?return=${encodeURIComponent("/admin/settings/passkeys")}`);
    await page.getByRole("button", { name: "Confirm with your passkey" }).click();
    await page.waitForURL(/\/admin\/settings\/passkeys/, { timeout: 15_000 });
    const steppedUpAt = Date.now();
    await page.locator(".passkey").first().waitFor({ timeout: 15_000 });
    if ((await page.locator(".passkey").count()) !== 1) fail("the passkeys page doesn't list Ola's passkey");
    // Ola's first passkey is kept aside (its private key), for signing in again at the end.
    olaPasskeys = (await cdp.send("WebAuthn.getCredentials", { authenticatorId: first })).credentials;
    await cdp.send("WebAuthn.removeVirtualAuthenticator", { authenticatorId: first });
    second = await authenticator();
    await page.getByTestId("passkey-add").click();
    await page.getByLabel(/^Name/).fill("Phone");
    await page.getByTestId("passkey-add-confirm").click();
    await expectText("main", "Added Phone.");
    await page.waitForFunction(() => document.querySelectorAll(".passkey").length === 2, null, { timeout: 15_000 });
    await page.screenshot({ path: join(shots, "passkeys.png"), fullPage: true });
    // Removed after the step-up window: Ola confirms with her first passkey, comes back to the same question, and only her press removes it.
    await cdp.send("WebAuthn.removeVirtualAuthenticator", { authenticatorId: second });
    second = await authenticator();
    for (const credential of olaPasskeys) await cdp.send("WebAuthn.addCredential", { authenticatorId: second, credential });
    await sleep(Math.max(0, steppedUpAt + (stepUpSeconds + 1) * 1000 - Date.now()));
    await page.getByRole("button", { name: "Remove Phone" }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Remove" }).click();
    await page.waitForURL(/\/auth\/step-up/, { timeout: 15_000 }).catch(() => fail("removing a passkey didn't ask for a step-up after the window"));
    await page.getByRole("button", { name: "Confirm with your passkey" }).click();
    await page.getByTestId("passkeys-resumed").waitFor({ timeout: 15_000 }).catch(() => fail("back from the step-up page, the passkey's question didn't open again"));
    if ((await page.locator(".passkey").count()) !== 2) fail("coming back from the step-up page removed the passkey without a press");
    await page.screenshot({ path: join(shots, "passkey-resumed.png") });
    await page.getByRole("alertdialog").getByRole("button", { name: "Remove" }).click();
    await expectText("main", "Removed.");
    await page.waitForFunction(() => document.querySelectorAll(".passkey").length === 1, null, { timeout: 15_000 });
    olaPasskeys = (await cdp.send("WebAuthn.getCredentials", { authenticatorId: second })).credentials;
    ok("the passkeys page added a passkey, and removed it after confirming it's her");
  } else {
    // The front page as the story leaves it, without the review it is about: Claude's changeset abandoned, its heading published.
    const home = (await api("GET", `changesets/${changeset}`, devToken)).json.entries[0].id;
    const asDev = caller(host, devToken);
    await asDev("POST", `changesets/${changeset}/abandon`, {});
    await asDev("PATCH", `entries/${home}`, { locale: "en", set: { heading: "Welcome from Claude, edited" } });
    await asDev("POST", `entries/${home}/publish`, {});
    olaPasskeys = (await cdp.send("WebAuthn.getCredentials", { authenticatorId: first })).credentials;
    ok("set up the front page as the story leaves it");
  }
  const violations = await page.evaluate(() => window.__cspViolations ?? []);
  if (violations.length > 0) fail(`CSP violations during the flow: ${violations.join(" | ")}`);

  // 9. The screenshot tour: every page in both languages and themes, at desktop and phone width, axe and CSP clean.
  const state = join(work, "state.json");
  // Most flows work with the page and the form side by side: the session they share has the drawer open on Fields.
  await page.evaluate(async () => {
    const res = await fetch("/auth/session/token", { method: "POST", credentials: "same-origin", headers: { accept: "application/json" } });
    const { user } = await res.json();
    localStorage.setItem(`aronia:drawer:${user.id}`, JSON.stringify({ open: true, tab: "fields" }));
  });
  await saveState(state);
  // Out of the way of the flows: the front page's preview would follow every draft they make.
  await page.goto(`${host}/admin/settings`);
  writeFileSync(join(work, "tour.json"), JSON.stringify({ review: seeded.review, open: seeded.open }));
  // The tour runs in a full pass and with E2E_ONLY=m16 (M16-B: the frame, Home and the Content section).
  const m16 = runs("m16");
  const files = !m16 ? [] : await tour({ browser, host, storageState: state, out: tourOut, review: seeded.review, open: seeded.open });
  // 9b. The host's own pages and the invitation email in their languages (M11-D), axe and CSP clean; since M16-D in the
  // m16 tour (host-…), with recovery, the device page, dark and phone.
  if (m16) files.push(...(await identityShots({ browser, host, storageState: state, out: tourOut, dev: devToken, mailDir: join(work, "mail") })));
  // 9c. The entry editor (M12-A): autosave, a component added and moved, an upload, a conflict between two browsers
  // and one with Kari, leases taken over both ways, the problems panel; axe and CSP clean, screenshots in m12-a.
  const olaSession = await sessionToken(page);
  // The article most flows work on. In a part that doesn't own the flow it is set-up, with its screenshots kept apart
  // (other parts write the same names).
  const editorOwned = runs("editor");
  const needsArticle = editorOwned || [...part].some((f) => E2E_FLOWS[f].article);
  const editor = needsArticle
    ? await editorFlow({ browser, host, storageState: state, out: editorOwned ? editorOut : join(work, "setup-shots/m12-a"), ola: olaSession, kari: kariToken, dev: devToken, work, about: seeded.about })
    : Object.assign([], { article: undefined });
  if (!needsArticle && [...part].some((f) => E2E_FLOWS[f].news)) await newsroom({ host, dev: devToken });
  if (editorOwned) files.push(...editor);
  writeFileSync(join(work, "tour.json"), JSON.stringify({ review: seeded.review, open: seeded.open, article: editor.article }));
  // 9c'. M16-C: the entry editor in the m16 tour (its page and drawer in both languages and themes, the "…" menu,
  // 1024 px, a phone, translation mode), axe and CSP clean.
  if (m16) files.push(...(await editorTour({ browser, host, storageState: state, out: tourOut, article: editor.article })));
  // 9c''. M16-D: the rest of the admin in the m16 tour (a changeset's dialogs, the schema plan, assets with an upload,
  // the asset form and picker, People with the invitation dialog, Connections), axe and CSP clean.
  if (m16) files.push(...(await sectionsTour({ browser, host, storageState: state, out: tourOut, dev: devToken, open: seeded.open, article: editor.article })));
  // 9d. M12-B: Add locale, translation mode and Copy, history with a diff and Restore, Discard, a conflict marker,
  // working in a changeset and the picker's Create new there; axe and CSP clean, screenshots in m12-b.
  if (runs("m12b")) files.push(...(await m12bFlow({ browser, host, storageState: state, out: m12bOut, ola: olaSession, kari: kariToken, dev: devToken, article: editor.article, about: seeded.about, previewSite: env("E2E_PREVIEW_SITE") })));
  // 9e. M12-B2: the diff by the model's labels (history in both languages, restore, review), the layer switch's dialog
  // with a value refused in a closed changeset, and Create new's parent search; screenshots in m12-b2.
  if (runs("m12b2")) files.push(...(await m12b2Flow({ browser, host, storageState: state, out: m12b2Out, ola: olaSession, kari: kariToken, dev: devToken, article: editor.article })));
  // 9f. M13-A: rich text (a heading by its input rule, bold by its shortcut, an internal link through the picker, a
  // quote inserted and filled, Markdown pasted, checked through the API), a field allowing a few features, a conflict
  // rendered, translation mode beside the text; screenshots in m13-a.
  if (runs("m13a")) files.push(...(await m13aFlow({ browser, host, storageState: state, out: m13aOut, ola: olaSession, kari: kariToken, dev: devToken, article: editor.article, about: seeded.about })));
  // 9g. M13-B: the preview pane on the sample front end (the article's page beside the form, a field outlined there, a
  // region focusing its field, an edit after autosave, the device widths, an author's page, Browse at 1024 px, a phone's drawer); m13-b.
  if (runs("m13b")) files.push(...(await m13bFlow({ browser, host, storageState: state, out: m13bOut, dev: devToken, article: editor.article, previewSite: process.env.E2E_PREVIEW_SITE ?? fail("E2E_PREVIEW_SITE isn't set") })));
  // 9h. M14-A: the Content section (the tree, keyboard and drag moves, Move to…, New child page, a type's list, delete
  // and restore, changeset mode, phone width) and the preview's carry-overs (an unpublished image, a client-side
  // navigation, two tabs on different layers); screenshots in m14-a.
  if (runs("m14a")) files.push(...(await m14aFlow({ browser, host, storageState: state, out: m14aOut, ola: olaSession, kari: kariToken, dev: devToken, work, article: editor.article, previewSite: process.env.E2E_PREVIEW_SITE ?? fail("E2E_PREVIEW_SITE isn't set") })));
  // 9i. M14-B: the media library (thumbnails, search, a drop upload with progress and a refusal), the focal point by
  // keyboard, where used, the asset picker, global search (a search and a pasted path), the delete warning for pages
  // under a deleted one, phone width; screenshots in m14-b.
  if (runs("m14b")) files.push(...(await m14bFlow({ browser, host, storageState: state, out: m14bOut, dev: devToken, work, article: editor.article })));
  // 9j. M15-A: the Changesets section (create, add and remove, schedule in a time zone and unschedule, publish after a
  // dry run), an agent's changeset reviewed, worked in, approved, dropped live and published, approval asked for from
  // the shared draft, several pages published together, shared-draft-only entries in the library and the tree; screenshots in m15-a.
  if (runs("m15a")) files.push(...(await m15aFlow({ browser, host, storageState: state, out: m15aOut, dev: devToken, passkeys: olaPasskeys })));
  // 9k. M15-B: People (list, invite in Norwegian, roles with configuration's read-only, a refusal, disable and enable),
  // the whole way in Norwegian as the person invited, reviewed and published in English, the schedule's zone names,
  // and the accessibility sweep (keyboard only, reflow at 320 and 640 px, reduced motion, target sizes); m15-b.
  if (runs("m15b")) files.push(...(await m15bFlow({ browser, host, storageState: state, out: m15bOut, dev: devToken, mailDir: join(work, "mail"), passkeys: olaPasskeys, article: editor.article, work })));
  // 9l. M17-A: stega marks in the pane (the author card, not marked with editable(), found from its mark: hovered,
  // clicked to the author's Name, outlined from the form), none outside it, and a marked read beside the unmarked; m17-a.
  if (runs("m17a")) files.push(...(await stegaFlow({ browser, host, storageState: state, out: m17aOut, dev: devToken, article: editor.article, previewSite: process.env.E2E_PREVIEW_SITE ?? fail("E2E_PREVIEW_SITE isn't set") })));
  // 9m. M17-B: the page follows the form (typing in Heading changes the pane's page while the autosave is held back,
  // then the refreshed page agrees; Norwegian and dark); m17-b.
  if (runs("m17b")) files.push(...(await pageFollowsFlow({ browser, host, storageState: state, out: m17bOut, dev: devToken, article: editor.article })));
  // 9n. M17-C: editing on the page (the heading double-clicked and typed into in the pane, the form following with its
  // row marked, Enter committing; the summary with Ctrl+Enter; Escape cancelling; Norwegian and dark); m17-c.
  if (runs("m17c")) files.push(...(await pageEditFlow({ browser, host, storageState: state, out: m17cOut, dev: devToken, article: editor.article })));
  // 9n'. Issue #239: preview placeholders for empty fields (an empty article's hints, click and in-place edit from empty,
  // Escape restores, typing saves, clearing restores, rich text focuses; Norwegian/dark/phone; hidden in comparison and
  // static frames and absent from published pages); hints.
  if (runs("hints")) files.push(...(await hintsFlow({ browser, host, storageState: state, out: hintsOut, dev: devToken, article: editor.article, previewSite: process.env.E2E_PREVIEW_SITE ?? fail("E2E_PREVIEW_SITE isn't set") })));
  // 9o. M18-C: the System section (a filtered webhook made in the form, a delivery to a local receiver redelivered, a job
  // with input, a destructive job after stepping up, a parked event replayed; Norwegian and dark, phone, reflow); m18-c.
  // A part gets here sooner after the sign-in than a full pass does: m18c expects to be asked to step up.
  if (shard && part.has("m18c")) await sleep(Math.max(0, registeredAt + (stepUpSeconds + 1) * 1000 - Date.now()));
  if (runs("m18c")) files.push(...(await m18cFlow({ browser, host, storageState: state, out: m18cOut, dev: devToken, passkeys: olaPasskeys, flag: env("E2E_DEMO_FLAG") })));
  // 9p. M20-D: who may read a page (a section made members-only in a changeset from the editor, the tree's locks on the
  // pages it covers, the change as its own row on the changeset's page, then made public again: the editor asks first and
  // the reviewer's page highlights the widening; Norwegian and dark; a restricted asset marked in the library); m20-d.
  if (runs("m20d")) files.push(...(await m20dFlow({ browser, host, storageState: state, out: m20dOut, dev: devToken })));
  // 9q. M21-B: grant limits (Liv invited from People as an author under one section; the tree and the editor show the
  // rest read-only with the reason, her section hers; dark); m21-b.
  if (runs("m21b")) files.push(...(await m21bFlow({ browser, host, storageState: state, out: m21bOut, dev: devToken, mailDir: join(work, "mail"), passkeys: olaPasskeys })));
  // 9r. M22-A: a page by its address (/admin/preview) on the stage (a changeset's Preview, the site walked in the frame and
  // Back, the heading edited on the page into the changeset, an edit over a change made elsewhere, a refused edit asked
  // about, an address without an entry; an old full-screen link in Norwegian and dark at phone width); m22-a.
  if (runs("m22a")) files.push(...(await m22aFlow({ browser, host, storageState: state, out: m22aOut, dev: devToken, article: editor.article })));
  // 9s. M23: the page's fields opened over the page on the stage (beside the region, in a dialog without room, in a
  // drawer on a phone with a simulated keyboard; Escape's question, Undo, links, a held entry; Norwegian and dark); m23.
  if (runs("m23")) files.push(...(await m23Flow({ browser, host, storageState: state, out: m23Out, dev: devToken })));
  // 9t. M24-A2: an open changeset compared on its pages (both frames, outlines, scrolling together, a Reviewed tick kept and
  // cleared by an edit, approved from the bar through step-up; flip mode at a phone's width with F, Norwegian and dark); m24.
  if (runs("m24")) files.push(...(await m24Flow({ browser, host, storageState: state, out: m24Out, dev: devToken, page: seeded.about, passkeys: olaPasskeys })));
  // 9u. Several sites: the switcher (Example and Docs), each site's tree, Content index and palette types, a shared author
  // labelled Shared, each site's preview address in the editor, the Changesets list by site, a guide published in Docs.
  if (runs("multisite")) files.push(...(await multisiteFlow({ browser, host, storageState: state, out: multisiteOut, dev: devToken, article: editor.article })));
  // 9v. Write mode: a new article written as one document (Enter between places, / in the text, /ban adding a banner
  // to Sections and Escape back, @ linking an entry, the Author and Published on chips, publish, Browse and
  // Edit across a reload and Back; Norwegian and dark, phone); writemode.
  if (runs("writemode")) files.push(...(await writemodeFlow({ browser, host, storageState: state, out: writemodeOut, dev: devToken })));
  // A changeset reviewed twice (reviewAgainFlow): a new article on its page, and what changed since it was sent back.
  if (runs("review-again")) files.push(...(await reviewAgainFlow({ browser, host, storageState: state, out: reviewAgainOut, dev: devToken })));
  // Writing with real mouse, keys and touch (stageFlow): words chosen and linked in the picker, Bold, undo around a link,
  // Enter, pastes, on a desktop and a phone.
  if (runs("stage")) files.push(...(await stageFlow({ browser, host, storageState: state, out: stageOut, dev: devToken })));
  // No work left behind (keptFlow): a new picture goes live with its article.
  if (runs("kept")) files.push(...(await keptFlow({ browser, host, storageState: state, out: keptOut, dev: devToken })));
  // Matched lists (#827): add, move and remove an item with two languages, publish one, see the hint and the marks.
  if (runs("matched")) files.push(...(await matchedFlow({ browser, host, storageState: state, out: matchedOut, dev: devToken })));
  // When a page goes live and when it is taken off the site (endTimesFlow).
  if (runs("end-times")) files.push(...(await endTimesFlow({ browser, host, storageState: state, out: endTimesOut, dev: devToken })));
  // A writer's and her editor's first week, from their invitations to a scheduled page (weekFlow).
  if (runs("week")) files.push(...(await weekFlow({ browser, host, out: weekOut, dev: devToken, mailDir: join(work, "mail") })));
  // 9w. Statistics on counts posted through the collect endpoint: how to begin, To do with Dismiss and Undo, a page and a
  // redirect from findings, Pages with a page's chart, Searches, Missing pages, Sources, Home, the editor's Details and
  // Unpublish, All sites; Norwegian and dark, phone and 320 px; statistics.
  if (runs("statistics")) files.push(...(await statisticsFlow({ browser, host, storageState: state, out: statisticsOut, dev: devToken })));
  // 9w'. Forms: the list with counts, an inbox across languages, reading one safely, handling with Undo, the filters,
  // CSV export, spam with Not spam and delete through the dry run, on a desktop and a phone; forms.
  if (runs("forms")) files.push(...(await formsFlow({ browser, host, storageState: state, out: formsOut, dev: devToken })));
  // 9w''. Comments: words on the page commented on, answered, fixed in a changeset and resolved by its publish; the keys, a
  // double-click's two offers, and a phone in Norwegian and dark; comments.
  if (runs("comments")) files.push(...(await commentsFlow({ browser, host, storageState: state, out: commentsOut, dev: devToken })));
  // 9x. Redirects: the list with a renamed page's old address, an address followed step by step, a redirect made and published
  // from one that leads nowhere, filters, delete; Norwegian and dark, phone and 320 px; redirects.
  if (runs("redirects")) files.push(...(await redirectsFlow({ browser, host, storageState: state, out: redirectsOut, dev: devToken })));
  // 9y. A field with an extension's editor: edited, copied, saved, undone over the page, read-only, loading, and the built-in
  // editor when the script is missing or throws; Norwegian and dark, phone and 320 px; extensions.
  if (runs("extensions")) files.push(...(await extensionsFlow({ browser, host, storageState: state, out: extensionsOut, dev: devToken })));
  // Issue #741: one real mouse click on a control in a field shared by all languages, on a non-default locale. Last, so
  // the entry it makes in the shared draft is there for no other flow.
  if (runs("first-click")) files.push(...(await firstClickFlow({ browser, host, storageState: state, out: firstClickOut, dev: devToken })));
  writeFileSync(join(work, "shots.txt"), files.join("\n"));

  if (story) {
    // 10. Sign out from the person's menu: the session ends; the page's token stops working. A second tab goes with it.
    const otherTab = await context.newPage();
    await otherTab.goto(`${host}/admin/changesets`);
    await otherTab.getByRole("button", { name: /Ola Nordmann/ }).waitFor({ timeout: 15_000 });
    await page.goto(`${host}/admin/`);
    await page.getByRole("button", { name: /Ola Nordmann/ }).click();
    await page.getByRole("menuitem", { name: "Sign out" }).click();
    await page.waitForURL(/\/oauth\/signin|\/auth\/signin/, { timeout: 15_000 });
    const after = await page.evaluate(async () => (await fetch("/auth/session/token", { method: "POST", credentials: "same-origin" })).status);
    if (after !== 401) fail(`the session token endpoint answered ${after} after signing out`);
    await otherTab.waitForURL(/\/oauth\/signin|\/auth\/signin/, { timeout: 15_000 });
    await otherTab.close();
    ok("signing out ended the session, and the other tab went to the sign-in page");
    // Signed in again with her first passkey (the device holding the removed Phone one is put away): the session the
    // cross-site pass (after the host's restart) starts from.
    await cdp.send("WebAuthn.removeVirtualAuthenticator", { authenticatorId: second });
    const third = await authenticator();
    for (const credential of olaPasskeys) await cdp.send("WebAuthn.addCredential", { authenticatorId: third, credential });
    await page.locator("#passkey button[type=submit]").click();
    await page.waitForURL(/\/admin\//, { timeout: 15_000 }).catch(async () => {
      await page.screenshot({ path: join(work, "signin-again-failure.png"), fullPage: true });
      fail(`signing in again stayed at ${page.url()}: ${(await page.locator("body").innerText()).slice(0, 400)}`);
    });
    await page.getByRole("button", { name: /Ola Nordmann/ }).waitFor({ timeout: 15_000 });
    await saveState(join(work, "state-cross-site.json"));
    // Ola's passkey as this browser counted it, for the four-eyes pass's step-ups (after the host's restart).
    writeFileSync(join(work, "ola-passkeys.json"), JSON.stringify((await cdp.send("WebAuthn.getCredentials", { authenticatorId: third })).credentials));
    ok("signed in again with the passkey");
  } else {
    // The session the later phases start from, and Ola's passkeys as the flows' browsers counted them.
    await saveState(join(work, "state-cross-site.json"));
    writeFileSync(join(work, "ola-passkeys.json"), JSON.stringify(olaPasskeys));
  }
  ranAll("main");
  if (errors.length > 0) fail(`the page logged errors: ${errors.join(" | ")}`);
} catch (error) {
  failed = true;
  console.error(`admin-e2e: FAIL: ${error?.stack ?? error}`);
} finally {
  await browser.close();
}
process.exit(failed ? 1 : 0);
