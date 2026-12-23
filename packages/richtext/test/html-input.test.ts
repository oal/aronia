import { readdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { fromHtml, HtmlTooLargeError, HTML_MAX_ISSUES, HTML_MAX_LENGTH, type HtmlAllow, type HtmlIssue } from "../src/index.js";
import type { RichText } from "../src/index.js";

const root = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/richtext/html-input");

interface HtmlFixture {
  description: string;
  html: string;
  doc: RichText;
  unsupported: string[];
  issues?: HtmlIssue[];
  allow?: HtmlAllow;
}

const fixtures = readdirSync(root)
  .filter((f) => f.endsWith(".json"))
  .sort()
  .map((f) => [f, JSON.parse(readFileSync(join(root, f), "utf8")) as HtmlFixture] as const);

describe("shared HTML input fixtures", () => {
  it("exist", () => {
    expect(fixtures.length).toBeGreaterThanOrEqual(8);
  });

  it.each(fixtures)("%s parses to the expected document, unsupported kinds and issues", (_, fixture) => {
    const result = fromHtml(fixture.html, fixture.allow ? { allow: fixture.allow } : {});
    expect(result.doc).toEqual(fixture.doc);
    expect(result.unsupported).toEqual(fixture.unsupported);
    if (fixture.issues) expect(result.issues).toEqual(fixture.issues);
  });
});

interface AdversarialCase {
  name: string;
  description: string;
  parts: [string, number][];
  blocks?: number;
  depth?: number;
  unsupported?: string[];
  error?: "tooLarge";
  maxNodes?: number;
}

const adversarial = JSON.parse(readFileSync(join(root, "adversarial", "cases.json"), "utf8")) as {
  maxMilliseconds: number;
  maxGrowth: number;
  maxNodes: number;
  cases: AdversarialCase[];
};

const depth = (node: { content?: readonly unknown[] }): number => {
  let deepest = 1;
  const pending: [{ content?: readonly unknown[] }, number][] = [[node, 1]];
  while (pending.length > 0) {
    const [current, level] = pending.pop()!;
    deepest = Math.max(deepest, level);
    for (const child of current.content ?? []) pending.push([child as { content?: readonly unknown[] }, level + 1]);
  }
  return deepest;
};

describe("adversarial HTML input", () => {
  it.each(adversarial.cases.map((c) => [c.name, c] as const))("%s parses in bounded time, like the server", (_, fixture) => {
    const build = (divisor: number) =>
      fixture.parts.map(([text, times]) => text.repeat(Math.max(1, Math.trunc(times / divisor)))).join("");
    const input = build(1);
    const quarter = build(4);
    let result: ReturnType<typeof fromHtml> | null = null;
    const time = (text: string): [number, ReturnType<typeof fromHtml> | null] => {
      const started = performance.now();
      let parsed: ReturnType<typeof fromHtml> | null;
      try {
        parsed = fromHtml(text, { maxNodes: fixture.maxNodes ?? adversarial.maxNodes });
      } catch (e) {
        if (!(e instanceof HtmlTooLargeError)) throw e;
        parsed = null;
      }
      return [performance.now() - started, parsed];
    };
    let best = Infinity;
    let bestQuarter = Infinity;
    for (let run = 0; run < 3; run++) {
      const [elapsed, parsed] = time(input);
      best = Math.min(best, elapsed);
      result = parsed;
      bestQuarter = Math.min(bestQuarter, time(quarter)[0]);
    }
    expect(input.length).toBeLessThanOrEqual(HTML_MAX_LENGTH);
    expect(best).toBeLessThan(adversarial.maxMilliseconds);
    expect(best / Math.max(bestQuarter, 5)).toBeLessThanOrEqual(adversarial.maxGrowth);
    if (fixture.error === "tooLarge") {
      expect(result).toBeNull();
      return;
    }
    expect(result).not.toBeNull();
    expect(result!.doc.content.length).toBe(fixture.blocks);
    expect(depth(result!.doc)).toBe(fixture.depth);
    expect(result!.unsupported).toEqual(fixture.unsupported);
    expect(result!.issues.length).toBeLessThanOrEqual(HTML_MAX_ISSUES);
  });
});
