#!/usr/bin/env node
// Plays the parts around an Aronia host's remote MCP server for scripts/e2e-mcp.sh (docs/spec/08-agents.md#mcp-server):
//
//   node scripts/mcp-claude.mjs oidc <port>          a fake OIDC provider (discovery, JWKS, authorize, token with RS256
//                                                     ID tokens) that signs in kari@example.com at once, and serves the
//                                                     "Claude" client's metadata document at /claude/client.json
//   node scripts/mcp-claude.mjs claude <host> <oidc>  "Claude": discovery from the 401, the authorization code flow with
//                                                     PKCE through the provider and the consent page (as a browser),
//                                                     then MCP over Streamable HTTP: initialize, tools/list, whoami,
//                                                     find_entries, update_entry (Markdown), preview_link. Prints the
//                                                     changeset and preview token as JSON on its last line.
//   node scripts/mcp-claude.mjs browser <url>        the person's browser for `aronia login --no-browser`: follows the
//                                                     authorization URL through the provider and the consent page and
//                                                     hands the code to the CLI's loopback listener.
//   node scripts/mcp-claude.mjs register <host>      an MCP host without a metadata document: registers itself (dynamic
//                                                     client registration, a loopback redirect), signs in like "Claude"
//                                                     and calls whoami over MCP. Prints the client id and label as JSON.
//   node scripts/mcp-claude.mjs device <url>         the person on another device for `aronia login --device`: opens the
//                                                     printed link (the code filled in), signs in at the provider and
//                                                     approves the consent page, which shows the code again.
//
// Offline: nothing leaves the machine. No dependencies beyond Node.
import { createServer } from "node:http";
import { createHash, generateKeyPairSync, randomBytes, sign } from "node:crypto";

const b64 = (buf) => Buffer.from(buf).toString("base64url");
const fail = (message) => {
  console.error(`mcp-claude: ${message}`);
  process.exit(1);
};

function oidc(port) {
  const authority = `http://127.0.0.1:${port}`;
  const { privateKey, publicKey } = generateKeyPairSync("rsa", { modulusLength: 2048 });
  const jwk = { ...publicKey.export({ format: "jwk" }), use: "sig", alg: "RS256", kid: "e2e" };
  const codes = new Map();
  const client = {
    client_id: `${authority}/claude/client.json`,
    client_name: "Claude",
    redirect_uris: [`http://127.0.0.1:${port}/claude/callback`],
    grant_types: ["authorization_code", "refresh_token"],
    response_types: ["code"],
    token_endpoint_auth_method: "none",
  };
  const json = (res, body, status = 200) => {
    res.writeHead(status, { "Content-Type": "application/json" });
    res.end(JSON.stringify(body));
  };
  createServer((req, res) => {
    const url = new URL(req.url, authority);
    if (url.pathname === "/.well-known/openid-configuration") {
      return json(res, {
        issuer: authority, authorization_endpoint: `${authority}/authorize`, token_endpoint: `${authority}/token`, jwks_uri: `${authority}/jwks`,
        response_types_supported: ["code"], subject_types_supported: ["public"], id_token_signing_alg_values_supported: ["RS256"], code_challenge_methods_supported: ["S256"],
      });
    }
    if (url.pathname === "/jwks") return json(res, { keys: [jwk] });
    if (url.pathname === "/claude/client.json") return json(res, client);
    if (url.pathname === "/authorize") {
      const q = url.searchParams;
      const code = b64(randomBytes(24));
      codes.set(code, { clientId: q.get("client_id"), redirect: q.get("redirect_uri"), nonce: q.get("nonce"), challenge: q.get("code_challenge") });
      res.writeHead(302, { Location: `${q.get("redirect_uri")}?code=${encodeURIComponent(code)}&state=${encodeURIComponent(q.get("state") ?? "")}` });
      return res.end();
    }
    if (url.pathname === "/token" && req.method === "POST") {
      let body = "";
      req.on("data", (d) => (body += d)).on("end", () => {
        const form = new URLSearchParams(body);
        const grant = codes.get(form.get("code"));
        codes.delete(form.get("code"));
        if (!grant || grant.redirect !== form.get("redirect_uri") || (grant.challenge && b64(createHash("sha256").update(form.get("code_verifier") ?? "").digest()) !== grant.challenge)) {
          return json(res, { error: "invalid_grant" }, 400);
        }
        const now = Math.floor(Date.now() / 1000);
        const header = b64(JSON.stringify({ alg: "RS256", typ: "JWT", kid: "e2e" }));
        const payload = b64(JSON.stringify({
          iss: authority, sub: "kari-0001", aud: grant.clientId, iat: now, nbf: now - 60, exp: now + 600, nonce: grant.nonce,
          email: "kari@example.com", email_verified: true, name: "Kari Nordmann",
        }));
        const signature = b64(sign("sha256", Buffer.from(`${header}.${payload}`), privateKey));
        json(res, { access_token: b64(randomBytes(16)), token_type: "Bearer", expires_in: 600, id_token: `${header}.${payload}.${signature}` });
      });
      return;
    }
    res.writeHead(404);
    res.end();
  }).listen(Number(port), "127.0.0.1", () => console.log(`fake OIDC provider at ${authority}`));
}

/** A browser's cookie jar and manual redirects. */
class Browser {
  cookies = new Map();
  async fetch(url, init = {}) {
    const target = new URL(url);
    const cookie = [...this.cookies.entries()].filter(([, c]) => c.host === target.host && target.pathname.startsWith(c.path)).map(([n, c]) => `${n}=${c.value}`).join("; ");
    const res = await fetch(url, { ...init, redirect: "manual", headers: { ...(init.headers ?? {}), ...(cookie ? { Cookie: cookie } : {}) } });
    for (const line of res.headers.getSetCookie()) {
      const [pair, ...attrs] = line.split(";").map((s) => s.trim());
      const eq = pair.indexOf("=");
      const path = attrs.find((a) => a.toLowerCase().startsWith("path="))?.slice(5) ?? "/";
      const expired = attrs.some((a) => /^max-age=0$/i.test(a) || (/^expires=/i.test(a) && Date.parse(a.slice(8)) < Date.now()));
      if (expired) this.cookies.delete(pair.slice(0, eq));
      else this.cookies.set(pair.slice(0, eq), { value: pair.slice(eq + 1), host: target.host, path });
    }
    return res;
  }
}

/**
 * A browser on an authorization URL: follows redirects through the sign-in page and the provider's sign-in to the consent page, approves it
 * with the given scopes, and returns the URL it is sent back to (where `done` says the redirect URI begins).
 */
async function approve(start, done, scopes) {
  const browser = new Browser();
  let url = start;
  for (let hop = 0; hop < 10; hop++) {
    if (done(url)) return new URL(url);
    const res = await browser.fetch(url);
    if (res.status >= 300 && res.status < 400) {
      url = new URL(res.headers.get("location"), url).toString();
      continue;
    }
    const html = await res.text();
    if (res.status !== 200) fail(`${url} answered ${res.status}: ${html.slice(0, 400)}`);
    const provider = new URL(url).pathname === "/oauth/signin" ? /data-provider="[^"]+" href="([^"]+)"/.exec(html) : null;
    if (provider) {
      // The sign-in page (built-in users are on by default): through the identity provider.
      console.error("sign-in page: choosing the identity provider");
      url = new URL(provider[1].replaceAll("&amp;", "&"), url).toString();
      continue;
    }
    const hidden = (name) => new RegExp(`name="${name}" value="([^"]*)"`).exec(html)?.[1] ?? fail(`no ${name} on the consent page`);
    console.error("consent page: approving");
    const posted = await browser.fetch(new URL("/oauth/consent", url).toString(), {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded", Origin: new URL(url).origin },
      body: new URLSearchParams([["request", hidden("request")], ["csrf", hidden("csrf")], ["decision", "approve"], ...scopes.map((s) => ["scope", s])]).toString(),
    });
    if (posted.status !== 303) fail(`the consent post answered ${posted.status}`);
    url = new URL(posted.headers.get("location"), url).toString();
  }
  fail("too many redirects");
}

/** The person's browser for `aronia login --no-browser`: signs in, approves, and lets the CLI's loopback listener have the answer. */
async function browse(start) {
  const back = await approve(start, (url) => /^http:\/\/127\.0\.0\.1:\d+\/callback\?/.test(url), ["content:write", "content:publish"]);
  const res = await fetch(back);
  const page = await res.text();
  if (res.status !== 200 || !page.includes("Signed in")) fail(`the CLI's loopback answered ${res.status}: ${page.slice(0, 300)}`);
  console.error(`handed the code to the CLI at ${back.origin}`);
}

async function claude(host, oidcBase) {
  const clientId = `${oidcBase}/claude/client.json`;
  const redirectUri = `${oidcBase}/claude/callback`;
  // 1. The 401 names the protected resource metadata, which names the authorization server.
  const challenge = await fetch(`${host}/mcp`, { method: "POST", headers: { "Content-Type": "application/json" }, body: "{}" });
  if (challenge.status !== 401) fail(`/mcp answered ${challenge.status} without a token`);
  const metadataUrl = /resource_metadata="([^"]+)"/.exec(challenge.headers.get("www-authenticate") ?? "")?.[1] ?? fail("no resource_metadata in WWW-Authenticate");
  const prm = await (await fetch(metadataUrl)).json();
  const issuer = prm.authorization_servers[0];
  const as = await (await fetch(`${issuer}/.well-known/oauth-authorization-server`)).json();
  if (!as.client_id_metadata_document_supported || !as.code_challenge_methods_supported?.includes("S256")) fail("the authorization server lacks CIMD or S256");
  console.error(`discovered ${prm.resource} → ${issuer}`);

  // 2. Authorization code with PKCE; the browser signs in at the provider and approves the consent page.
  const verifier = b64(randomBytes(32));
  const challengeValue = b64(createHash("sha256").update(verifier).digest());
  const state = b64(randomBytes(16));
  const authorize = new URL(as.authorization_endpoint);
  for (const [k, v] of Object.entries({ response_type: "code", client_id: clientId, redirect_uri: redirectUri, state, code_challenge: challengeValue, code_challenge_method: "S256", scope: "content:read content:write", resource: prm.resource })) {
    authorize.searchParams.set(k, v);
  }
  const back = await approve(authorize.toString(), (url) => url.startsWith(redirectUri), ["content:write"]);
  if (!back || back.searchParams.get("state") !== state || back.searchParams.get("iss") !== issuer) fail(`bad authorization response: ${back}`);
  const tokens = await (await fetch(as.token_endpoint, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({ grant_type: "authorization_code", code: back.searchParams.get("code"), redirect_uri: redirectUri, client_id: clientId, code_verifier: verifier, resource: prm.resource }).toString(),
  })).json();
  if (!tokens.access_token?.startsWith("aro_")) fail(`no access token: ${JSON.stringify(tokens)}`);
  console.error(`signed in: ${tokens.scope}`);

  // 3. MCP over Streamable HTTP.
  let session = null;
  let id = 0;
  async function rpc(method, params, notification = false) {
    const res = await fetch(`${host}/mcp`, {
      method: "POST",
      headers: {
        Authorization: `Bearer ${tokens.access_token}`, "Content-Type": "application/json", Accept: "application/json, text/event-stream",
        ...(session ? { "Mcp-Session-Id": session, "MCP-Protocol-Version": "2025-11-25" } : {}),
      },
      body: JSON.stringify(notification ? { jsonrpc: "2.0", method, params } : { jsonrpc: "2.0", id: ++id, method, params }),
    });
    session = res.headers.get("mcp-session-id") ?? session;
    if (notification) return null;
    const text = await res.text();
    const data = res.headers.get("content-type")?.includes("text/event-stream")
      ? text.split("\n").filter((l) => l.startsWith("data: ")).map((l) => JSON.parse(l.slice(6))).find((m) => m.id === id)
      : JSON.parse(text);
    if (!data || data.error) fail(`${method}: ${JSON.stringify(data?.error ?? text)}`);
    return data.result;
  }
  async function call(name, args = {}) {
    const result = await rpc("tools/call", { name, arguments: args });
    const body = JSON.parse(result.content[0].text);
    if (result.isError) fail(`${name}: ${JSON.stringify(body)}`);
    return body;
  }
  const init = await rpc("initialize", { protocolVersion: "2025-11-25", capabilities: {}, clientInfo: { name: "e2e-claude", version: "1" } });
  await rpc("notifications/initialized", {}, true);
  const tools = (await rpc("tools/list", {})).tools.map((t) => t.name);
  for (const tool of ["whoami", "find_entries", "update_entry", "publish_changeset", "preview_link"]) if (!tools.includes(tool)) fail(`no ${tool} tool`);
  console.error(`MCP: ${init.serverInfo.name}, ${tools.length} tools`);
  const me = await call("whoami");
  if (me.actor.id !== "kari@example.com" || !me.actor.agent) fail(`whoami: ${JSON.stringify(me.actor)}`);
  const found = await call("find_entries", { type: ["landingPage"] });
  const home = found.items[0]?.id ?? fail("find_entries found no landing page");
  const edited = await call("update_entry", { entry: home, locale: "en", set: { heading: "Welcome from Claude", body: { $markdown: "Fresh **words**, drafted by an assistant." } } });
  if (edited.target.kind !== "changeset") fail(`the edit went to ${edited.target.kind}, not Claude's changeset`);
  const preview = await call("preview_link", { site: "main", changesets: [edited.target.changeset.id] });
  // An agent's changeset has no title: it is named from its owner and client, as each surface does.
  const target = edited.target.changeset;
  const named = target.title || `${target.owner?.client ?? "An agent"}'s changes for ${target.owner?.id ?? "someone"}`;
  if (target.title || target.kind !== "agent" || target.owner?.id !== "kari@example.com") fail(`the changeset: ${JSON.stringify(target)}`);
  console.error(`edited ${home} into ${named}`);
  // 4. It asks a person to review the changeset: in review, with the approval page (this host can't elicit, so the URL is in the result).
  if (!tools.includes("request_review")) fail("no request_review tool");
  const review = await call("request_review", { changeset: edited.target.changeset.id, comment: "New front page copy" });
  if (review.state !== "in_review") fail(`request_review left it ${review.state}`);
  if (!review.approvalUrl?.endsWith(`/admin/changesets/${edited.target.changeset.id}`) || review.approval?.elicited !== false) fail(`request_review: ${JSON.stringify(review.approval)}`);
  console.error(`review requested: a person approves at ${review.approvalUrl}`);
  console.log(JSON.stringify({ entry: home, changeset: edited.target.changeset.id, previewToken: preview.token, client: me.actor.client, approvalUrl: review.approvalUrl }));
}

/** An MCP host that registers itself (RFC 7591) with a loopback redirect, signs in through the consent page and calls whoami. */
async function register(host) {
  const challenge = await fetch(`${host}/mcp`, { method: "POST", headers: { "Content-Type": "application/json" }, body: "{}" });
  const metadataUrl = /resource_metadata="([^"]+)"/.exec(challenge.headers.get("www-authenticate") ?? "")?.[1] ?? fail("no resource_metadata in WWW-Authenticate");
  const prm = await (await fetch(metadataUrl)).json();
  const as = await (await fetch(`${prm.authorization_servers[0]}/.well-known/oauth-authorization-server`)).json();
  if (!as.registration_endpoint) fail("the authorization server offers no registration endpoint");
  const redirectUri = "http://127.0.0.1:49999/callback";
  const registered = await fetch(as.registration_endpoint, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ client_name: "Example Agent", redirect_uris: [redirectUri], grant_types: ["authorization_code", "refresh_token"], token_endpoint_auth_method: "none" }),
  });
  const client = await registered.json();
  if (registered.status !== 201 || !client.client_id) fail(`registration answered ${registered.status}: ${JSON.stringify(client)}`);
  console.error(`registered as ${client.client_id}`);
  const verifier = b64(randomBytes(32));
  const authorize = new URL(as.authorization_endpoint);
  for (const [k, v] of Object.entries({ response_type: "code", client_id: client.client_id, redirect_uri: redirectUri, state: "s1", code_challenge: b64(createHash("sha256").update(verifier).digest()),
    code_challenge_method: "S256", scope: "content:read content:write", resource: prm.resource })) {
    authorize.searchParams.set(k, v);
  }
  const back = await approve(authorize.toString(), (url) => url.startsWith(redirectUri), ["content:write"]);
  const tokens = await (await fetch(as.token_endpoint, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({ grant_type: "authorization_code", code: back.searchParams.get("code"), redirect_uri: redirectUri, client_id: client.client_id, code_verifier: verifier, resource: prm.resource }).toString(),
  })).json();
  if (!tokens.access_token?.startsWith("aro_")) fail(`no access token: ${JSON.stringify(tokens)}`);
  const res = await fetch(`${host}/mcp`, {
    method: "POST",
    headers: { Authorization: `Bearer ${tokens.access_token}`, "Content-Type": "application/json", Accept: "application/json, text/event-stream" },
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "initialize", params: { protocolVersion: "2025-11-25", capabilities: {}, clientInfo: { name: "e2e-agent", version: "1" } } }),
  });
  if (res.status !== 200) fail(`/mcp answered ${res.status} with the registered client's token`);
  await res.text();
  console.log(JSON.stringify({ clientId: client.client_id, scope: tokens.scope }));
}

/** The person on another device for `aronia login --device`: the printed link, the provider's sign-in, the consent page. */
async function device(link) {
  const browser = new Browser();
  const page = await browser.fetch(link);
  const html = await page.text();
  if (page.status !== 200) fail(`${link} answered ${page.status}`);
  const field = (name) => new RegExp(`name="${name}" value="([^"]*)"`).exec(html)?.[1] ?? fail(`no ${name} on the device page`);
  const code = field("user_code");
  const posted = await browser.fetch(new URL("/oauth/device", link).toString(), {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded", Origin: new URL(link).origin },
    body: new URLSearchParams([["csrf", field("csrf")], ["user_code", code]]).toString(),
  });
  if (posted.status !== 302 && posted.status !== 303) fail(`the device page's form answered ${posted.status}: ${(await posted.text()).slice(0, 300)}`);
  console.error(`entered ${code}`);
  // The sign-in page and the provider, to the consent page (approve() would post it expecting a redirect; a device's answers with a page).
  let url = new URL(posted.headers.get("location"), link).toString();
  for (let hop = 0; hop < 10; hop++) {
    const res = await browser.fetch(url);
    if (res.status >= 300 && res.status < 400) {
      url = new URL(res.headers.get("location"), url).toString();
      continue;
    }
    const consent = await res.text();
    const provider = new URL(url).pathname === "/oauth/signin" ? /data-provider="[^"]+" href="([^"]+)"/.exec(consent) : null;
    if (provider) {
      url = new URL(provider[1].replaceAll("&amp;", "&"), url).toString();
      continue;
    }
    if (!consent.includes(code)) fail("the consent page doesn't show the code");
    const hidden = (name) => new RegExp(`name="${name}" value="([^"]*)"`).exec(consent)?.[1] ?? fail(`no ${name} on the consent page`);
    const answered = await browser.fetch(new URL("/oauth/consent", url).toString(), {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded", Origin: new URL(url).origin },
      body: new URLSearchParams([["request", hidden("request")], ["csrf", hidden("csrf")], ["decision", "approve"], ["scope", "content:write"], ["scope", "content:publish"]]).toString(),
    });
    const done = await answered.text();
    if (answered.status !== 200 || !done.includes("Signed in")) fail(`the consent post answered ${answered.status}: ${done.slice(0, 300)}`);
    console.error("approved the device sign-in");
    return;
  }
  fail("too many redirects");
}

const [mode, ...args] = process.argv.slice(2);
if (mode === "oidc") oidc(args[0] ?? "3290");
else if (mode === "browser") await browse(args[0] ?? fail("usage: browser <authorization url>"));
else if (mode === "claude") await claude(args[0] ?? fail("usage: claude <host> <oidc>"), args[1] ?? fail("usage: claude <host> <oidc>"));
else if (mode === "register") await register(args[0] ?? fail("usage: register <host>"));
else if (mode === "device") await device(args[0] ?? fail("usage: device <url>"));
else fail("usage: node scripts/mcp-claude.mjs oidc <port> | claude <host> <oidc> | browser <url> | register <host> | device <url>");
