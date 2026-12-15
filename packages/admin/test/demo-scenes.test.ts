// The demonstration's library world (demo/scenes.ts): the website's docs frame it live, so what a scene shows first works.
import { describe, expect, it } from "vitest";
import { libraryWorld, sceneOf } from "../demo/scenes.js";
import type { Handler, Json } from "../testing/fakeHost.js";
import { assetIds, changesetRecords, changesets, ids } from "../testing/fixtures.js";

type Body = { [key: string]: Json };
const BASE = "/api/authoring/v1";

async function ask(host: Handler, method: string, path: string, body: Json = null): Promise<Body> {
  const answer = await host({ method, path: `${BASE}${path}`, body, authorization: null, idempotencyKey: null, file: null, confirmToken: null });
  expect(answer?.status, `${method} ${path}`).toBe(200);
  return answer!.body as Body;
}

describe("the demonstration's scenes", () => {
  it("opens only the scenes it names", () => {
    expect(sceneOf("?scene=media")?.path).toBe("/assets");
    expect(sceneOf("?scene=toString")).toBeNull();
    expect(sceneOf("")).toBeNull();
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

  it("names the section a grant is limited to", async () => {
    expect(((await ask(libraryWorld(), "GET", `/entries/${ids.news}`))["sys"] as Body)["title"]).toBe("News");
  });
});
