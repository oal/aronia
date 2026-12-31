/// <reference types="node" />
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { generate, paths } from "../scripts/authoring-gen.mjs";
import { AUTHORING_ROUTES, buildAuthoringRequest, createAuthoringClient, type AuthoringResult } from "../src/authoring.js";
import { isAroniaError } from "../src/errors.js";

describe("the generated Authoring API module", () => {
  it("is current with the committed OpenAPI document (run pnpm --filter @aronia-cms/client gen:authoring)", () => {
    const doc: object = JSON.parse(readFileSync(paths.openapi, "utf8"));
    expect(readFileSync(paths.output, "utf8")).toBe(generate(doc));
  });

  it("has a route for every operation, with no any or unknown", () => {
    expect(AUTHORING_ROUTES["changesets.approve"]).toEqual({ method: "POST", path: "changesets/{changeset}/approve", params: ["changeset"], status: 200, dryRun: true, file: false, stream: false });
    expect(readFileSync(paths.output, "utf8")).not.toMatch(/\b(any|unknown)\b(?![\w-])/);
  });
});

describe("buildAuthoringRequest", () => {
  it("puts path parameters in the path and the rest in the body of a POST", () => {
    expect(buildAuthoringRequest("changesets.approve", { changeset: "c1", contentHash: "sha256:ab", comment: "Fine" })).toEqual({
      method: "POST",
      path: "changesets/c1/approve",
      body: JSON.stringify({ contentHash: "sha256:ab", comment: "Fine" }),
    });
  });

  it("puts the rest in the query string of a GET, and marks dry runs", () => {
    expect(buildAuthoringRequest("connections.list", { all: true, limit: 20 })).toEqual({ method: "GET", path: "connections?all=true&limit=20", body: undefined });
    expect(buildAuthoringRequest("changesets.reject", { changeset: "c 1", comment: "No" }, { dryRun: true }).path).toBe("changesets/c%201/reject?dryRun=true");
  });
});

describe("createAuthoringClient", () => {
  it("hands a dry run's confirm token to the caller and sends it with the real call", async () => {
    const sent: (string | null)[] = [];
    const client = createAuthoringClient({
      token: () => "t",
      fetch: async (_url, init) => {
        sent.push(new Headers(init?.headers).get("aronia-confirm-token"));
        return new Response(JSON.stringify({ entry: "e1", target: { kind: "shared" }, parts: [] }), { status: 200, headers: { "aronia-confirm-token": "ct_1" } });
      },
    });
    let token: string | undefined;
    await client.call("drafts.discard", { entry: "e1" }, { dryRun: true, onConfirmToken: (t) => (token = t) });
    expect(token).toBe("ct_1");
    await client.call("drafts.discard", { entry: "e1" }, { confirmToken: token! });
    expect(sent).toEqual([null, "ct_1"]);
  });

  it("lets a call outlive its page where asked, unless the browser would refuse its size", async () => {
    const sent: (boolean | undefined)[] = [];
    const client = createAuthoringClient({
      token: () => "t",
      fetch: async (_url, init) => {
        sent.push(init?.keepalive);
        return new Response("{}", { status: 200 });
      },
    });
    for (const [text, keepalive] of [["Short", false], ["Short", true], ["å".repeat(40_000), true]] as const) await client.call("changesets.reject", { changeset: "c1", comment: text }, { keepalive });
    expect(sent).toEqual([undefined, true, undefined]);
  });

  it("sends the bearer token, refreshes once on 401, and throws the problem with its extensions", async () => {
    const seen: { url: string; auth: string | null }[] = [];
    let token = "old";
    const responses = [
      new Response(JSON.stringify({ code: "unauthenticated", title: "Expired", status: 401 }), { status: 401 }),
      new Response(JSON.stringify({ items: [], next: null }), { status: 200 }),
      new Response(JSON.stringify({ code: "refused", reason: "stepUpRequired", title: "Refused", status: 403, stepUp: "/auth/step-up?return=%2Fadmin" }), { status: 403 }),
    ];
    const client = createAuthoringClient({
      baseUrl: "https://cms.example.com/",
      token: () => token,
      onUnauthorized: async () => {
        token = "new";
        return true;
      },
      fetch: async (url, init) => {
        seen.push({ url: String(url), auth: new Headers(init?.headers).get("authorization") });
        return responses.shift()!;
      },
    });
    const list: AuthoringResult<"connections.list"> = await client.call("connections.list");
    expect(list.items).toEqual([]);
    expect(seen.map((s) => s.auth)).toEqual(["Bearer old", "Bearer new"]);
    expect(seen[0]!.url).toBe("https://cms.example.com/api/authoring/v1/connections");
    const failure = await client.call("changesets.approve", { changeset: "c1", contentHash: "sha256:ab" }).catch((e: unknown) => e);
    expect(isAroniaError(failure, "refused")).toBe(true);
    if (isAroniaError(failure)) {
      expect(failure.reason).toBe("stepUpRequired");
      expect(failure.extensions["stepUp"]).toBe("/auth/step-up?return=%2Fadmin");
    }
  });

  it("opens a live stream with the stream method, sending Accept and Last-Event-ID", async () => {
    const seen: { url: string; accept: string | null; lastEventId: string | null }[] = [];
    const client = createAuthoringClient({
      token: () => "t",
      fetch: async (url, init) => {
        const headers = new Headers(init?.headers);
        seen.push({ url: String(url), accept: headers.get("accept"), lastEventId: headers.get("last-event-id") });
        return new Response("event: ready\ndata: {}\n\n", { status: 200, headers: { "content-type": "text/event-stream" } });
      },
    });
    const response = await client.stream("live.stream", { since: "0.1" }, { lastEventId: "0.1" });
    expect(response.ok).toBe(true);
    expect(await response.text()).toContain("event: ready");
    expect(seen[0]).toEqual({ url: "/api/authoring/v1/live?since=0.1", accept: "text/event-stream", lastEventId: "0.1" });
    expect(AUTHORING_ROUTES["live.stream"].stream).toBe(true);
  });

  it("returns uploads.file's file as a Blob, and its problems as problems", async () => {
    const seen: { url: string; accept: string | null }[] = [];
    const responses = [
      new Response(new Uint8Array([0xff, 0xd8, 0xff]), { status: 200, headers: { "content-type": "image/jpeg" } }),
      new Response(JSON.stringify({ code: "refused", reason: "signatureRequired", title: "Refused", status: 403 }), { status: 403 }),
    ];
    const client = createAuthoringClient({
      token: () => "t",
      fetch: async (url, init) => {
        seen.push({ url: String(url), accept: new Headers(init?.headers).get("accept") });
        return responses.shift()!;
      },
    });
    const sha256 = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
    const file: Blob = await client.call("uploads.file", { sha256, w: 640, fmt: "webp" });
    expect(file.type).toBe("image/jpeg");
    expect([...new Uint8Array(await file.arrayBuffer())]).toEqual([0xff, 0xd8, 0xff]);
    expect(seen[0]).toEqual({ url: `/api/authoring/v1/uploads/${sha256}/file?w=640&fmt=webp`, accept: "*/*" });
    expect(AUTHORING_ROUTES["uploads.file"].file).toBe(true);
    expect(AUTHORING_ROUTES["uploads.get"].file).toBe(false);
    const failure = await client.call("uploads.file", { sha256, w: 333 }).catch((e: unknown) => e);
    expect(isAroniaError(failure, "refused")).toBe(true);
  });
});
