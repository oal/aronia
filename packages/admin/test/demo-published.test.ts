// The admin demonstration's host once its changeset is published (M24-B2): its page lists what it published from
// changesets.compare, and the compare route's sides read the versions it replaced and published.
import { describe, expect, it } from "vitest";
import { ids } from "../demo/content.js";
import { demoHost } from "../demo/host.js";
import type { Call, Json } from "../testing/fakeHost.js";

const BASE = "/api/authoring/v1";

const call = (method: string, path: string, body: Json | null = null): Call => ({ method, path: `${BASE}${path}`, body, authorization: null, idempotencyKey: null, file: null, confirmToken: null });

async function answer(host: ReturnType<typeof demoHost>, request: Call): Promise<{ status: number; body: Json }> {
  const got = await host.handler(request);
  if (!got || !("body" in got) || got.body === undefined) throw new Error(`no answer to ${request.path}`);
  return { status: got.status, body: got.body };
}

describe("the demonstration's published changeset", () => {
  it("compares the article at the versions the changeset replaced and published", async () => {
    const host = demoHost();
    const before = host.store.preview("published", "en");
    await answer(host, call("POST", `/changesets/${ids.springIssue}/publish`));
    const compared = (await answer(host, call("GET", `/changesets/${ids.springIssue}/compare`))).body as { entries: { entry: string; kind: string; parts: { locale: string; before: string | null; after: string | null }[] }[]; publishedBy: { name: string } };
    expect(compared.entries).toHaveLength(1);
    expect(compared.entries[0]!.entry).toBe(ids.article);
    expect(compared.entries[0]!.parts[0]).toMatchObject({ locale: "en" });
    expect(compared.publishedBy.name).toBe("Ingrid Berg");
    const token = (await answer(host, call("POST", "/preview-tokens", { site: "journal", versions: { changeset: ids.springIssue, side: "before" } }))).body as { secret: string };
    expect(token.secret).toBe(`demo-before:${ids.springIssue}`);
    expect(host.store.preview(`before:${ids.springIssue}`, "en")).toEqual(before);
    expect(host.store.preview(`after:${ids.springIssue}`, "en")).toEqual(host.store.preview("published", "en"));
    expect(host.store.preview(`after:${ids.springIssue}`, "en")).not.toEqual(before);
  });
});
