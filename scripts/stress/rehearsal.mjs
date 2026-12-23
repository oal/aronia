#!/usr/bin/env node
// The local production rehearsal's checks (scripts/stress/rehearsal.sh starts the containers and runs this): the sample
// host in Production behind Caddy's TLS, configured through environment variables only, with Dex, MinIO, Mailpit and
// passkeys in headless Chromium. Each check records PASS/FAIL with its evidence; summary.md and results.json are
// written at the end (and after every check, so a crash leaves what ran). It starts and stops the host processes itself
// and records their PIDs in <work>/pids, which the shell script kills on exit.
//
// Node's fetch stalls about 500 ms per request after short gaps on this machine: node:http/node:https only.
import { spawn, execFile } from "node:child_process";
import { createHmac, randomUUID, randomBytes, X509Certificate, createHash } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import https from "node:https";
import { join } from "node:path";
import { pathToFileURL } from "node:url";

const E = process.env;
const need = (name) => E[name] ?? die(`${name} isn't set`);
const work = need("REHEARSAL_WORK");
const root = need("REHEARSAL_ROOT");
const hostDir = need("REHEARSAL_HOST_DIR");
const cliDll = need("REHEARSAL_CLI_DLL");
const rootCaPath = need("REHEARSAL_ROOT_CA");
const caBundle = need("REHEARSAL_CA_BUNDLE");
const origin = need("REHEARSAL_ORIGIN");
const dexIssuer = need("REHEARSAL_DEX_ISSUER");
const pgPort = need("REHEARSAL_PG_PORT");
const pgContainer = need("REHEARSAL_PG_CONTAINER");
const containerCli = need("REHEARSAL_CONTAINER_CLI");
const cmsPort = Number(need("REHEARSAL_CMS_PORT"));
const stagingPort = Number(need("REHEARSAL_STAGING_PORT"));
const minioPort = Number(need("REHEARSAL_MINIO_PORT"));
const smtpPort = Number(need("REHEARSAL_SMTP_PORT"));
const mailpitPort = Number(need("REHEARSAL_MAILPIT_PORT"));
const receiverPort = Number(need("REHEARSAL_RECEIVER_PORT"));
const httpsPort = Number(need("REHEARSAL_HTTPS_PORT"));
const pwDir = need("REHEARSAL_PLAYWRIGHT");
const only = (E.REHEARSAL_CHECKS ?? "").split(",").filter(Boolean).map(Number);
const direct = `http://127.0.0.1:${cmsPort}`;
const staging = `http://127.0.0.1:${stagingPort}`;
const rootCa = fs.readFileSync(rootCaPath);
const shots = join(work, "shots");
const projectDir = join(work, "project");
const cliConfig = join(work, "cli-config");
const S3 = { bucket: "aronia", key: "rehearsal", secret: "rehearsal-secret-key" };
// Webhook secrets are made per run, so no secret-shaped value is committed.
const hookSecret = () => "whsec_" + randomBytes(32).toString("base64");
const hookSecrets = { front: hookSecret(), events: hookSecret() };
const bootstrapScopes = ["admin", "content:read", "content:write", "content:publish"];

function die(message) {
  console.error(`rehearsal: ${message}`);
  process.exit(2);
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const log = (message) => console.error(`  ${message}`);

// ---------------------------------------------------------------- results

const results = [];
const findings = [];
function begin(id, name) {
  const check = { id, name, status: "PASS", evidence: [], started: Date.now() };
  results.push(check);
  console.error(`\n== ${id}. ${name}`);
  return {
    ok(text) {
      check.evidence.push(`ok: ${text}`);
      log(`ok: ${text}`);
    },
    bad(text) {
      check.status = "FAIL";
      check.evidence.push(`FAIL: ${text}`);
      log(`FAIL: ${text}`);
    },
    note(text) {
      check.evidence.push(`note: ${text}`);
      log(`note: ${text}`);
    },
    expect(cond, good, badText) {
      cond ? this.ok(good) : this.bad(badText ?? `not: ${good}`);
      return cond;
    },
    check,
  };
}
function finding(text) {
  findings.push(text);
  log(`finding: ${text}`);
}
function writeSummary() {
  const lines = [`# Production rehearsal (${new Date().toISOString()})`, "", `Origin ${origin}, the sample host in Production behind Caddy (TLS), Dex, MinIO (S3), Mailpit (SMTP), passkeys in headless Chromium.`, ""];
  lines.push("| # | Check | Result | Seconds |", "|---|---|---|---|");
  for (const r of results) lines.push(`| ${r.id} | ${r.name} | ${r.status} | ${(((r.ended ?? Date.now()) - r.started) / 1000).toFixed(1)} |`);
  for (const r of results) {
    lines.push("", `## ${r.id}. ${r.name}: ${r.status}`, "");
    for (const e of r.evidence) lines.push(`- ${e.replaceAll("\n", " ")}`);
  }
  if (findings.length) {
    lines.push("", "## Observations", "");
    for (const f of findings) lines.push(`- ${f}`);
  }
  fs.writeFileSync(join(work, "summary.md"), lines.join("\n") + "\n");
  fs.writeFileSync(join(work, "results.json"), JSON.stringify({ results, findings }, null, 2));
}

// ---------------------------------------------------------------- HTTP

const localhostLookup = (hostname, options, callback) =>
  options?.all ? callback(null, [{ address: "127.0.0.1", family: 4 }]) : callback(null, "127.0.0.1", 4);

/** One request with node:http(s): *.localhost resolves to 127.0.0.1, https trusts Caddy's root. */
function request(url, { method = "GET", headers = {}, body, localAddress, timeout = 60_000 } = {}) {
  return new Promise((resolve, reject) => {
    const u = new URL(url);
    const secure = u.protocol === "https:";
    const h = { ...headers };
    let payload = body;
    if (payload !== undefined && typeof payload !== "string" && !Buffer.isBuffer(payload)) {
      payload = JSON.stringify(payload);
      h["content-type"] ??= "application/json";
    }
    const req = (secure ? https : http).request(
      u,
      {
        method,
        headers: h,
        localAddress,
        agent: false,
        ca: secure ? rootCa : undefined,
        lookup: u.hostname.endsWith(".localhost") ? localhostLookup : undefined,
      },
      (res) => {
        const chunks = [];
        res.on("data", (c) => chunks.push(c));
        res.on("end", () => {
          const buf = Buffer.concat(chunks);
          const text = buf.toString("utf8");
          let json = null;
          try {
            json = JSON.parse(text);
          } catch {}
          resolve({ status: res.statusCode, headers: res.headers, text, json, buf });
        });
      },
    );
    req.on("error", reject);
    req.setTimeout(timeout, () => req.destroy(new Error(`timeout: ${method} ${url}`)));
    if (payload !== undefined) req.write(payload);
    req.end();
  });
}

/** An Authoring API call; a 428 asking for a confirm token is answered with a dry run's token. */
async function api(method, path, token, body, { base = origin, confirm = true } = {}) {
  const url = `${base}/api/authoring/v1/${path}`;
  const headers = { authorization: `Bearer ${token}` };
  let res = await request(url, { method, headers, body: body ?? (method === "GET" ? undefined : {}) });
  if (res.status === 428 && confirm) {
    const dry = await request(url, { method, headers: { ...headers, "aronia-dry-run": "true" }, body: body ?? {} });
    const token2 = dry.headers["aronia-confirm-token"];
    if (!token2) return dry;
    res = await request(url, { method, headers: { ...headers, "aronia-confirm-token": token2 }, body: body ?? {} });
  }
  return res;
}
const query = (path, base = origin) => request(`${base}/api/query/v1/${path}`);

/** Every absolute URL in a text that points at the host but not at the public origin. */
function strayUrls(text) {
  const urls = [...String(text).matchAll(/https?:\/\/[^\s"'<>\\)]+/g)].map((m) => m[0]);
  return urls.filter((u) => /127\.0\.0\.1:52[34]\d|localhost:52[34]\d|http:\/\/aronia\.localhost/.test(u));
}

// ---------------------------------------------------------------- processes

const pidsFile = join(work, "pids");
function cleanEnv(extra) {
  const env = { PATH: E.PATH, HOME: E.HOME, LANG: E.LANG ?? "C.UTF-8", DOTNET_NOLOGO: "1", SSL_CERT_FILE: caBundle };
  for (const k of ["DOTNET_ROOT", "XDG_RUNTIME_DIR", "TMPDIR"]) if (E[k]) env[k] = E[k];
  return { ...env, ...extra };
}

function prodEnv(extra = {}) {
  return {
    ASPNETCORE_ENVIRONMENT: "Production",
    ASPNETCORE_URLS: direct,
    ConnectionStrings__aronia: `Host=127.0.0.1;Port=${pgPort};Username=postgres;Password=postgres;Database=aronia`,
    Aronia__Identity__Issuer: origin,
    Aronia__Sites__main__Origin: origin,
    Aronia__Sites__docs__Origin: `https://docs.localhost:${httpsPort}`,
    Aronia__Roles: "web,worker",
    Aronia__ForwardedHeaders__KnownProxies__0: "127.0.0.1",
    Aronia__RateLimits__Enabled: "true",
    "Aronia__Access__Grants__admin__User": "admin@example.com",
    "Aronia__Access__Grants__admin__Roles__0": "admin",
    "Aronia__Access__Grants__dana__User": "dana@example.com",
    "Aronia__Access__Grants__dana__Roles__0": "editor",
    Aronia__Identity__Oidc__Authority: dexIssuer,
    Aronia__Identity__Oidc__ClientId: "aronia",
    Aronia__Identity__Oidc__ClientSecret: "rehearsal-dex-client-secret",
    Aronia__Identity__Oidc__DisplayName: "Dex",
    Aronia__Email__Smtp__Host: "127.0.0.1",
    Aronia__Email__Smtp__Port: String(smtpPort),
    Aronia__Email__From: "Aronia <no-reply@example.com>",
    Aronia__Blobs__S3__Bucket: S3.bucket,
    Aronia__Blobs__S3__ServiceUrl: `http://127.0.0.1:${minioPort}`,
    Aronia__Blobs__S3__Region: "us-east-1",
    Aronia__Blobs__S3__AccessKey: S3.key,
    Aronia__Blobs__S3__SecretKey: S3.secret,
    Aronia__Blobs__S3__CreateBucket: "true",
    Aronia__Media__StagingDirectory: join(work, "staging"),
    Aronia__Webhooks__AllowPrivateTargets: "true",
    Aronia__Webhooks__Endpoints__front__Url: `https://hooks.localhost:${httpsPort}/revalidate`,
    Aronia__Webhooks__Endpoints__front__Kind: "revalidate",
    Aronia__Webhooks__Endpoints__front__Secret: hookSecrets.front,
    Aronia__Webhooks__Endpoints__events__Url: `https://hooks.localhost:${httpsPort}/events`,
    Aronia__Webhooks__Endpoints__events__Events__0: "*",
    Aronia__Webhooks__Endpoints__events__Secret: hookSecrets.events,
    Aronia__Approvals__FourEyes: "true",
    Aronia__Approvals__Types__0: "article",
    ...extra,
  };
}

const hosts = [];
async function startHost(name, env, base) {
  const out = fs.openSync(join(work, `${name}.log`), "a");
  const child = spawn("dotnet", [join(hostDir, "Example.Cms.dll")], { cwd: hostDir, env: cleanEnv(env), stdio: ["ignore", out, out] });
  fs.appendFileSync(pidsFile, `${child.pid}\n`);
  const host = { name, child, base, exited: false, started: Date.now() };
  child.on("exit", () => (host.exited = true));
  hosts.push(host);
  const deadline = Date.now() + 180_000;
  while (Date.now() < deadline) {
    if (host.exited) throw new Error(`${name} exited during startup (see ${name}.log)`);
    const res = await request(`${base}/health/ready`).catch(() => null);
    if (res?.status === 200) {
      host.ready = Date.now() - host.started;
      return host;
    }
    await sleep(500);
  }
  throw new Error(`${name} didn't become ready`);
}
async function stopHost(host) {
  if (host.exited) return;
  host.child.kill("SIGTERM");
  for (let i = 0; i < 60 && !host.exited; i++) await sleep(500);
  if (!host.exited) host.child.kill("SIGKILL");
  for (let i = 0; i < 20 && !host.exited; i++) await sleep(250);
}

function run(cmd, args, { env, cwd, input, timeout = 300_000 } = {}) {
  return new Promise((resolve) => {
    const child = execFile(cmd, args, { env, cwd, timeout, maxBuffer: 256 * 1024 * 1024, encoding: "buffer" }, (error, stdout, stderr) =>
      resolve({ code: error ? (error.code ?? 1) : 0, stdout: stdout.toString(), stderr: stderr.toString(), buf: stdout }),
    );
    if (input !== undefined) {
      child.stdin.write(input);
      child.stdin.end();
    }
  });
}
const sql = async (q, db = "aronia") =>
  (await run(containerCli, ["exec", pgContainer, "psql", "-h", "127.0.0.1", "-p", pgPort, "-U", "postgres", "-d", db, "-Atqc", q])).stdout.trim();

function cliEnv() {
  return cleanEnv({ ARONIA_CONFIG_DIR: cliConfig, ARONIA_AGENT: "0" });
}
/** The CLI (Release build) in the scratch project, JSON output; the last JSON line of stdout is parsed. */
async function cli(args, { input, timeout } = {}) {
  const res = await run("dotnet", [cliDll, ...args, "--json"], { env: cliEnv(), cwd: projectDir, input, timeout });
  const line = res.stdout.trim().split("\n").filter((l) => l.startsWith("{")).pop();
  try {
    res.json = line ? JSON.parse(line) : null;
  } catch {
    res.json = null;
  }
  fs.appendFileSync(join(work, "cli.log"), `$ aronia ${args.join(" ")}\n${res.stdout}\n${res.stderr}\n(exit ${res.code})\n\n`);
  return res;
}
/** A publishing CLI command: its dry run, then the real call with the confirm token. */
async function cliConfirmed(args) {
  const dry = await cli([...args, "--dry-run"]);
  const token = dry.json?.meta?.confirmToken ?? dry.json?.confirmToken ?? dry.json?.data?.confirmToken;
  if (!token) return { dry, real: null };
  return { dry, real: await cli([...args, "--confirm", token]) };
}

// ---------------------------------------------------------------- Mailpit, MinIO, the receiver

async function mails(to) {
  const res = await request(`http://127.0.0.1:${mailpitPort}/api/v1/messages?limit=200`);
  return (res.json?.messages ?? []).filter((m) => !to || m.To?.some((t) => t.Address === to));
}
async function mailText(id) {
  return (await request(`http://127.0.0.1:${mailpitPort}/api/v1/message/${id}`)).json;
}
async function waitMail(to, after = 0, ms = 30_000) {
  const deadline = Date.now() + ms;
  while (Date.now() < deadline) {
    const list = (await mails(to)).filter((m) => Date.parse(m.Created) >= after - 2000);
    if (list.length) return mailText(list[0].ID);
    await sleep(500);
  }
  return null;
}

/** Lists the bucket over S3's API (SigV4 by curl). */
async function bucketKeys() {
  const res = await run("curl", ["-sS", "--aws-sigv4", "aws:amz:us-east-1:s3", "--user", `${S3.key}:${S3.secret}`, `http://127.0.0.1:${minioPort}/${S3.bucket}?list-type=2&max-keys=1000`]);
  return [...res.stdout.matchAll(/<Key>([^<]+)<\/Key>/g)].map((m) => m[1]);
}

const deliveries = [];
const receiver = http.createServer((req, res) => {
  const chunks = [];
  req.on("data", (c) => chunks.push(c));
  req.on("end", () => {
    deliveries.push({ at: Date.now(), path: req.url, headers: req.headers, body: Buffer.concat(chunks).toString("utf8") });
    res.writeHead(200, { "content-type": "application/json" }).end('{"ok":true}');
  });
});
function verifySignature(d, secret) {
  const key = Buffer.from(secret.slice("whsec_".length), "base64");
  const expected = createHmac("sha256", key).update(`${d.headers["webhook-id"]}.${d.headers["webhook-timestamp"]}.${d.body}`).digest("base64");
  return String(d.headers["webhook-signature"] ?? "")
    .split(" ")
    .some((s) => s === `v1,${expected}`);
}

// ---------------------------------------------------------------- the browser

const spki = (pem) => createHash("sha256").update(new X509Certificate(pem).publicKey.export({ type: "spki", format: "der" })).digest("base64");
let browser;
async function launchBrowser() {
  const { chromium } = await import(pathToFileURL(join(pwDir, "node_modules/playwright-core/index.mjs")).href);
  const caDir = join(rootCaPath, "..");
  const hashes = ["root.crt", "intermediate.crt"].filter((f) => fs.existsSync(join(caDir, f))).map((f) => spki(fs.readFileSync(join(caDir, f))));
  // Chromium refuses WebAuthn on a page with a certificate error, so Caddy's chain is accepted by its keys instead.
  browser = await chromium.launch({ headless: true, args: [`--ignore-certificate-errors-spki-list=${hashes.join(",")}`] });
}
async function person(name, { authenticator = true } = {}) {
  const context = await browser.newContext({ viewport: { width: 1280, height: 1000 } });
  const page = await context.newPage();
  page.on("dialog", (d) => void d.accept());
  const p = { name, context, page, errors: [] };
  page.on("pageerror", (e) => p.errors.push(String(e)));
  if (authenticator) {
    p.cdp = await context.newCDPSession(page);
    await p.cdp.send("WebAuthn.enable", { enableUI: false });
    p.authenticator = (
      await p.cdp.send("WebAuthn.addVirtualAuthenticator", {
        options: { protocol: "ctap2", ctap2Version: "ctap2_1", transport: "internal", hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true },
      })
    ).authenticatorId;
  }
  return p;
}
const shot = (p, name) => p.page.screenshot({ path: join(shots, `${name}.png`), fullPage: true }).catch(() => {});
async function sessionStatus(p) {
  return p.page.evaluate(async () => (await fetch("/auth/session/token", { method: "POST", credentials: "same-origin" })).status).catch(() => -1);
}

/**
 * Walks the host's sign-in, Dex's login and the consent and device pages until `done(url)` holds: clicks a provider
 * link, fills Dex's form, presses Continue/Approve. Returns the trail of URLs.
 */
async function drive(p, done, { dexUser, passkey = false, ms = 45_000 } = {}) {
  const page = p.page;
  const trail = [];
  const deadline = Date.now() + ms;
  while (Date.now() < deadline) {
    await page.waitForLoadState("domcontentloaded").catch(() => {});
    const url = page.url();
    if (trail.at(-1) !== url) trail.push(url);
    if (await done(url, page)) return trail;
    try {
      if (url.startsWith(dexIssuer)) {
        if (await page.locator('input[name="login"]').count()) {
          await page.fill('input[name="login"]', dexUser);
          await page.fill('input[name="password"]', "password");
          await Promise.all([page.waitForNavigation({ timeout: 15_000 }).catch(() => {}), page.click('button[type="submit"]')]);
          continue;
        }
        const local = page.locator('a[href*="/auth/local"]');
        if (await local.count()) {
          await Promise.all([page.waitForNavigation({ timeout: 15_000 }).catch(() => {}), local.first().click()]);
          continue;
        }
      } else if (url.startsWith(origin)) {
        if (passkey && (await page.getByRole("button", { name: "Sign in with a passkey" }).count())) {
          await Promise.all([page.waitForNavigation({ timeout: 15_000 }).catch(() => {}), page.getByRole("button", { name: "Sign in with a passkey" }).click()]);
          continue;
        }
        if (dexUser && (await page.locator("a[data-provider]").count())) {
          await Promise.all([page.waitForNavigation({ timeout: 15_000 }).catch(() => {}), page.locator("a[data-provider]").first().click()]);
          continue;
        }
        for (const name of ["Continue", "Approve"]) {
          const b = page.getByRole("button", { name, exact: true });
          if (await b.count()) {
            await Promise.all([page.waitForNavigation({ timeout: 15_000 }).catch(() => {}), b.first().click()]);
            break;
          }
        }
      }
    } catch (error) {
      trail.push(`error: ${error.message.split("\n")[0]}`);
    }
    await sleep(500);
  }
  trail.push("(timed out)");
  return trail;
}

// ---------------------------------------------------------------- state

const state = {};
let prod;
const wanted = (id) => only.length === 0 || only.includes(id) || id === 1;

async function step(id, name, body) {
  if (!wanted(id)) return;
  const c = begin(id, name);
  try {
    await body(c);
  } catch (error) {
    c.bad(`threw: ${error?.stack?.split("\n").slice(0, 3).join(" | ") ?? error}`);
  } finally {
    c.check.ended = Date.now();
    writeSummary();
  }
}

function logLines(name, since = 0) {
  const text = fs.existsSync(join(work, `${name}.log`)) ? fs.readFileSync(join(work, `${name}.log`), "utf8") : "";
  const lines = text.split("\n").slice(since);
  // The console logger: "warn: Category[id]" or "fail: Category[id]" then the message on the next line.
  const out = [];
  for (let i = 0; i < lines.length; i++) {
    const m = /^(warn|fail|crit): (.*)$/.exec(lines[i]);
    if (m) out.push(`${m[1]} ${m[2]} ${(lines[i + 1] ?? "").trim()}`.slice(0, 400));
  }
  return { out, count: text.split("\n").length };
}

// ================================================================ the checks

fs.mkdirSync(shots, { recursive: true });
fs.mkdirSync(projectDir, { recursive: true });
fs.writeFileSync(
  join(projectDir, "aronia.json"),
  JSON.stringify(
    {
      environments: { production: { url: origin }, staging: { url: staging } },
      model: join(root, "samples/Example.Model"),
      seed: join(root, "samples/seed/plan.yaml"),
    },
    null,
    2,
  ),
);
await new Promise((r) => receiver.listen(receiverPort, "127.0.0.1", r));

await step(1, "Startup in Production with environment-only configuration", async (c) => {
  const t0 = Date.now();
  const boot = await run("dotnet", [join(hostDir, "Example.Cms.dll"), "bootstrap-token", "admin@example.com", "Rehearsal", ...bootstrapScopes], {
    env: cleanEnv(prodEnv()),
    cwd: hostDir,
  });
  fs.writeFileSync(join(work, "bootstrap.log"), boot.stdout + boot.stderr);
  state.admin = boot.stdout.trim().split("\n").pop();
  if (!c.expect(state.admin?.startsWith("aru_"), `bootstrap-token printed a user token for admin@example.com in ${((Date.now() - t0) / 1000).toFixed(1)} s (it migrates and applies the schema plan first)`, `bootstrap-token failed: ${boot.stderr.slice(-800)}`)) throw new Error("no admin token");
  prod = await startHost("cms", prodEnv(), direct);
  c.ok(`the host is ready in ${(prod.ready / 1000).toFixed(1)} s (direct ${direct}/health/ready)`);
  const viaProxy = await request(`${origin}/health/ready`);
  c.expect(viaProxy.status === 200, `ready through Caddy at ${origin}/health/ready`, `through Caddy: ${viaProxy.status}`);
  await sleep(2000);
  const { out } = logLines("cms");
  const boots = logLines("bootstrap").out;
  if (out.some((l) => l.startsWith("fail") || l.startsWith("crit"))) c.bad(`errors in the host's log: ${out.filter((l) => !l.startsWith("warn")).join(" || ")}`);
  for (const l of [...boots.map((x) => `bootstrap: ${x}`), ...out]) c.note(`log: ${l}`);
  const configWarnings = out.filter((l) => /SiteOriginsWarning|Aronia\.RateLimits|Aronia\.ForwardedHeaders/.test(l));
  if (configWarnings.length) c.bad(`warnings for configuration that should be right: ${configWarnings.join(" || ")}`);
  else c.ok("no configuration warnings in the host's startup log");
  if (out.length === 0) c.ok("no warnings or errors in the host's startup log");

  // OAuth metadata names only the public origin.
  for (const path of ["/.well-known/oauth-authorization-server", "/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/mcp", "/.well-known/openid-configuration"]) {
    const res = await request(`${origin}${path}`);
    if (res.status !== 200) {
      c.note(`${path}: ${res.status}`);
      continue;
    }
    const stray = strayUrls(res.text);
    c.expect(stray.length === 0 && res.text.includes(origin), `${path} names only ${origin}`, `${path} has stray URLs: ${stray.join(", ")}`);
  }

  // The CLI signs in with the admin token and runs doctor against the https origin.
  const login = await cli(["login", "--token", "-", "--env", "production"], { input: state.admin + "\n" });
  c.expect(login.code === 0, "aronia login --token over https (SSL_CERT_FILE trusts Caddy's root for the CLI only)", `login failed: ${login.stdout} ${login.stderr}`);
  const doctor = await cli(["doctor", "--env", "production"]);
  fs.writeFileSync(join(work, "doctor-production.json"), doctor.stdout);
  const items = doctor.json?.data?.findings ?? doctor.json?.data?.checks ?? [];
  const serious = items.filter((f) => ["error", "warning"].includes(f.severity));
  c.note(`doctor exit ${doctor.code}: ${items.length} findings, ${serious.length} warnings/errors`);
  for (const f of serious) c.note(`doctor ${f.severity}: ${f.code ?? f.name ?? ""} ${f.message ?? f.title ?? ""}`.slice(0, 300));
  const envProblems = serious.filter((f) => /production|reach|sign|tls|certificate|https/i.test(JSON.stringify(f)) && !/staging/i.test(JSON.stringify(f)));
  c.expect(envProblems.length === 0, "doctor: the production environment is reachable and signed in over https", `doctor reports problems with production: ${JSON.stringify(envProblems).slice(0, 600)}`);
});

let ola, dana;
await step(2, "Invitation by email, a passkey, the review UI", async (c) => {
  await launchBrowser();
  const sentAt = Date.now();
  const invite = await api("POST", "users", state.admin, { email: "ola@example.com", name: "Ola Nordmann", roles: ["admin"] });
  if (!c.expect(invite.status === 200 || invite.status === 201, `users.invite answered ${invite.status}`, `users.invite answered ${invite.status} ${invite.text.slice(0, 400)}`)) return;
  const stray = strayUrls(invite.text);
  c.expect(stray.length === 0, "the invitation's answer names no internal URL", `stray URLs in the answer: ${stray}`);
  const mail = await waitMail("ola@example.com", sentAt);
  if (!c.expect(mail, "the invitation arrived in Mailpit over SMTP", "no invitation email in Mailpit")) return;
  const text = `${mail.Text}\n${mail.HTML ?? ""}`;
  fs.writeFileSync(join(work, "mail-invitation.txt"), `${mail.Subject}\n\n${mail.Text}`);
  const urls = [...text.matchAll(/https?:\/\/[^\s"'<>]+/g)].map((m) => m[0]);
  c.note(`subject "${mail.Subject}", from ${mail.From?.Address}, URLs: ${[...new Set(urls)].join(", ")}`);
  c.expect(urls.length > 0 && urls.every((u) => u.startsWith(origin)), `every link in the email is on ${origin}`, `links off the public origin: ${urls.filter((u) => !u.startsWith(origin))}`);
  const invitation = urls.find((u) => u.includes("/auth/invitation"));
  if (!c.expect(invitation, "the email has the invitation link", "no /auth/invitation link")) return;
  state.invitation = invitation;

  ola = await person("ola");
  await ola.page.goto(invitation);
  await shot(ola, "invitation");
  await ola.page.getByRole("button", { name: "Register a passkey" }).click();
  await ola.page.waitForURL(/\/auth\/done/, { timeout: 20_000 }).catch(() => {});
  await shot(ola, "invitation-done");
  state.olaRegisteredAt = Date.now();
  if (!c.expect(/\/auth\/done/.test(ola.page.url()), "Ola registered a passkey in Chromium (virtual authenticator) over https", `after registering the page is ${ola.page.url()}: ${(await ola.page.textContent("body").catch(() => "")).slice(0, 300)}`)) return;
  await ola.page.goto(`${origin}/admin/`);
  await ola.page.waitForTimeout(2500);
  await shot(ola, "admin-home");
  c.expect(ola.page.url().startsWith(`${origin}/admin`) && (await sessionStatus(ola)) === 200, `Ola is signed in to ${origin}/admin (the session cookie works on the https origin)`, `the admin page is ${ola.page.url()}, session token ${await sessionStatus(ola)}`);
  const cookies = await ola.context.cookies(origin);
  // Production keeps the default name (development adds the port: aronia_session_{port}).
  const session = cookies.find((k) => k.name === "aronia_session");
  state.sessionCookie = session;
  c.expect(session && session.secure && session.httpOnly && session.sameSite === "Strict", `aronia_session is Secure, HttpOnly, SameSite=Strict (${JSON.stringify(session && { secure: session.secure, httpOnly: session.httpOnly, sameSite: session.sameSite, expires: Math.round((session.expires * 1000 - Date.now()) / 3600000) + "h" })})`, `aronia_session: ${JSON.stringify(session)}`);
  // Sign out and back in with the passkey, through the sign-in page.
  // The same page: the virtual authenticator belongs to it.
  const fresh = ola.page;
  await ola.context.clearCookies();
  await fresh.goto(`${origin}/admin/`);
  await fresh.waitForTimeout(1500);
  const signedOut = await sessionStatus(ola);
  await shot(ola, "admin-signed-out");
  c.note(`signed out, /admin/ shows ${fresh.url()} (session token ${signedOut}): "${((await fresh.textContent("body").catch(() => "")) ?? "").replace(/\s+/g, " ").slice(0, 120)}"`);
  await fresh.goto(`${origin}/auth/signin?return=${encodeURIComponent("/admin/")}`);
  const trail = await drive(ola, async (u) => u.startsWith(`${origin}/admin`) && (await sessionStatus(ola)) === 200, { passkey: true, ms: 30_000 });
  await fresh.waitForTimeout(1500);
  c.expect((await sessionStatus(ola)) === 200, `signed out, Ola signs in again with her passkey (${trail.map((u) => u.replace(origin, "")).join(" -> ")})`, `passkey sign-in: ${trail.join(" -> ")}`);
});

await step(3, "Dex sign-in: provisioned with the configured role; trusted email rules", async (c) => {
  if (!browser) await launchBrowser();
  dana = await person("dana", { authenticator: false });
  await dana.page.goto(`${origin}/admin/`);
  await dana.page.waitForURL(/\/(oauth|auth)\/signin/, { timeout: 15_000 }).catch(() => {});
  const trail = await drive(dana, async (u) => u.startsWith(`${origin}/admin`) && (await sessionStatus(dana)) === 200, { dexUser: "dana@example.com" });
  await dana.page.waitForTimeout(2000);
  await shot(dana, "dex-admin");
  const status = await sessionStatus(dana);
  c.expect(status === 200, `Dana signed in through Dex (${trail.map((u) => u.replace(origin, "").replace(dexIssuer, "dex:")).join(" -> ")})`, `Dex sign-in ended at ${dana.page.url()} (session ${status}); trail ${trail.join(" -> ")}; page: ${(await dana.page.textContent("body").catch(() => "")).slice(0, 300)}`);
  const users = await api("GET", "users", state.admin);
  fs.writeFileSync(join(work, "users.json"), users.text);
  const user = (users.json?.items ?? []).find((u) => u.id === "dana@example.com");
  c.note(`dana@example.com: ${JSON.stringify(user)?.slice(0, 400)}`);
  c.expect(user?.roles?.some((r) => r.role === "editor"), `dana@example.com is a user with the editor role (${JSON.stringify(user?.roles)})`, `users.list: ${users.status} ${users.text.slice(0, 300)}`);
  c.expect((user?.signIn?.providers ?? []).length > 0, `the Dex subject is linked to her (${JSON.stringify(user?.signIn)})`, `no provider link: ${JSON.stringify(user?.signIn)}`);

  // Ola already signs in with a passkey: Dex vouching for her address must not take over her account (no LinkByEmail).
  const intruder = await person("ola-dex", { authenticator: false });
  await intruder.page.goto(`${origin}/admin/`);
  const t2 = await drive(intruder, async (u, page) => u.startsWith(origin) && /Sign in the usual way/.test((await page.innerText("body").catch(() => "")) ?? ""), { dexUser: "ola@example.com", ms: 30_000 });
  await intruder.page.waitForTimeout(1500);
  const body = (await intruder.page.innerText("body").catch(() => "")) ?? "";
  await shot(intruder, "dex-ola-refused");
  const s2 = await sessionStatus(intruder);
  c.expect(s2 !== 200 && /Sign in the usual way/.test(body), `Ola through Dex (her email is trusted, but she has a passkey) is refused: "${body.replace(/\s+/g, " ").slice(0, 160)}"`, `Ola got a session through Dex (${s2}); trail ${t2.join(" -> ")}`);
  await intruder.context.close();
});

await step(4, "The CLI over TLS: device sign-in, an authoring call, seed", async (c) => {
  if (!dana) throw new Error("check 3 didn't sign Dana in");
  // A separate config folder for Dana's sign-in, so the admin token stays for the rest.
  const env = cleanEnv({ ARONIA_CONFIG_DIR: join(work, "cli-dana"), ARONIA_AGENT: "0" });
  fs.mkdirSync(join(work, "cli-dana"), { recursive: true });
  const child = spawn("dotnet", [cliDll, "login", "--device", "--env", "production", "--json"], { env, cwd: projectDir });
  let stderr = "";
  let stdout = "";
  child.stderr.on("data", (d) => (stderr += d));
  child.stdout.on("data", (d) => (stdout += d));
  const exited = new Promise((r) => child.on("exit", r));
  let link = null;
  for (let i = 0; i < 120 && !link; i++) {
    link = /\(or open (\S+)\)/.exec(stderr)?.[1] ?? null;
    await sleep(250);
  }
  if (!c.expect(link?.startsWith(`${origin}/oauth/device`), `aronia login --device printed ${link}`, `no device link: ${stderr}`)) {
    child.kill();
    return;
  }
  await dana.page.goto(link);
  const trail = await drive(dana, (u, page) => false, { dexUser: "dana@example.com", ms: 12_000 });
  await shot(dana, "device-after");
  const code = await Promise.race([exited, sleep(30_000).then(() => "timeout")]);
  if (code === "timeout") child.kill();
  fs.writeFileSync(join(work, "cli-device.log"), `${stdout}\n${stderr}`);
  c.expect(code === 0, `the device sign-in completed (${trail.map((u) => u.replace(origin, "")).join(" -> ")})`, `login --device exited ${code}: ${stderr.slice(-500)}`);
  state.danaEnv = env;

  // The browser sign-in (OAuth with PKCE on a loopback redirect), its URL opened in Dana's browser.
  const bdir = join(work, "cli-browser");
  fs.mkdirSync(bdir, { recursive: true });
  const bchild = spawn("dotnet", [cliDll, "login", "--no-browser", "--env", "production", "--json"], { env: cleanEnv({ ARONIA_CONFIG_DIR: bdir, ARONIA_AGENT: "0" }), cwd: projectDir });
  let berr = "";
  bchild.stderr.on("data", (d) => (berr += d));
  bchild.stdout.on("data", (d) => (berr += d));
  const bexited = new Promise((r) => bchild.on("exit", r));
  let signInUrl = null;
  for (let i = 0; i < 120 && !signInUrl; i++) {
    signInUrl = /in your browser:\s+(\S+)/.exec(berr)?.[1] ?? null;
    await sleep(250);
  }
  if (c.expect(signInUrl?.startsWith(`${origin}/oauth/authorize`), `aronia login --no-browser printed ${signInUrl?.slice(0, 80)}…`, `no sign-in URL: ${berr.slice(0, 400)}`)) {
    await dana.page.goto(signInUrl);
    const btrail = await drive(dana, (u) => u.startsWith("http://127.0.0.1"), { dexUser: "dana@example.com", ms: 30_000 });
    const bcode = await Promise.race([bexited, sleep(20_000).then(() => "timeout")]);
    if (bcode === "timeout") bchild.kill();
    fs.writeFileSync(join(work, "cli-browser.log"), berr);
    c.expect(bcode === 0, `the CLI's browser sign-in completed through the loopback redirect (${btrail.map((u) => u.replace(origin, "").split("?")[0]).join(" -> ")})`, `login --no-browser exited ${bcode}: ${berr.slice(-400)}`);
  } else bchild.kill();
  const dcli = async (args, input) => {
    const res = await run("dotnet", [cliDll, ...args, "--json"], { env, cwd: projectDir, input });
    const line = res.stdout.trim().split("\n").filter((l) => l.startsWith("{")).pop();
    res.json = line ? JSON.parse(line) : null;
    fs.appendFileSync(join(work, "cli.log"), `$ (dana) aronia ${args.join(" ")}\n${res.stdout}\n${res.stderr}\n(exit ${res.code})\n\n`);
    return res;
  };
  state.dcli = dcli;
  const types = await dcli(["types", "--env", "production"]);
  c.expect(types.code === 0, "an authoring call as Dana (aronia types) works over https", `aronia types: ${types.stdout.slice(0, 300)} ${types.stderr.slice(0, 300)}`);
  // The seed: an article in it needs a person's approval here (Aronia:Approvals:Types=article), so its publish waits.
  const dry = await dcli(["seed", "--env", "production", "--dry-run"]);
  fs.writeFileSync(join(work, "seed-dry.json"), dry.stdout + dry.stderr);
  const token = dry.json?.meta?.confirmToken ?? dry.json?.confirmToken;
  c.note(`seed --dry-run exit ${dry.code}: ${(dry.json?.error ? JSON.stringify(dry.json.error) : dry.json?.ok ? "ok" : dry.stdout).slice(0, 400)}`);
  let seeded = token ? await dcli(["seed", "--env", "production", "--confirm", token]) : dry;
  if (!token && dry.json?.error?.reason === "approvalRequired") {
    const named = dry.json.error.fix?.input?.changeset;
    const exists = named ? (await api("GET", `changesets/${named}`, state.admin)).status : null;
    c.note(named ? `the seed's dry run (publish: true) is refused (approvalRequired), so there is no confirm token; its fix names changeset ${named}, which answers ${exists} (the dry run rolled it back)`
      : `the seed's dry run (publish: true) is refused (approvalRequired), so there is no confirm token; the refusal names no changeset and says: ${dry.json.error.hint}`);
    const plain = await dcli(["seed", "--env", "production"]);
    c.note(`aronia seed without --dry-run/--confirm: exit ${plain.code} ${JSON.stringify(plain.json?.error ?? plain.json?.data ?? {}).slice(0, 300)}`);
    const named2 = plain.json?.error?.fix?.input?.changeset;
    if (named2) c.note(`its fix names changeset ${named2}: ${(await api("GET", `changesets/${named2}`, state.admin)).status}`);
    // What a deployer can do: the same plan without publishing, then the review.
    fs.cpSync(join(root, "samples/seed"), join(work, "seed"), { recursive: true });
    const planPath = join(work, "seed/plan.yaml");
    fs.writeFileSync(planPath, fs.readFileSync(planPath, "utf8").replace(/^publish: true$/m, "publish: false"));
    seeded = await dcli(["apply", planPath, "--env", "production"]);
  }
  fs.writeFileSync(join(work, "seed.json"), seeded.stdout + seeded.stderr);
  const after = seeded.json;
  c.note(`seed exit ${seeded.code}: ${JSON.stringify(after?.error ?? after?.data ?? {}).slice(0, 500)}`);
  const cs = after?.data?.changeset?.id ?? after?.data?.changeset ?? after?.error?.details?.changeset ?? after?.error?.changeset;
  state.seedChangeset = typeof cs === "string" ? cs : null;
  // Whatever the CLI said, the seed's entries should exist (in its changeset) and the hero uploaded.
  const changesets = await api("GET", "changesets?limit=50", state.admin);
  const seedCs = (changesets.json?.items ?? changesets.json?.changesets ?? []).find((x) => x.title === "Seed the sample site");
  state.seedChangeset ??= seedCs?.id ?? null;
  c.note(`the seed's changeset: ${state.seedChangeset} (${seedCs?.state}, ${seedCs?.entryCount ?? seedCs?.entries?.length ?? "?"} entries)`);
  c.expect(state.seedChangeset || seeded.code === 0, "the seed's content is applied (in its changeset, waiting for approval, or published)", `the seed applied nothing: ${seeded.stdout.slice(0, 400)}`);
});

await step(5, "Approvals: four-eyes with step-up in /admin; direct publishes refused", async (c) => {
  if (!state.seedChangeset || !ola || !state.dcli) throw new Error("needs checks 2-4");
  const id = state.seedChangeset;
  const review = await state.dcli(["cs", "review", id, "--env", "production", "--comment", "The sample content"]);
  const url = review.json?.data?.approvalUrl;
  c.expect(review.code === 0 && url === `${origin}/admin/changesets/${id}`, `Dana asked for a review; the approval URL is ${url}`, `cs review: ${review.stdout.slice(0, 400)} ${review.stderr.slice(0, 300)}`);
  const early = await state.dcli(["cs", "publish", id, "--env", "production", "--dry-run"]);
  c.expect(early.json?.error?.reason === "approvalRequired", "publishing before an approval is refused (approvalRequired)", `publish before approval: ${JSON.stringify(early.json).slice(0, 300)}`);
  // Four-eyes: Dana, who wrote it, can't approve it in her (Dex) session.
  if (dana) {
    await dana.page.goto(url ?? `${origin}/admin/changesets/${id}`);
    const approveButton = dana.page.getByRole("button", { name: "Approve", exact: true });
    const offered = await approveButton.waitFor({ timeout: 15_000 }).then(() => true).catch(() => false);
    if (offered) {
      await approveButton.click();
      await dana.page.waitForTimeout(3000);
      // Asked to step up: through Dex (the provider's sign-in), then back on the approval page.
      if (/\/auth\/step-up/.test(dana.page.url())) {
        c.note(`Dana is asked to step up first (${((await dana.page.textContent("body").catch(() => "")) ?? "").replace(/\s+/g, " ").slice(0, 120)})`);
        await drive(dana, async (u, page) => u.includes(`/admin/changesets/${id}`) || /Not confirmed/.test((await page.textContent("body").catch(() => "")) ?? ""), { dexUser: "dana@example.com", ms: 30_000 });
        await dana.page.waitForTimeout(3000);
        if (await approveButton.count()) {
          await approveButton.click().catch(() => {});
          await dana.page.waitForTimeout(3000);
        }
      }
    }
    await shot(dana, "four-eyes");
    const said = ((await dana.page.textContent("main").catch(() => "")) ?? "").replace(/\s+/g, " ");
    const approvedByDana = /Approved\. This changeset is ready to publish/.test(said);
    c.expect(!approvedByDana, `Dana can't approve it: Dex sends no second-factor claim (amr), so her provider sign-in is no step-up (${offered ? "Approve offered" : "no Approve button"}; ${dana.page.url().replace(origin, "")}: "${said.slice(0, 200)}")`, `Dana approved her own changeset: ${said.slice(0, 200)}`);
  }
  // Ola approves in the browser: a step-up if her passkey sign-in is older than the window.
  await ola.page.goto(url ?? `${origin}/admin/changesets/${id}`);
  await ola.page.getByRole("button", { name: "Approve", exact: true }).waitFor({ timeout: 20_000 });
  await shot(ola, "approval-page");
  await ola.page.getByRole("button", { name: "Approve", exact: true }).click();
  const outcome = await Promise.race([
    ola.page.waitForURL(/\/auth\/step-up/, { timeout: 20_000 }).then(() => "step-up"),
    ola.page.getByText("Approved. This changeset is ready to publish").waitFor({ timeout: 20_000 }).then(() => "approved"),
  ]).catch((e) => `neither: ${e.message.split("\n")[0]}`);
  if (outcome === "step-up") {
    await ola.page.getByRole("button", { name: "Confirm with your passkey" }).click();
    await ola.page.getByText("Approved. This changeset is ready to publish").waitFor({ timeout: 20_000 });
  }
  await shot(ola, "approved");
  c.expect(outcome === "approved" || outcome === "step-up", `Ola approved in /admin (${outcome === "step-up" ? "after a step-up with her passkey" : "her passkey sign-in is a step-up within the window"})`, `approve: ${outcome}`);
  const pub = await state.dcli(["cs", "publish", id, "--env", "production", "--dry-run"]);
  const tok = pub.json?.meta?.confirmToken;
  const real = tok ? await state.dcli(["cs", "publish", id, "--env", "production", "--confirm", tok]) : pub;
  c.expect(real.code === 0, "Dana published the approved changeset", `publish: ${real.stdout.slice(0, 400)}`);
  const home = await query("sites/main/resolve?path=/");
  c.expect(home.status === 200 && home.json?.entry?.fields?.heading === "Halvard Outdoor", "the Query API serves the seeded front page through the proxy", `resolve /: ${home.status} ${home.text.slice(0, 200)}`);
  const article = await query("entries?site=main&type=article&limit=1");
  const articleId = article.json?.items?.[0]?.id ?? article.json?.entries?.[0]?.id;
  state.articleId = articleId;
  // A direct publish of an article (no changeset) is refused here: there is nothing to approve.
  if (articleId) {
    const edit = await api("PATCH", `entries/${articleId}`, state.admin, { locale: "en", set: { heading: "Edited directly" } });
    const direct = await api("POST", `entries/${articleId}/publish`, state.admin, { locales: ["en"] });
    c.expect(direct.status === 403 && /approval/i.test(direct.json?.reason ?? ""), `a direct publish of an article is refused (${direct.status} ${direct.json?.reason})`, `direct publish: edit ${edit.status}, publish ${direct.status} ${direct.text.slice(0, 300)}`);
  }
  // Four-eyes: Ola, stepped up, writes to a changeset herself and approves it: her approval doesn't count.
  if (articleId) {
    const session = await ola.page.evaluate(async () => (await fetch("/auth/session/token", { method: "POST", credentials: "same-origin" })).json());
    const olaToken = session?.access_token;
    const own = await api("POST", "changesets", olaToken, { title: "Ola's own edit" });
    const ownId = own.json?.changeset?.id ?? own.json?.id;
    const w = await api("PATCH", `entries/${articleId}`, olaToken, { changeset: ownId, locale: "en", set: { heading: "Edited by Ola" } });
    const rr = await api("POST", `changesets/${ownId}/request-review`, olaToken, {});
    const ap = await api("POST", `changesets/${ownId}/approve`, olaToken, { contentHash: rr.json?.contentHash });
    const pu = await api("POST", `changesets/${ownId}/publish`, olaToken, {});
    c.note(`Ola's own changeset: create ${own.status}, write ${w.status}, review ${rr.status}, approve ${ap.status} ${ap.json?.reason ?? ""}, publish ${pu.status} ${pu.json?.reason ?? ""}`);
    const refusedApproval = ap.status === 403 && ap.json?.reason === "authorCannotApprove";
    c.expect((refusedApproval || ap.status === 200) && pu.status === 403 && pu.json?.reason === "approvalRequired",
      `four-eyes: Ola, stepped up, can't approve her own changeset (${refusedApproval ? "approve: 403 authorCannotApprove" : "her approval is recorded but doesn't count"}; publish: 403 approvalRequired)`,
      `four-eyes: approve ${ap.status} ${ap.text.slice(0, 200)}; publish ${pu.status} ${pu.text.slice(0, 200)}`);
    await api("POST", `changesets/${ownId}/abandon`, olaToken, {});
  }
  const pages = await query("entries?site=main&type=landingPage&limit=5");
  const about = (pages.json?.items ?? []).find((x) => x.fields?.slug === "about");
  if (about) {
    const e2 = await api("PATCH", `entries/${about.id}`, state.admin, { locale: "en", set: { summary: "About, published directly." } });
    const p2 = await api("POST", `entries/${about.id}/publish`, state.admin, { locales: ["en"] });
    c.expect(p2.status === 200, "a direct publish of a landing page (no approval needed for it) works", `landing page publish: edit ${e2.status} publish ${p2.status} ${p2.text.slice(0, 300)}`);
    state.aboutId = about.id;
  }
});

await step(6, "Blobs on S3: the hero's original and transforms through the proxy", async (c) => {
  const keys = await bucketKeys();
  const blobs = keys.filter((k) => k.startsWith("blobs/"));
  c.expect(blobs.length > 0, `the bucket holds ${blobs.length} blob(s) (${blobs.slice(0, 2).join(", ")})`, `no blobs in the bucket: ${keys.join(", ") || "(empty)"}`);
  const articles = await query("entries?site=main&type=article&limit=10");
  const asset = (articles.json?.items ?? []).map((x) => x.fields?.hero).find((h) => h);
  const url = asset?.url;
  c.note(`the hero: ${JSON.stringify(asset).slice(0, 300)}`);
  if (!c.expect(url, "the published asset has a URL", `no asset URL in ${JSON.stringify(asset).slice(0, 300)}`)) return;
  c.expect(!/^https?:/.test(url) || url.startsWith(origin), `the asset URL is relative or on the public origin (${url})`, `asset URL ${url}`);
  const abs = new URL(url, origin).toString();
  const original = await request(abs);
  c.expect(original.status === 200 && /image\//.test(original.headers["content-type"] ?? ""), `the original: ${original.status} ${original.headers["content-type"]} ${original.buf.length} bytes, Cache-Control "${original.headers["cache-control"]}", ETag ${original.headers.etag}`, `original: ${original.status} ${original.text.slice(0, 200)}`);
  c.expect(/immutable/.test(original.headers["cache-control"] ?? ""), "a versioned asset URL is immutable", `Cache-Control: ${original.headers["cache-control"]}`);
  const range = await request(abs, { headers: { range: "bytes=0-99" } });
  c.expect(range.status === 206 && range.buf.length === 100, "a range request through the proxy answers 206 with 100 bytes", `range: ${range.status} ${range.buf.length}`);
  const policy0 = await query("media/policy");
  const width = policy0.json?.widths?.[0] ?? 320;
  c.note(`the transform policy: ${policy0.text.slice(0, 200)}`);
  for (const [label, params] of [
    ["preset card", "preset=card"],
    [`webp w=${width} (unsigned, in the policy)`, `w=${width}&fmt=webp`],
    ["avif preset card (Accept: image/avif)", "preset=card"],
    [`avif w=${width}`, `w=${width}&fmt=avif`],
    ["outside the policy (w=333) without a signature", "w=333&fmt=webp"],
  ]) {
    const u = `${abs}${abs.includes("?") ? "&" : "?"}${params}`;
    const res = await request(u, { headers: label.includes("Accept: image/avif") ? { accept: "image/avif,image/webp,*/*" } : {} });
    if (label.startsWith("outside")) {
      c.expect(res.status === 403 && res.json?.reason === "signatureRequired", `${label}: 403 signatureRequired`, `${label}: ${res.status} ${res.text.slice(0, 200)}`);
      continue;
    }
    c.expect(res.status === 200, `${label}: ${res.status} ${res.headers["content-type"]} ${res.buf.length} bytes, Cache-Control "${res.headers["cache-control"]}"`, `${label} (${u}): ${res.status} ${res.text.slice(0, 200)}`);
  }
  const after = await bucketKeys();
  const transforms = after.filter((k) => k.startsWith("transforms/"));
  c.expect(transforms.length > 0, `transforms are kept in the bucket (${transforms.length})`, `no transforms in the bucket: ${after.join(", ")}`);
  const policy = await query("media/policy");
  c.expect(policy.status === 200 && strayUrls(policy.text).length === 0, "the media policy names no internal URL", `media/policy: ${policy.status} ${strayUrls(policy.text)}`);
});

await step(7, "Webhooks: revalidation and events, signed, delivered over https", async (c) => {
  // The seed's publish (check 5) and the direct ones queued deliveries; the worker sends them.
  const deadline = Date.now() + 60_000;
  while (Date.now() < deadline && !(deliveries.some((d) => d.path === "/revalidate") && deliveries.some((d) => d.path === "/events"))) await sleep(500);
  const front = deliveries.filter((d) => d.path === "/revalidate");
  const events = deliveries.filter((d) => d.path === "/events");
  c.expect(front.length > 0, `${front.length} revalidation deliveries reached https://hooks.localhost:${httpsPort}/revalidate`, "no revalidation delivery");
  c.expect(events.length > 0, `${events.length} event deliveries reached /events`, "no event delivery");
  const bad = deliveries.filter((d) => !verifySignature(d, d.path === "/revalidate" ? hookSecrets.front : hookSecrets.events));
  c.expect(deliveries.length > 0 && bad.length === 0, "every delivery's webhook-signature verifies (HMAC-SHA256 over id.timestamp.body)", `${bad.length} deliveries fail verification: ${JSON.stringify(bad[0]?.headers)}`);
  const stray = deliveries.flatMap((d) => strayUrls(d.body));
  c.expect(stray.length === 0, "no payload names an internal URL", `stray URLs in payloads: ${[...new Set(stray)].join(", ")}`);
  if (front[0]) c.note(`a revalidation payload: ${front[0].body.slice(0, 300)}`);
  if (events[0]) c.note(`an event: ${events[0].body.slice(0, 300)}`);
});

await step(8, "Restart (a deploy): sessions, tokens and a scheduled publish due during the downtime", async (c) => {
  if (!state.aboutId) throw new Error("needs check 5's landing page");
  // A changeset changing the about page, scheduled for 40 s from now (a landing page needs no approval here).
  const cs = await api("POST", "changesets", state.admin, { title: "Scheduled during the deploy" });
  const csId = cs.json?.changeset?.id ?? cs.json?.id;
  const edit = await api("PATCH", `entries/${state.aboutId}`, state.admin, { changeset: csId, locale: "en", set: { heading: "About (scheduled)" } });
  const at = new Date(Date.now() + 40_000).toISOString();
  const sched = await api("POST", `changesets/${csId}/schedule`, state.admin, { publishAt: at });
  if (!c.expect(sched.status === 200, `a changeset is scheduled for ${at}`, `schedule: cs ${cs.status} edit ${edit.status} schedule ${sched.status} ${sched.text.slice(0, 300)}`)) return;
  const olaBefore = ola ? await sessionStatus(ola) : null;
  const danaBefore = await state.dcli?.(["types", "--env", "production"]);
  await stopHost(prod);
  const stoppedAt = Date.now();
  c.ok("the host stopped (SIGTERM)");
  while (Date.now() < Date.parse(at) + 15_000) await sleep(1000);
  const downtime = Date.now() - stoppedAt;
  const mark = logLines("cms").count;
  prod = await startHost("cms", prodEnv(), direct);
  c.ok(`the host is back after ${(downtime / 1000).toFixed(0)} s down (ready in ${(prod.ready / 1000).toFixed(1)} s)`);
  let published = false;
  const t0 = Date.now();
  while (Date.now() - t0 < 60_000) {
    const res = await query("sites/main/resolve?path=/about");
    if (res.json?.entry?.fields?.heading === "About (scheduled)") {
      published = true;
      break;
    }
    await sleep(1000);
  }
  c.expect(published, `the publish due during the downtime happened ${((Date.now() - t0) / 1000).toFixed(0)} s after the start`, "the scheduled changeset didn't publish within 60 s of the start");
  if (ola) {
    const s = await sessionStatus(ola);
    c.expect(olaBefore === 200 && s === 200, "Ola's passkey session (aronia_session) survives the restart", `session before ${olaBefore}, after ${s}`);
    await ola.page.goto(`${origin}/admin/`);
    await ola.page.waitForTimeout(2000);
    c.expect(ola.page.url().startsWith(`${origin}/admin`), "the review UI still opens signed in", `admin after restart: ${ola.page.url()}`);
  }
  const admin = await api("GET", "users", state.admin);
  c.expect(admin.status === 200, "the bootstrap token still works", `admin token: ${admin.status}`);
  if (state.dcli) {
    const after = await state.dcli(["types", "--env", "production"]);
    c.expect(danaBefore?.code === 0 && after.code === 0, "Dana's CLI (OAuth device-flow token) still works", `CLI after restart: ${after.stdout.slice(0, 300)}`);
  }
  if (dana) {
    await dana.page.goto(`${origin}/admin/`);
    await dana.page.waitForTimeout(2000);
    const s = await sessionStatus(dana);
    c.expect(s === 200, "Dana's Dex session survives too", `Dana's session after restart: ${s}`);
  }
  const { out } = logLines("cms", mark);
  for (const l of out) c.note(`log after restart: ${l}`);
});

await step(9, "Rate limits behind the proxy (the query policy's default, 3000 a minute per network)", async (c) => {
  const read = (base, localAddress, headers) => request(`${base}/api/query/v1/sites/main/resolve?path=/`, { localAddress, headers });
  /** Sends up to n reads (16 at a time) and returns how many were answered before the first 429, or -1. */
  const exhaust = async (base, localAddress, spoof, n = 3100) => {
    let next = 0;
    let first429 = -1;
    let ok = 0;
    const t0 = Date.now();
    const worker = async () => {
      while (next < n && first429 < 0) {
        const i = next++;
        // A different /24 every time, so a trusted spoof would be a different network each request.
        const headers = spoof ? { "x-forwarded-for": `10.${(i >> 8) & 255}.${i & 255}.7` } : {};
        const res = await read(base, localAddress, headers);
        if (i === 0) c.note(`${base} from ${localAddress}${spoof ? " (a different spoofed X-Forwarded-For each time)" : ""}: RateLimit-Policy ${res.headers["ratelimit-policy"]}`);
        if (res.status === 429 && first429 < 0) first429 = ok;
        else if (res.status === 200) ok++;
      }
    };
    await Promise.all(Array.from({ length: 16 }, worker));
    c.note(`${ok} reads answered 200 in ${((Date.now() - t0) / 1000).toFixed(1)} s`);
    return first429;
  };
  // Through Caddy from 127.0.2.5: the host sees Caddy (127.0.0.1, the known proxy) and takes the client from X-Forwarded-For.
  const firstA = await exhaust(origin, "127.0.2.5", false);
  c.expect(firstA >= 2900 && firstA <= 3000, `through the proxy, a client network is limited after ${firstA} reads`, `through the proxy: first 429 after ${firstA}`);
  const b = await read(origin, "127.0.3.5");
  c.expect(b.status === 200, "another client network through the same proxy isn't limited (the forwarded address is the key, not the proxy's)", `a second client through the proxy: ${b.status}`);
  // Spoofing through Caddy: Caddy replaces X-Forwarded-For from untrusted clients.
  const s = await read(origin, "127.0.2.5", { "x-forwarded-for": "203.0.113.9" });
  c.expect(s.status === 429, "a limited client sending its own X-Forwarded-For through the proxy is still limited", `spoof through the proxy: ${s.status}`);
  // Directly to the host from 127.0.1.2 (not the known proxy), with a different X-Forwarded-For each time.
  const firstD = await exhaust(direct, "127.0.1.2", true);
  c.expect(firstD >= 2900 && firstD <= 3000, `directly, spoofed X-Forwarded-For is ignored: limited after ${firstD} reads`, `direct with spoofed X-Forwarded-For: first 429 after ${firstD}`);
  const warn = logLines("cms").out.filter((l) => /X-Forwarded-For/.test(l));
  c.note(`the host's warning about unapplied forwarding headers: ${warn[0] ?? "(none)"}`);
  // The shortcut 09 warns against: ASP.NET Core's ASPNETCORE_FORWARDEDHEADERS_ENABLED trusts X-Forwarded-For from anyone.
  await stopHost(prod);
  const shortcut = prodEnv({ ASPNETCORE_FORWARDEDHEADERS_ENABLED: "true" });
  delete shortcut.Aronia__ForwardedHeaders__KnownProxies__0;
  prod = await startHost("cms-shortcut", shortcut, direct);
  const firstS = await exhaust(direct, "127.0.1.3", true);
  c.expect(firstS < 0, "with ASPNETCORE_FORWARDEDHEADERS_ENABLED=true instead (the shortcut 09 warns against), the same spoofing client is never limited: the docs' warning holds", `the shortcut limited the spoofing client after ${firstS}`);
  await stopHost(prod);
  prod = await startHost("cms", prodEnv(), direct);
});

await step(10, "Backup and restore into a staging host: restored mode, outbound held, adopt", async (c) => {
  const dump = join(work, "aronia.dump");
  const d = await run(containerCli, ["exec", pgContainer, "pg_dump", "-h", "127.0.0.1", "-p", pgPort, "-U", "postgres", "-Fc", "aronia"]);
  fs.writeFileSync(dump, d.buf);
  if (!c.expect(d.code === 0 && d.buf.length > 1000, `pg_dump -Fc: ${(d.buf.length / 1024).toFixed(0)} KB`, `pg_dump failed: ${d.stderr}`)) return;
  await sql("CREATE DATABASE aronia_staging");
  const r = await run(containerCli, ["exec", "-i", pgContainer, "pg_restore", "-h", "127.0.0.1", "-p", pgPort, "-U", "postgres", "-d", "aronia_staging", "--no-owner"], { input: d.buf });
  c.expect(r.code === 0, "pg_restore into a fresh database", `pg_restore exit ${r.code}: ${r.stderr.slice(0, 500)}`);
  const mailsBefore = (await mails()).length;
  const deliveriesBefore = deliveries.length;
  const stagingEnv = prodEnv({
    ASPNETCORE_ENVIRONMENT: "Staging",
    ASPNETCORE_URLS: staging,
    ConnectionStrings__aronia: `Host=127.0.0.1;Port=${pgPort};Username=postgres;Password=postgres;Database=aronia_staging`,
    Aronia__Identity__Issuer: staging,
    Aronia__ForwardedHeaders__KnownProxies__0: "",
  });
  delete stagingEnv.Aronia__ForwardedHeaders__KnownProxies__0;
  let stage;
  try {
    stage = await startHost("staging", stagingEnv, staging);
  } catch (error) {
    c.bad(`the staging host didn't start: ${error.message}; ${logLines("staging").out.slice(-5).join(" || ")}`);
    return;
  }
  c.ok(`the staging host is ready over the restored database in ${(stage.ready / 1000).toFixed(1)} s`);
  try {
    const login = await cli(["login", "--token", "-", "--env", "staging"], { input: state.admin + "\n" });
    c.expect(login.code === 0, "the CLI signs in to staging with production's admin token (the token came with the dump)", `login staging: ${login.stdout.slice(0, 300)}`);
    const st = await cli(["env", "status", "--env", "staging"]);
    fs.writeFileSync(join(work, "env-status-staging.json"), st.stdout);
    c.expect(/restored/i.test(st.stdout) && /true/.test(JSON.stringify(st.json?.data?.restored ?? st.json?.data)), `aronia env status reports restored mode: ${JSON.stringify(st.json?.data).slice(0, 300)}`, `env status: ${st.stdout.slice(0, 400)}`);
    const doc = await cli(["doctor", "--env", "staging"]);
    fs.writeFileSync(join(work, "doctor-staging.json"), doc.stdout);
    c.expect(/restored/i.test(doc.stdout), "aronia doctor mentions restored mode", `doctor on staging: ${doc.stdout.slice(0, 400)}`);
    // Reads match production.
    for (const path of ["sites/main/resolve?path=/", "entries?site=main&type=article&limit=10", "sites/main/resolve?path=/about"]) {
      const [p, s] = await Promise.all([query(path), query(path, staging)]);
      const strip = (j) => JSON.stringify(j, (k, v) => (k === "url" && typeof v === "string" ? v.replace(/^https?:\/\/[^/]+/, "") : v));
      c.expect(p.status === 200 && strip(p.json) === strip(s.json), `staging reads ${path} as production does`, `${path}: prod ${p.status}, staging ${s.status}; differ`);
    }
    // Blobs: the bucket is shared.
    const stArticles = await query("entries?site=main&type=article&limit=10", staging);
    const url = (stArticles.json?.items ?? []).map((x) => x.fields?.hero?.url).find((u) => u);
    if (url) {
      const res = await request(new URL(url, staging).toString());
      c.expect(res.status === 200, `staging serves the asset from the shared bucket (${res.status})`, `staging asset: ${res.status}`);
    }
    // Outbound held: a publish on staging sends no webhook; an invitation sends no email.
    const pages = await query("entries?site=main&type=landingPage&limit=5", staging);
    const about = (pages.json?.items ?? []).find((x) => x.fields?.slug === "about");
    const e = await api("PATCH", `entries/${about.id}`, state.admin, { locale: "en", set: { summary: "Changed on staging." } }, { base: staging });
    const p = await api("POST", `entries/${about.id}/publish`, state.admin, { locales: ["en"] }, { base: staging });
    c.expect(p.status === 200, "a publish on staging works", `staging publish: ${e.status} ${p.status} ${p.text.slice(0, 200)}`);
    const inv = await api("POST", "users", state.admin, { email: "erik@example.com", name: "Erik", roles: ["viewer"] }, { base: staging });
    c.note(`users.invite on staging: ${inv.status} ${inv.json?.reason ?? ""} ${inv.json?.title ?? inv.json?.detail ?? ""}`.slice(0, 300));
    await sleep(15_000);
    c.expect(deliveries.length === deliveriesBefore, "no webhook went out from the restored copy (15 s)", `${deliveries.length - deliveriesBefore} deliveries from staging: ${deliveries.slice(deliveriesBefore).map((x) => x.path)}`);
    const mailsAfter = (await mails()).length;
    c.expect(mailsAfter === mailsBefore, "no email went out from the restored copy", `${mailsAfter - mailsBefore} emails from staging`);
    // Adopt.
    const adopt = await cliConfirmed(["env", "adopt", "--env", "staging"]);
    fs.writeFileSync(join(work, "env-adopt.json"), `${adopt.dry.stdout}\n${adopt.real?.stdout ?? ""}`);
    c.note(`env adopt --dry-run: ${JSON.stringify(adopt.dry.json?.data ?? adopt.dry.json?.error).slice(0, 300)}`);
    const st2 = await cli(["env", "status", "--env", "staging"]);
    c.expect(adopt.real?.code === 0 && !/"restored":\s*true/.test(st2.stdout), `aronia env adopt cleared restored mode: ${JSON.stringify(st2.json?.data).slice(0, 200)}`, `adopt: ${adopt.real?.stdout.slice(0, 300) ?? adopt.dry.stdout.slice(0, 300)}; status ${st2.stdout.slice(0, 200)}`);
  } finally {
    await stopHost(stage);
  }
});

await step(11, "Security headers and cookies through the proxy", async (c) => {
  const pages = {
    "/admin/": `${origin}/admin/`,
    "/oauth/signin": null,
    "/oauth/device": `${origin}/oauth/device`,
    "Query API": `${origin}/api/query/v1/sites/main/resolve?path=/`,
    "Authoring API": `${origin}/api/authoring/v1/operations`,
  };
  // The sign-in page an authorization request lands on (/admin's own sign-in goes there).
  const signin = await request(`${origin}/auth/signin?return=%2Fadmin%2F`);
  pages["/oauth/signin"] = new URL(signin.headers.location ?? "/oauth/signin", origin).toString();
  c.note(`/auth/signin: ${signin.status} -> ${signin.headers.location}`);
  for (const [label, url] of Object.entries(pages)) {
    const res = await request(url, label === "Authoring API" ? { headers: { authorization: `Bearer ${state.admin}` } } : {});
    const h = res.headers;
    c.note(
      `${label} ${res.status}: CSP ${h["content-security-policy"] ? `"${h["content-security-policy"].slice(0, 140)}"` : "none"}; HSTS ${h["strict-transport-security"] ?? "none"}; nosniff ${h["x-content-type-options"] ?? "none"}; Referrer-Policy ${h["referrer-policy"] ?? "none"}; X-Frame-Options ${h["x-frame-options"] ?? "none"}; Set-Cookie ${(h["set-cookie"] ?? []).map((x) => x.split(";").slice(1).join(";").trim()).join(" | ") || "none"}`,
    );
    if (label.startsWith("/")) {
      c.expect(/frame-ancestors 'none'/.test(h["content-security-policy"] ?? "") && !/unsafe-inline/.test(h["content-security-policy"] ?? ""), `${label} has a strict CSP with frame-ancestors 'none'`, `${label} CSP: ${h["content-security-policy"]}`);
      const cookies = h["set-cookie"] ?? [];
      const insecure = cookies.filter((k) => !/;\s*secure/i.test(k) || !/;\s*httponly/i.test(k));
      c.expect(insecure.length === 0, `${label}: every cookie it sets is Secure and HttpOnly (${cookies.length})`, `${label} cookies without Secure/HttpOnly: ${insecure.join(" | ")}`);
    }
    if (label.startsWith("/")) c.expect(h["x-content-type-options"] === "nosniff", `${label}: X-Content-Type-Options nosniff`, `${label}: no nosniff`);
    else c.note(`${label}: X-Content-Type-Options ${h["x-content-type-options"] ?? "not sent"} (content type ${h["content-type"]})`);
  }
  const hsts = (await request(`${origin}/admin/`)).headers["strict-transport-security"];
  c.note(`HSTS: ${hsts ?? "not sent by the host (the docs don't promise it; a deployer sets it at the proxy)"}`);
  if (ola) {
    const all = await ola.context.cookies(origin);
    for (const k of all) c.note(`browser cookie ${k.name}: secure ${k.secure}, httpOnly ${k.httpOnly}, sameSite ${k.sameSite}`);
    c.expect(all.every((k) => k.secure), "every cookie the browser holds for the origin is Secure", `cookies: ${JSON.stringify(all.map((k) => [k.name, k.secure]))}`);
  }
});

// ---------------------------------------------------------------- done

for (const h of hosts) await stopHost(h);
await browser?.close().catch(() => {});
receiver.close();
writeSummary();
const failed = results.filter((r) => r.status !== "PASS");
console.error(`\n${results.length - failed.length}/${results.length} checks passed. ${join(work, "summary.md")}`);
process.exit(failed.length ? 1 : 0);
