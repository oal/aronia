import { describe, expect, it } from "vitest";
import { AroniaError } from "@aronia-cms/client";

// Astro's dev server reports a page's error through collectErrorMetadata (dist/core/errors/dev/utils.js), which takes an
// error with an array `errors` for an aggregate and reports its first item. An AroniaError must reach it as itself: with
// an empty array there the report read `.message` of undefined and the request never answered.
type Collect = (error: unknown, root?: URL) => { message: string } | undefined;

async function collectErrorMetadata(): Promise<Collect> {
  const url = new URL("./core/errors/dev/utils.js", import.meta.resolve("astro"));
  const module = (await import(url.href)) as { collectErrorMetadata: Collect };
  return module.collectErrorMetadata;
}

describe("an AroniaError in Astro's dev error path", () => {
  it("is reported as itself, with or without the problem's errors", async () => {
    const collect = await collectErrorMetadata();
    const base = { title: "URI too long", status: 414, code: "usage" as const, reason: null, detail: null, hint: null, fix: null };
    for (const errors of [[], [{ pointer: "/path", code: "tooLong", message: "The path is too long." }]]) {
      const error = new AroniaError({ ...base, errors });
      const reported = collect(error, new URL("file:///site/"));
      expect(reported).toBe(error);
      expect(reported?.message).toBe("URI too long");
    }
  });
});
