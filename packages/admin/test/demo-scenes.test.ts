// The demonstration's library world (demo/scenes.ts): the website's docs frame it live, so what a scene shows first works.
import { existsSync, readFileSync } from "node:fs";
import { describe, expect, it, vi } from "vitest";
import { photos } from "../demo/photos.js";
import { demoHost } from "../demo/host.js";
import { DEMO_OFFLINE, offlineDemo } from "../demo/offline.js";
import { assistantWorld, libraryWorld, sceneOf } from "../demo/scenes.js";
import { ids as journal, SITE as journalSite } from "../demo/content.js";
import { assistantChangeset } from "../testing/assistantFixtures.js";
import { fakeHost, type Handler, type Json } from "../testing/fakeHost.js";
import { publishingTogether } from "../testing/publishTogether.js";
import { assetIds, changesetRecords, changesets, ids } from "../testing/fixtures.js";
import { formIds } from "../testing/formsFixtures.js";

type Body = { [key: string]: Json };
const BASE = "/api/authoring/v1";

async function ask(host: Handler, method: string, path: string, body: Json = null): Promise<Body> {
  const answer = await host({ method, path: `${BASE}${path}`, body, authorization: null, idempotencyKey: null, file: null, confirmToken: null });
  expect(answer?.status, `${method} ${path}`).toBe(200);
  return answer!.body as Body;
}

async function send(host: Handler, method: string, path: string, body: Json = null): Promise<{ status: number; body: Body }> {
  const answer = await host({ method, path: `${BASE}${path}`, body, authorization: null, idempotencyKey: null, file: null, confirmToken: null });
  expect(answer?.status, `${method} ${path}`).toBeDefined();
  return { status: answer!.status, body: answer!.body as Body };
}

/** uploads.file over the fake host, with the photos served from demo/public as the build serves them beside index.html. */
async function photoOf(host: Handler, sha: string): Promise<Response> {
  const served = vi.spyOn(globalThis, "fetch").mockImplementation(async (address) => new Response(readFileSync(`${import.meta.dirname}/../demo/public/${String(address)}`), { headers: { "content-type": "image/jpeg" } }));
  try {
    return await fakeHost(host).fetch(`${BASE}/uploads/${sha.repeat(32)}/file?w=384`, { headers: { accept: "*/*" } });
  } finally {
    served.mockRestore();
  }
}

describe("the demonstration's scenes", () => {
  it("opens only the scenes it names", () => {
    expect(sceneOf("?scene=media")?.path).toBe("/assets");
    // A review with its pages (M24) opens in the journal world, whose preview page draws both sides.
    expect(sceneOf("?scene=compare")).toEqual({ world: "journal", path: `/changesets/${journal.springIssue}` });
    expect(sceneOf("?scene=toString")).toBeNull();
    expect(sceneOf("")).toBeNull();
  });

  it("follows an address through the redirects, and keeps what is made, published and deleted", async () => {
    expect(sceneOf("?scene=redirects")?.path).toBe("/content/types/redirect");
    const host = libraryWorld();
    expect((await ask(host, "GET", "/access"))["operations"]).toEqual(expect.arrayContaining(["redirects.list", "redirects.check"]));
    const outcome = async (address: string) => (await ask(host, "GET", `/redirects/check?site=main&address=${encodeURIComponent(address)}`))["outcome"];
    const froms = async () => ((await ask(host, "GET", "/redirects?site=main"))["items"] as Body[]).map((r) => r["from"]);
    expect(await outcome("/when-open")).toBe("page");
    expect(await outcome("/hours")).toBe("nothing");
    const made = await send(host, "POST", "/entries", { type: "redirect", site: "main", target: "shared", fields: { from: "/hours", to: { kind: "internal", ref: { id: ids.hours, type: "landingPage" } } } });
    expect(made.status).toBe(201);
    const id = String((made.body["entry"] as Body)["id"]);
    expect(await froms()).toContain("/hours");
    expect(await outcome("/hours")).toBe("nothing");
    await ask(host, "POST", `/entries/${id}/publish?dryRun=true`, {});
    expect(await outcome("/hours")).toBe("nothing");
    await ask(host, "POST", `/entries/${id}/publish`, {});
    expect(await outcome("/hours")).toBe("page");
    await ask(host, "POST", `/entries/${id}/delete`, {});
    expect(await froms()).not.toContain("/hours");
    // Every one of them opens in the editor.
    for (const row of (await ask(host, "GET", "/redirects?site=main&origin=manual"))["items"] as Body[]) await ask(host, "GET", `/entries/${String((row["entry"] as Body)["id"])}`);
  });

  it("answers the @ menu's entry search and find by type and site", async () => {
    const host = demoHost().handler;
    const search = await ask(host, "GET", `/entries/search?q=weekend&type=article&site=${journalSite}`);
    const hits = search["items"] as Body[];
    expect(hits.map((h) => (h["entry"] as Body)["title"])).toEqual(["A weekend in Bergen"]);
    expect((hits[0]!.entry as Body)["url"]).toBe("/journal/a-weekend-in-bergen");
    expect((await ask(host, "GET", `/entries/search?q=Snow&type=image&site=${journalSite}`))["items"]).toHaveLength(1);
    expect((await ask(host, "GET", `/entries/search?q=Snow&type=article&site=${journalSite}`))["items"]).toEqual([]);
    const find = await ask(host, "GET", `/entries?type=article&site=${journalSite}&sort=-updatedAt&limit=20`);
    expect((find["items"] as Body[]).map((e) => e["title"])).toEqual(["A weekend in Bergen"]);
  });

  it("opens every changeset it lists, each with its own review", async () => {
    const host = libraryWorld();
    for (const id of Object.keys(changesetRecords)) {
      const view = await ask(host, "GET", `/changesets/${id}`);
      expect(view["id"]).toBe(id);
      expect(view["review"]).toBeTruthy();
      await ask(host, "GET", `/changesets/${id}/diff`);
    }
  });

  it("keeps an approval in the visitor's words, then publishes", async () => {
    const host = libraryWorld();
    const id = changesets.newsletter;
    await ask(host, "POST", `/changesets/${id}/approve?dryRun=true`);
    expect((await ask(host, "GET", `/changesets/${id}`))["state"]).toBe("in_review");
    await ask(host, "POST", `/changesets/${id}/approve`, { comment: "Good to go." });
    const approved = await ask(host, "GET", `/changesets/${id}`);
    expect(approved["state"]).toBe("approved");
    expect(((approved["review"] as Body)["approvals"] as Body[]).map((a) => a["comment"])).toEqual(["Good to go."]);
    expect((await ask(host, "GET", "/changesets?awaitingMyReview=true"))["items"]).toEqual([]);
    expect(((await ask(host, "POST", `/changesets/${id}/publish`))["changeset"] as Body)["state"]).toBe("published");
    expect((await ask(libraryWorld(), "GET", `/changesets/${id}`))["state"]).toBe("in_review");
  });

  it.each([
    ["the image", assetIds.blossom, null, "alt"],
    ["Garden talk", ids.gardenTalk, "en", "summary"],
  ])("saves and publishes %s", async (_, id, locale, field) => {
    const host = libraryWorld();
    const at = `/entries/${id}${locale === null ? "" : `?locale=${locale}`}`;
    const saved = await ask(host, "PATCH", `/entries/${id}`, { locale, set: { [field]: "In the demonstration" } });
    expect((saved["draft"] as Body)["changedFields"]).toEqual([field]);
    const draft = await ask(host, "GET", at);
    expect((draft["fields"] as Body)[field]).toBe("In the demonstration");
    expect((draft["sys"] as Body)["status"]).toBe("changed");
    await ask(host, "POST", `/entries/${id}/publish`, { locale });
    expect(((await ask(host, "GET", at))["sys"] as Body)["status"]).toBe("published");
  });

  it.each([
    ["the journal", () => demoHost().handler],
    ["the library", libraryWorld],
  ])("publishes several of %s's edits together, sends one for approval and schedules one", async (_, world) => {
    const host = world();
    expect((await ask(host, "GET", "/access"))["operations"]).toEqual(expect.arrayContaining(["changesets.create", "changesets.addEntry", "changesets.requestReview", "changesets.schedule", "changesets.publish", "changesets.abandon"]));
    const edits = async () => (await ask(host, "GET", "/entries?status=changed&sort=-updatedAt&limit=20"))["items"] as Body[];
    const before = await edits();
    expect(before.length).toBeGreaterThan(1);
    const [first, second] = before.map((e) => String(e["id"]));
    const make = async (entries: string[]) => {
      const { body } = await send(host, "POST", "/changesets", { title: "Together" });
      const id = String(body["id"]);
      for (const entry of entries) {
        expect(((await ask(host, "POST", `/entries/${entry}/publish?dryRun=true`, {}))["changes"] as Json[]).length).toBeGreaterThan(0);
        await ask(host, "POST", `/changesets/${id}/entries?dryRun=true`, { entry, move: true });
        await ask(host, "POST", `/changesets/${id}/entries`, { entry, move: true });
      }
      expect(((await ask(host, "GET", `/changesets/${id}`))["entries"] as Body[]).map((e) => e["id"]).sort()).toEqual([...entries].sort());
      // Who could approve it, before it is asked and in the changeset.
      const who = (await ask(host, "POST", "/entries/approvers", { entries }))["approvers"];
      expect(who).toMatchObject({ names: expect.arrayContaining(["Nora Berg"]) });
      expect(((await ask(host, "GET", `/changesets/${id}`))["review"] as Body)["approvers"]).toEqual(who);
      return id;
    };
    const asked = await make([first!]);
    expect((await edits()).map((e) => e["id"])).not.toContain(first);
    expect((await ask(host, "POST", `/changesets/${asked}/request-review`, {}))["state"]).toBe("in_review");
    const both = await make([second!]);
    await ask(host, "POST", `/changesets/${both}/schedule?dryRun=true`, { publishAt: "2027-03-01T08:00:00Z" });
    expect(((await ask(host, "POST", `/changesets/${both}/schedule`, { publishAt: "2027-03-01T08:00:00Z" }))["changeset"] as Body)["state"]).toBe("scheduled");
    await ask(host, "POST", `/changesets/${both}/unschedule`, {});
    expect(((await ask(host, "POST", `/changesets/${both}/publish`, {}))["changeset"] as Body)["state"]).toBe("published");
    expect(((await ask(host, "GET", `/entries/${second}`))["sys"] as Body)["status"]).toBe("published");
    expect((await ask(host, "POST", `/entries/${second}/publish?dryRun=true`, {}))["warnings"]).toMatchObject([{ code: "nothingToPublish" }]);
  });

  it("takes an entry out of the library's scheduled changeset, and schedules the rest for the same time", async () => {
    const host = libraryWorld();
    const at = `/changesets/${changesets.summer}`;
    const before = await ask(host, "GET", at);
    const [first, ...rest] = (before["entries"] as Body[]).map((e) => e["id"]);
    const off = await ask(host, "POST", `${at}/unschedule`, { version: before["version"] ?? null });
    expect(off).toMatchObject({ state: "open", publishAt: null, version: Number(before["version"]) + 1 });
    await ask(host, "POST", `${at}/entries/${String(first)}/remove?dryRun=true`, {});
    await ask(host, "POST", `${at}/entries/${String(first)}/remove`, {});
    const out = await ask(host, "GET", at);
    expect((out["entries"] as Body[]).map((e) => e["id"])).toEqual(rest);
    expect(((await ask(host, "GET", `${at}/diff`))["entries"] as Body[]).map((e) => e["entry"])).not.toContain(first);
    await ask(host, "POST", `${at}/schedule`, { publishAt: before["publishAt"] ?? null, contentHash: out["contentHash"] ?? null });
    expect(await ask(host, "GET", at)).toMatchObject({ state: "scheduled", publishAt: before["publishAt"], entries: rest.map((id) => ({ id })) });
  });

  it("takes one of the journal's entries out of a scheduled changeset", async () => {
    const host = demoHost().handler;
    const edits = (await ask(host, "GET", "/entries?status=changed&sort=-updatedAt&limit=20"))["items"] as Body[];
    const id = String((await send(host, "POST", "/changesets", { title: "Together" })).body["id"]);
    const [first, second] = edits.map((e) => String(e["id"]));
    for (const entry of [first, second]) await ask(host, "POST", `/changesets/${id}/entries`, { entry: entry!, move: true });
    await ask(host, "POST", `/changesets/${id}/schedule`, { publishAt: "2027-03-01T08:00:00Z" });
    expect((await ask(host, "POST", `/changesets/${id}/unschedule`, {}))["state"]).toBe("open");
    expect(((await ask(host, "POST", `/changesets/${id}/entries/${first}/remove?dryRun=true`, {}))["entries"] as Body[]).length).toBe(1);
    expect(((await ask(host, "POST", `/changesets/${id}/entries/${first}/remove`, {}))["entries"] as Body[]).map((e) => e["id"])).toEqual([second]);
    expect(((await ask(host, "POST", `/changesets/${id}/schedule`, { publishAt: "2027-03-01T08:00:00Z" }))["changeset"] as Body)["entries"]).toHaveLength(1);
  });

  it("names the section a grant is limited to", async () => {
    expect(((await ask(libraryWorld(), "GET", `/entries/${ids.news}`))["sys"] as Body)["title"]).toBe("News");
  });

  it("answers the Statistics section, and works its findings, in both worlds", async () => {
    expect(sceneOf("?scene=statistics")?.path).toBe("/statistics");
    expect(sceneOf("?scene=statistics-pages")?.path).toBe("/statistics/pages");
    const findings = async (host: Handler, site: string) => ((await ask(host, "GET", `/statistics/findings?site=${site}`))["items"] as Body[]).map((f) => f["id"]);
    expect((await findings(demoHost().handler, journalSite)).length).toBeGreaterThan(0);

    const host = libraryWorld();
    expect((await ask(host, "GET", "/access"))["operations"]).toEqual(expect.arrayContaining(["statistics.findings", "statistics.dismiss"]));
    const before = await findings(host, "main");
    const [first] = before;
    await ask(host, "POST", "/statistics/findings/dismiss", { site: "main", finding: first! });
    expect(await findings(host, "main")).toEqual(before.slice(1));
    await ask(host, "POST", "/statistics/findings/dismiss", { site: "main", finding: first!, undo: true });
    expect(await findings(host, "main")).toEqual(before);
    for (const path of ["site", "pages", "searches", "missing", "referrers", "bots"]) await ask(host, "GET", `/statistics/${path}?site=main&days=28`);
    expect((await ask(host, "GET", `/statistics/entries/${ids.hours}?site=main&days=28`))["views"]).toBeGreaterThan(0);

    // An address that leads nowhere is answered with a redirect, which the model has.
    const types = (((await ask(host, "GET", "/schema"))["manifest"] as Body)["types"] as Body[]).map((type) => type["key"]);
    expect(types).toContain("redirect");
    const made = await send(host, "POST", "/entries", { type: "redirect", site: "main", target: "shared", fields: { from: "/hours", to: { kind: "internal", ref: { id: ids.hours, type: "landingPage" }, anchor: null, query: null }, fromLocale: "en" } });
    expect(made.status).toBeLessThan(300);
    const entry = await ask(host, "GET", `/entries/${(made.body["entry"] as Body)["id"] as string}`);
    expect((entry["fields"] as Body)["from"]).toBe("/hours");
  });

  it("answers every section, in the journal world too", async () => {
    const host = demoHost().handler;
    const access = await ask(host, "GET", "/access");
    expect(access["preferences"]).toEqual({ language: null });
    expect(access["permissions"]).toEqual(expect.arrayContaining(["users.manage", "roles.manage", "webhooks.manage", "jobs.run", "handlers.manage", "audit.read"]));
    expect((await ask(host, "GET", "/users"))["items"]).toHaveLength(4);
    expect((await ask(host, "GET", "/roles"))["items"]).toHaveLength(4);
    expect(((await ask(host, "GET", "/passkeys"))["items"] as Body[]).length).toBe(2);
    expect(((await ask(host, "GET", "/connections"))["items"] as Body[]).length).toBe(2);
    expect(((await ask(host, "GET", "/entries?type=image"))["items"] as Body[]).length).toBe(3);
    expect(((await ask(host, "GET", "/webhooks"))["items"] as Body[]).length).toBe(5);
    expect(((await ask(host, "GET", "/jobs"))["items"] as Body[]).length).toBe(3);
    expect(((await ask(host, "GET", "/handlers"))["items"] as Body[]).length).toBe(3);
    expect(((await ask(host, "GET", "/events"))["items"] as Body[]).length).toBeGreaterThan(0);
  });

  it("keeps the journal world's people, settings and assets in memory", async () => {
    const host = demoHost().handler;
    expect((await send(host, "POST", "/users", { email: "solveig@example.com", name: "Solveig Strand", roles: ["author"] })).status).toBe(201);
    expect(((await ask(host, "GET", "/users"))["items"] as Body[]).some((u) => u["email"] === "solveig@example.com")).toBe(true);
    await ask(host, "PUT", "/users/me/preferences", { language: "nb" });
    expect((await ask(host, "GET", "/access"))["preferences"]).toEqual({ language: "nb" });
    const passkeys = (await ask(host, "GET", "/passkeys"))["items"] as Body[];
    const removed = await ask(host, "POST", `/passkeys/${String(passkeys[0]?.["id"])}/delete`, {});
    expect((removed["items"] as Body[]).length).toBe(1);
    const images = (await ask(host, "GET", "/entries?type=image"))["items"] as Body[];
    const asset = await ask(host, "GET", `/entries/${String(images[0]?.["id"])}`);
    const alt = (asset["fields"] as Body)["alt"] as string;
    const saved = await ask(host, "PATCH", `/entries/${asset["id"] as string}`, { set: { alt: `${alt} (edited)` } });
    expect((((saved["entry"] as Body)["fields"] as Body)["alt"] as string).endsWith("(edited)")).toBe(true);
  });

  it("answers Settings, entries, uploads, a new changeset and a move in the library world", async () => {
    const host = libraryWorld();
    expect(((await ask(host, "GET", "/passkeys"))["items"] as Body[]).length).toBe(2);
    expect(((await ask(host, "GET", "/connections"))["items"] as Body[]).length).toBe(3);
    const about = await ask(host, "GET", `/entries/${ids.about}`);
    expect((about["sys"] as Body)["title"]).toBe("About us");
    const saved = await ask(host, "PATCH", `/entries/${ids.about}`, { locale: "en", set: { title: "About the library" } });
    expect(((saved["entry"] as Body)["fields"] as Body)["title"]).toBe("About the library");
    const kept = await ask(host, "GET", `/entries/${ids.about}?locale=en`);
    expect((kept["fields"] as Body)["title"]).toBe("About the library");

    const created = (await send(host, "POST", "/changesets", { title: "Winter series" })).body;
    expect(created["state"]).toBe("open");
    expect((await ask(host, "GET", `/changesets/${created["id"] as string}`))["title"]).toBe("Winter series");

    const moved = await ask(host, "POST", `/entries/${ids.contact}/move`, { parent: ids.gardenTalk });
    expect((moved["entry"] as Body)["id"]).toBe(ids.contact);
    const children = await ask(host, "GET", `/sites/main/tree?root=${ids.gardenTalk}`);
    expect((children["items"] as Body[]).map((i) => i["id"])).toContain(ids.contact);
    // The page by itself, which the panel's tree asks for to find where the page on the stage is.
    const itself = await ask(host, "GET", `/sites/main/tree?root=${ids.contact}&depth=0&limit=1`);
    expect((itself["items"] as Body[]).map((i) => [i["id"], i["parent"]])).toEqual([[ids.contact, ids.gardenTalk]]);

    const upload = await host({ method: "POST", path: `${BASE}/uploads`, body: null, authorization: null, idempotencyKey: null, file: "harbour.png", confirmToken: null });
    expect(upload?.status).toBe(201);
    const blob = (upload!.body as Body)["blob"] as Body;
    const made = await host({
      method: "POST",
      path: `${BASE}/entries`,
      body: { type: "image", target: "shared", fields: { blob: { sha256: blob["sha256"] as string, name: "harbour.png" } } },
      authorization: null,
      idempotencyKey: null,
      file: null,
      confirmToken: null,
    });
    expect(made?.status).toBe(201);
    const assets = await ask(host, "GET", "/entries?type=image&type=document");
    expect((assets["items"] as Body[]).some((a) => (a["asset"] as Body | undefined)?.["name"] === "harbour.png")).toBe(true);
  });

  it("lists the library's video and audio assets and opens them", async () => {
    const host = libraryWorld();
    const listed = await ask(host, "GET", "/entries?type=image&type=video&type=audio&type=document");
    const items = listed["items"] as Body[];
    expect(items.map((item) => item["type"])).toEqual(expect.arrayContaining(["video", "audio"]));
    const video = await ask(host, "GET", `/entries/${assetIds.video}`);
    expect(video["fields"]).toMatchObject({ title: "Reading room tour", blob: { mediaType: "video/webm", name: "reading-room-tour.webm" } });
    const audio = await ask(host, "GET", `/entries/${assetIds.audio}`);
    expect(audio["fields"]).toMatchObject({ title: "Interview at the kitchen table", blob: { mediaType: "audio/wav", name: "interview.wav" } });
  });

  it("serves WebM/WAV fixture bytes for any video or audio upload in the library world", async () => {
    const handler = libraryWorld();
    const host = fakeHost(handler);
    for (const [name, dataType, mediaType] of [
      ["clip.mp4", "data:video/webm;base64,", "video/webm"],
      ["notes.mp3", "data:audio/wav;base64,", "audio/wav"],
    ] as const) {
      const uploaded = await handler({ method: "POST", path: `${BASE}/uploads`, body: null, authorization: null, idempotencyKey: null, file: name, confirmToken: null });
      expect(uploaded?.status).toBe(201);
      const sha = ((uploaded!.body as Body)["blob"] as Body)["sha256"] as string;
      const linked = (await (await host.fetch(`${BASE}/uploads/${sha}/link`)).json()) as { url: string };
      expect(linked.url.startsWith(dataType)).toBe(true);
      const content = await host.fetch(`${BASE}/uploads/${sha}/content`, { headers: { Range: "bytes=0-3" } });
      expect(content.status).toBe(206);
      expect(content.headers.get("content-type")).toBe(mediaType);
      expect(content.headers.get("content-range")).toMatch(new RegExp(`^bytes 0-3/\\d+$`));
    }
  });

  it("publishes several edits together, as the publish dialog asks", async () => {
    const host = publishingTogether(libraryWorld());
    await ask(host, "PATCH", `/entries/${ids.about}`, { locale: "en", set: { title: "About the library" } });
    const input = { with: [ids.contact] };
    const dry = await ask(host, "POST", `/entries/${ids.about}/publish?dryRun=true`, input);
    expect(dry["published"]).not.toBeNull();
    expect((dry["with"] as Body[]).map((w) => w["entry"])).toEqual([ids.contact]);
    const done = await ask(host, "POST", `/entries/${ids.about}/publish`, input);
    expect(done["dryRun"]).toBe(false);
    expect(done["published"]).not.toBeNull();
    expect((await ask(host, "GET", `/entries/${ids.about}?locale=en`))["sys"]).toMatchObject({ status: "published" });
  });

  it("answers the Forms scene, and works its inbox offline", async () => {
    expect(sceneOf("?scene=forms")).toEqual({ world: "library", path: "/forms" });
    const host = libraryWorld();
    expect((await ask(host, "GET", "/access"))["operations"]).toEqual(expect.arrayContaining(["forms.list", "forms.listSubmissions", "forms.setHandled", "forms.setRecipients"]));
    const list = await ask(host, "GET", "/forms");
    const form = (list["items"] as Body[]).find((item) => item["title"] === "Contact us")!;
    const formId = String(form["id"]);
    const inbox = await ask(host, "GET", `/forms/${formId}/submissions?spam=false&handled=false`);
    const first = (inbox["items"] as Body[])[0]!;
    const submissionId = String(first["id"]);
    const read = await ask(host, "GET", `/forms/${formId}/submissions/${submissionId}`);
    expect((read["answers"] as Body[]).map((a) => a["label"])).toContain("Message");
    await ask(host, "POST", `/forms/${formId}/submissions/handled`, { submissions: [submissionId], handled: true });
    expect(((await ask(host, "GET", `/forms/${formId}/submissions?handled=true`))["items"] as Body[]).map((row) => row["id"])).toContain(submissionId);
    const spam = ((await ask(host, "GET", `/forms/${formId}/submissions?spam=true`))["items"] as Body[])[0]!;
    await ask(host, "POST", `/forms/${formId}/submissions/spam`, { submissions: [spam["id"] as string], spam: false });
    expect((await ask(host, "GET", `/forms/${formId}/submissions?spam=true`))["items"]).toEqual([]);
    await ask(host, "PUT", `/forms/${formId}/recipients`, { recipients: ["inbox@example.com"] });
    expect((await ask(host, "GET", `/forms/${formId}/recipients`))["recipients"]).toEqual(["inbox@example.com"]);
    await ask(host, "POST", `/forms/${formId}/submissions/delete?dryRun=true`, { submissions: [submissionId] });
    const dry = await host({ method: "POST", path: `${BASE}/forms/${formId}/submissions/delete?dryRun=true`, body: { submissions: [submissionId] }, authorization: null, idempotencyKey: null, file: null, confirmToken: null });
    expect(dry?.status).toBe(200);
    const token = "headers" in dry! ? dry.headers?.["aronia-confirm-token"] : null;
    const real = await host({ method: "POST", path: `${BASE}/forms/${formId}/submissions/delete`, body: { submissions: [submissionId] }, authorization: null, idempotencyKey: null, file: null, confirmToken: token ?? null });
    expect(real?.status).toBe(200);
    const entry = await ask(host, "GET", `/entries/${formId}?locale=en`);
    expect((entry["fields"] as Body)["title"]).toBe("Contact us");
  });

  it("has scenes for a failed email and an inbox without an email sender", async () => {
    expect(sceneOf("?scene=forms-email-failed")).toMatchObject({ world: "library", path: `/forms/${formIds.contact}` });
    expect(sceneOf("?scene=forms-no-sender")).toMatchObject({ world: "library", path: `/forms/${formIds.contact}/recipients` });
    const failed = libraryWorld({ forms: { emailFailure: "sendFailed", failedRecipients: 2 } });
    const inbox = await ask(failed, "GET", `/forms/${formIds.contact}/submissions?spam=false&handled=false`);
    const first = (inbox["items"] as Body[])[0]!;
    expect(first["emailFailure"]).toEqual({ reason: "sendFailed", recipients: 2 });
    const read = await ask(failed, "GET", `/forms/${formIds.contact}/submissions/${String(first["id"])}`);
    expect(read["emailFailure"]).toEqual({ reason: "sendFailed", recipients: 2 });
    const noSender = libraryWorld({ forms: { emailSender: false } });
    expect((await ask(noSender, "GET", "/forms"))["emailSender"]).toBe(false);
  });

  it("shows the seeded media as the starter blog's real photos", async () => {
    const items = (await ask(libraryWorld(), "GET", "/entries?type=image"))["items"] as Body[];
    expect(items.find((i) => i["id"] === assetIds.blossom)).toMatchObject({ title: "Snow on a mountain ridge under moving clouds", asset: { name: "lake.jpg" } });
    expect(items.find((i) => i["id"] === assetIds.readingRoom)).toMatchObject({ title: "Flour-dusted loaves in a basket", asset: { name: "loaf.jpg" } });
    // uploads.file answers with the photo, not the drawn test thumbnail.
    const response = await photoOf(libraryWorld(), "a1");
    expect(response.status).toBe(200);
    expect(response.headers.get("content-type")).toBe("image/jpeg");
    const bytes = new Uint8Array(await response.arrayBuffer());
    expect([bytes[0], bytes[1]]).toEqual([0xff, 0xd8]);
  });

  it("has every photo as a file beside the page", () => {
    for (const address of Object.values(photos)) expect(existsSync(`${import.meta.dirname}/../demo/public/${address}`), address).toBe(true);
  });

  it("serves the journal's images as the same photos", async () => {
    const host = demoHost().handler;
    const images = (await ask(host, "GET", "/entries?type=image"))["items"] as Body[];
    expect(images.find((i) => i["id"] === "0195f3b0-0000-7000-8000-00000000a1a1")).toMatchObject({
      title: "Snow on a mountain ridge under moving clouds",
      asset: { name: "lake.jpg", width: 1400, height: 934 },
    });
    const response = await photoOf(host, "b1");
    expect(response.status).toBe(200);
    expect(response.headers.get("content-type")).toBe("image/jpeg");
    const bytes = new Uint8Array(await response.arrayBuffer());
    expect([bytes[0], bytes[1]]).toEqual([0xff, 0xd8]);
  });
});

describe("the demonstration's unsupported features", () => {
  it("says a feature isn't available in the demo, not Not found", async () => {
    const host = offlineDemo(libraryWorld());
    const answer = await host({
      method: "POST",
      path: `${BASE}/sites/main/export`,
      body: {},
      authorization: null,
      idempotencyKey: null,
      file: null,
      confirmToken: null,
    });
    expect(answer?.status).toBe(501);
    expect(answer?.body).toEqual(DEMO_OFFLINE);
    expect((answer?.body as Body)["detail"]).toContain("running offline for demonstration purposes");
  });

  it("explains the demonstration's own Not found answers more clearly", async () => {
    const host = offlineDemo(demoHost().handler);
    const answer = await host({
      method: "GET",
      path: "/api/query/v1/sites/journal/resolve?path=/",
      body: null,
      authorization: null,
      idempotencyKey: null,
      file: null,
      confirmToken: null,
    });
    expect(answer?.status).toBe(501);
    expect(answer?.body).toEqual(DEMO_OFFLINE);
  });

  it("keeps the shared fake host's Not found for tests and stories", async () => {
    const host = fakeHost(() => undefined);
    const response = await host.fetch(`${BASE}/not-a-real-operation`, { headers: { accept: "application/json" } });
    expect(response.status).toBe(404);
    expect(await response.json()).toMatchObject({ code: "not_found", title: "Not found", reason: "operation" });
  });
});

describe("the assistant world", () => {
  it("has the assistant on, grants its use, and answers a turn with a request", async () => {
    const host = assistantWorld();
    const state = await ask(host, "GET", "/assistant");
    expect(state["on"]).toBe(true);
    expect(state["models"]).toEqual(["default"]);
    const access = await ask(host, "GET", "/access");
    expect((access["permissions"] as string[]).includes("assistant.use")).toBe(true);
    const turn = await host({ method: "POST", path: `${BASE}/assistant/turns`, body: { model: "default", message: "Make the intro of the spring hours story shorter", messages: [] }, authorization: null, idempotencyKey: null, file: null, confirmToken: null });
    expect(turn?.status).toBe(200);
    expect(turn && "events" in turn && turn.events.length).toBeGreaterThan(0);
    const view = await ask(host, "GET", `/changesets/${assistantChangeset}`);
    expect(view["id"]).toBe(assistantChangeset);
  });
});
