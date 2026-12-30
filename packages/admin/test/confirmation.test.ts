import { AroniaError } from "@aronia-cms/client";
import { createAuthoringClient, type AuthoringCallOptions } from "@aronia-cms/client/authoring";
import { describe, expect, it } from "vitest";
import { captureDryRun, confirmed, dryRun, dryRunOutdated } from "../src/confirmation.js";

function problem(reason: string): AroniaError {
  return new AroniaError({
    title: "The call was refused",
    status: 409,
    code: "conflict",
    reason,
    detail: null,
    hint: null,
    fix: null,
    errors: [],
  });
}

describe("confirmation flow", () => {
  it("captures a dry run's confirm token and the typed call sends it only when one was issued", async () => {
    const calls: { url: string; method: string | undefined; body: string | undefined }[] = [];
    const api = createAuthoringClient({
      token: () => null,
      fetch: async (input, init) => {
        calls.push({ url: String(input), method: init?.method, body: typeof init?.body === "string" ? init.body : undefined });
        return new Response(JSON.stringify({ entry: "e1" }), {
          status: 200,
          headers: { "content-type": "application/json", "aronia-confirm-token": "ct_1" },
        });
      },
    });

    const dry = await dryRun(api, "entries.delete", { entry: "e1" });
    expect(dry.result).toEqual({ entry: "e1" });
    expect(dry.token).toBe("ct_1");
    expect(calls[0]).toMatchObject({ method: "POST", url: "/api/authoring/v1/entries/e1/delete?dryRun=true", body: "{}" });

    await api.call("entries.delete", { entry: "e1" }, confirmed(dry.token));
    expect(calls[1]?.url).toBe("/api/authoring/v1/entries/e1/delete");
    expect(calls[1]?.method).toBe("POST");
  });

  it("captures a token from any call function without changing the caller's options", async () => {
    let seen: AuthoringCallOptions | undefined;
    const options: AuthoringCallOptions = { idempotencyKey: "key_1" };
    const dry = await captureDryRun(async (callOptions) => {
      seen = callOptions;
      callOptions.onConfirmToken?.("ct_2");
      return 42;
    }, options);

    expect(dry).toEqual({ result: 42, token: "ct_2" });
    expect(seen).toMatchObject({ dryRun: true, idempotencyKey: "key_1" });
    expect(options).toEqual({ idempotencyKey: "key_1" });
  });

  it("adds the confirm token beside the call's other options only when there is one", () => {
    expect(confirmed("ct_3")).toEqual({ confirmToken: "ct_3" });
    expect(confirmed("ct_3", { idempotencyKey: "key_2" })).toEqual({ idempotencyKey: "key_2", confirmToken: "ct_3" });
    expect(confirmed(null, { idempotencyKey: "key_2" })).toEqual({ idempotencyKey: "key_2" });
    expect(confirmed(undefined)).toEqual({});
  });

  it("treats stale, expired and changed-content refusals as an outdated dry run", () => {
    expect(dryRunOutdated(problem("badConfirmToken"))).toBe(true);
    expect(dryRunOutdated(problem("approvalStale"))).toBe(true);
    expect(dryRunOutdated(problem("contentChanged"))).toBe(true);
    expect(dryRunOutdated(problem("approvalRequired"))).toBe(false);
    expect(dryRunOutdated(problem("badInput"))).toBe(false);
    expect(dryRunOutdated(new Error("boom"))).toBe(false);
  });
});
