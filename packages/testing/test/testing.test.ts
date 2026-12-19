import { describe, expect, it } from "vitest";
import type { Entry } from "@aronia-cms/client";
import { Cms, AroniaSession, definePlan, deterministicId, type Plan } from "../src/index.js";

type LandingPage = Entry<"landingPage", { slug: string; heading: string }>;
type Author = Entry<"author", { name: string }>;
interface Schema {
  types: { landingPage: LandingPage; author: Author };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}

describe("definePlan", () => {
  it("gives each key the id the host gives it: UUIDv5(namespace, key)", () => {
    // The values Python's uuid.uuid5 (and Aronia.Plans.DeterministicId) give.
    expect(deterministicId("9b1e5c2a-7d34-4f0e-8a61-2c5d9e7f3b10", "home")).toBe("71504453-297b-5aba-b596-6c788d903984");
    expect(deterministicId("3d7c1f0e-5b2a-4c8d-9e6f-a1b2c3d4e5f6", "about")).toBe("5d4d1f01-2ed0-5323-bf20-4df46f54f831");

    const seed = definePlan({
      namespace: "9b1e5c2a-7d34-4f0e-8a61-2c5d9e7f3b10",
      changeset: { title: "Seed" },
      publish: true,
      steps: [
        { create: "author", key: "kari", fields: { name: "Kari" } },
        { create: "landingPage", key: "home", site: "main", locale: "en", fields: { slug: "home", heading: "Home" } },
        { set: { $key: "home" }, fields: { heading: "Welcome" } },
      ],
    } as const satisfies Plan<Schema>);
    expect(seed.refs.home).toBe("71504453-297b-5aba-b596-6c788d903984");
    expect(Object.keys(seed.refs).sort()).toEqual(["home", "kari"]);
    // A step that names its id writes that entry, as plans.apply does: the key refers to it.
    const named = definePlan({
      namespace: "9b1e5c2a-7d34-4f0e-8a61-2c5d9e7f3b10",
      steps: [{ create: "author", key: "kari", id: "0195d3a0-0000-7000-8000-000000000001", fields: { name: "Kari" } }],
    } as const satisfies Plan<Schema>);
    expect(named.refs.kari).toBe("0195d3a0-0000-7000-8000-000000000001");
    // @ts-expect-error: a key the plan doesn't declare
    void seed.refs.nobody;
    // @ts-expect-error: a field the type doesn't have
    void ({ namespace: "x", steps: [{ create: "author", fields: { nmae: "Kari" } }] } as const satisfies Plan<Schema>);
  });
});

/** An Authoring API that records each call, makes ids, and asks for a confirmation on a delete without a token. */
function fakeHost() {
  const calls: string[] = [];
  let next = 0;
  const id = () => `00000000-0000-4000-8000-${String(++next).padStart(12, "0")}`;
  const entry = (entryId: string) => ({ entry: { id: entryId, type: "landingPage", locale: "en", sys: {}, fields: {} } });
  const fetch: typeof globalThis.fetch = async (input, init) => {
    const request = new Request(input, init);
    const url = new URL(request.url);
    const path = url.pathname.replace("/api/authoring/v1/", "");
    const body = request.method === "GET" ? {} : ((await request.json()) as Record<string, unknown>);
    const dry = url.searchParams.get("dryRun") === "true";
    calls.push(`${request.method} ${path}${dry ? " (dry run)" : ""}${body["changeset"] ? ` in ${String(body["changeset"])}` : ""}`);
    if (path === "changesets") return Response.json({ id: id(), title: body["title"] }, { status: 201 });
    if (path === "preview-tokens") return Response.json({ token: { id: id() }, secret: "arp_worker_token" }, { status: 201 });
    if (path === "entries") return Response.json(entry(id()), { status: 201 });
    if (/^entries\/[^/]+\/delete$/.test(path)) {
      if (dry) return Response.json(entry("x"), { headers: { "Aronia-Confirm-Token": "ct_1" } });
      if (request.headers.get("aronia-confirm-token") !== "ct_1") {
        return Response.json({ code: "needs_confirmation", reason: "referencesWillBreak", title: "Confirm", status: 428 }, { status: 428 });
      }
    }
    return Response.json({ id: "ok", entry: { id: "x" } });
  };
  return { calls, fetch };
}

describe("a worker, its sandbox and the cms fixture", () => {
  it("writes into the worker's changeset, publishes into the sandbox, and cleans up after the test and the worker", async () => {
    const host = fakeHost();
    const session = new AroniaSession({ baseUrl: "https://cms.example.com", token: "aru_test", site: "main", fetch: host.fetch });
    const worker = await session.openWorker("worker 0");
    expect(worker.previewToken).toBe("arp_worker_token");
    const cms = new Cms<Schema>(worker, { type: "landingPage", parent: "home-id", fields: (name) => ({ slug: name, heading: name }) });

    const draft = await cms.create("landingPage", { slug: "draft", heading: "Draft" }, { parent: "home-id" });
    expect(draft.in).toBe("changeset");
    await cms.update("home-id", { heading: "Changed" });
    // @ts-expect-error: a field no type has
    void (() => cms.update("home-id", { haeding: "Changed" }));
    // @ts-expect-error: a field the named type doesn't have
    void (() => cms.update("kari", { heading: "Changed" }, { type: "author" }));
    const kept = await cms.create("author", { name: "Kept" }, { keep: true });
    const live = await cms.create("landingPage", { slug: "live", heading: "Live" }, { published: true });
    expect(live.in).toBe("published");
    await cms.cleanup();
    await worker.close();

    const changeset = "00000000-0000-4000-8000-000000000001";
    expect(host.calls).toEqual([
      "POST changesets",
      "POST preview-tokens",
      `POST entries in ${changeset}`,
      `PATCH entries/home-id in ${changeset}`,
      `POST entries in ${changeset}`,
      // The sandbox's root, published, then the page under it.
      "POST entries",
      "POST entries/00000000-0000-4000-8000-000000000005/publish",
      "POST entries",
      "POST entries/00000000-0000-4000-8000-000000000006/publish",
      // The test's cleanup: the published page deleted (confirmed), the draft and the change out of the changeset; the kept one stays.
      "POST entries/00000000-0000-4000-8000-000000000006/delete",
      "POST entries/00000000-0000-4000-8000-000000000006/delete (dry run)",
      "POST entries/00000000-0000-4000-8000-000000000006/delete",
      `POST changesets/${changeset}/entries/00000000-0000-4000-8000-000000000003/remove`,
      `POST changesets/${changeset}/entries/home-id/remove`,
      // The worker's end: the sandbox root deleted, the changeset abandoned, the preview token revoked.
      "POST entries/00000000-0000-4000-8000-000000000005/delete",
      "POST entries/00000000-0000-4000-8000-000000000005/delete (dry run)",
      "POST entries/00000000-0000-4000-8000-000000000005/delete",
      `POST changesets/${changeset}/abandon`,
      "POST tokens/00000000-0000-4000-8000-000000000002/revoke",
    ]);
    expect(kept.id).toBe("00000000-0000-4000-8000-000000000004");
  });

  it("removes what earlier runs' crashed workers left: their open changesets and recorded sandbox subtrees, old enough and not this run's", async () => {
    const calls: string[] = [];
    const old = new Date(Date.now() - 3 * 60 * 60 * 1000).toISOString();
    const recent = new Date().toISOString();
    const mark = (root: string) => `Written by @aronia-cms/testing; abandoned when the worker ends. Sandbox root: ${root}.`;
    const crashedRoot = "0195aaaa-0000-4000-8000-000000000001";
    const busyRoot = "0195bbbb-0000-4000-8000-000000000002";
    const item = (id: string, title: string, createdAt: string) => ({ id, title, kind: "named", state: "open", createdAt });
    // 250 open changesets, so the list comes in two pages: the crashed worker's is on the second.
    const open = [
      ...Array.from({ length: 249 }, (_, i) => item(`cs-${i}`, i === 7 ? "Playwright: a look-alike (run abcdef)" : `Campaign ${i}`, old)),
      item("cs-crashed", "Playwright: worker 0 (run zzzzzz)", old),
      item("cs-busy", "Playwright: worker 1 (run yyyyyy)", recent),
    ];
    const descriptions: Record<string, string | null> = { "cs-crashed": mark(crashedRoot), "cs-busy": mark(busyRoot), "cs-7": "Our own notes" };
    const fetch: typeof globalThis.fetch = async (input, init) => {
      const request = new Request(input, init);
      const url = new URL(request.url);
      calls.push(`${request.method} ${url.pathname.replace(/^\/api\/(authoring|query)\/v1\//, "")}`);
      if (url.pathname.endsWith("/changesets") && request.method === "GET") {
        // The host's bounds: changesets.list takes a limit of 1 to 200, and pages with after.
        const limit = Number(url.searchParams.get("limit"));
        if (limit > 200) return Response.json({ code: "usage", reason: "badInput", title: "Bad input", status: 400 }, { status: 400 });
        const from = url.searchParams.get("after") === null ? 0 : Number(url.searchParams.get("after"));
        const items = open.slice(from, from + limit);
        return Response.json({ items, next: items.length === limit ? String(from + limit) : null });
      }
      const get = /\/changesets\/([^/]+)$/.exec(url.pathname);
      if (get && request.method === "GET") return Response.json({ id: get[1], title: "", description: descriptions[get[1]!] ?? null });
      if (url.pathname.endsWith("/sites/main/routes")) {
        const route = (id: string, path: string) => ({ id, path, locale: "en", type: "landingPage", lastModified: old, alternates: {} });
        return Response.json({
          items: [
            route("home", "/"),
            route(crashedRoot, "/sandbox-worker-0-zzzzzz"),
            route("sb-page", "/sandbox-worker-0-zzzzzz/a-page"),
            route(busyRoot, "/sandbox-worker-1-yyyyyy"),
            // Ordinary pages whose slugs look like a sandbox's: never touched.
            route("plain", "/sandbox-tips"),
            route("review", "/sandbox-design-review"),
            route("review-child", "/sandbox-design-review/notes"),
            route("sibling", "/sandbox-worker-0-zzzzzz-archive"),
          ],
          next: null,
        });
      }
      return Response.json({ id: "ok", entry: { id: "x" } });
    };
    const left = await new AroniaSession({ baseUrl: "https://cms.example.com", token: "aru_test", site: "main", fetch }).cleanupLeftovers();
    expect(left).toEqual({ changesets: ["cs-crashed"], sandboxEntries: ["sb-page", crashedRoot] });
    expect(calls.filter((c) => c.startsWith("POST"))).toEqual([`POST entries/sb-page/delete`, `POST entries/${crashedRoot}/delete`, "POST changesets/cs-crashed/abandon"]);
    expect(calls.filter((c) => c === "GET changesets")).toHaveLength(2);
  });

  it("never deletes the site root, even when a crashed worker recorded it as its sandbox", async () => {
    const posts: string[] = [];
    const old = new Date(Date.now() - 3 * 60 * 60 * 1000).toISOString();
    const fetch: typeof globalThis.fetch = async (input, init) => {
      const request = new Request(input, init);
      const url = new URL(request.url);
      if (request.method === "POST") posts.push(url.pathname.replace(/^\/api\/(authoring|query)\/v1\//, ""));
      if (url.pathname.endsWith("/changesets") && request.method === "GET") {
        return Response.json({ items: [{ id: "cs-crashed", title: "Playwright: worker 0 (run zzzzzz)", kind: "named", state: "open", createdAt: old }], next: null });
      }
      if (/\/changesets\/cs-crashed$/.test(url.pathname)) {
        return Response.json({ id: "cs-crashed", title: "", description: "Written by @aronia-cms/testing; abandoned when the worker ends. Sandbox root: 0195cccc-0000-4000-8000-000000000003." });
      }
      if (url.pathname.endsWith("/sites/main/routes")) {
        const route = (id: string, path: string) => ({ id, path, locale: "en", type: "landingPage", lastModified: old, alternates: {} });
        return Response.json({ items: [route("0195cccc-0000-4000-8000-000000000003", "/"), route("about", "/about")], next: null });
      }
      return Response.json({ id: "ok" });
    };
    const left = await new AroniaSession({ baseUrl: "https://cms.example.com", token: "aru_test", site: "main", fetch }).cleanupLeftovers();
    expect(left).toEqual({ changesets: ["cs-crashed"], sandboxEntries: [] });
    expect(posts).toEqual(["changesets/cs-crashed/abandon"]);
  });

  it("names what's missing when a test publishes without a sandbox option", async () => {
    const host = fakeHost();
    const worker = await new AroniaSession({ baseUrl: "https://cms.example.com", token: "aru_test", site: "main", fetch: host.fetch }).openWorker("worker 1");
    await expect(new Cms<Schema>(worker, undefined).create("landingPage", { slug: "x" }, { published: true })).rejects.toThrow(/sandbox option/);
  });

  it("binds the worker's query client to the tests' site, so a schema of several sites reads", async () => {
    const host = fakeHost();
    const worker = await new AroniaSession({ baseUrl: "https://cms.example.com", token: "aru_test", site: "docs", fetch: host.fetch }).openWorker("worker 2");
    expect(worker.query<Schema>().siteId).toBe("docs");
  });
});
