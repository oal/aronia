import { readdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { fromMarkdown, MarkdownTooLargeError, toHtml, toMarkdown, toPlainText, type MarkdownIssue, type RichText } from "../src/index.js";

// The shared fixtures in tests/fixtures/richtext, also run by the C# validator's tests
// (tests/Aronia.Core.Tests/RichTextFixtureTests.cs). Every valid document there is one the server accepts; here the
// renderers must produce exactly the expected HTML and text from it.
const root = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/richtext");

interface ValidFixture {
  description: string;
  doc: RichText;
  html: string;
  text: string;
  markdown: string;
}

/** tests/fixtures/richtext/markdown: `fromMarkdown(markdown)` is `doc` (the C# parser's tests read them too). */
interface MarkdownFixture {
  description: string;
  markdown: string;
  doc: RichText;
  unsupported: string[];
  /** Where each unsupported construct is (line, column, top-level block); checked when present. */
  issues?: MarkdownIssue[];
  /** `toMarkdown(doc)` (internal links as `aronia:` refs) gives `markdown` back. */
  roundTrip: boolean;
  /** A plan's keys and their ids: key links (`aronia:$key`) resolve with them, and are written back with them. */
  keys?: Record<string, string>;
}

const keysOf = (fixture: MarkdownFixture) =>
  fixture.keys === undefined ? {} : { keys: (key: string) => (Object.hasOwn(fixture.keys!, key) ? fixture.keys![key] : undefined) };
const keyOfOf = (fixture: MarkdownFixture) =>
  fixture.keys === undefined ? {} : { keyOf: (id: string) => Object.entries(fixture.keys!).find(([, v]) => v.toLowerCase() === id.toLowerCase())?.[0] };

const markdown = readdirSync(join(root, "markdown"))
  .filter((f) => f.endsWith(".json"))
  .sort()
  .map((f) => [f, JSON.parse(readFileSync(join(root, "markdown", f), "utf8")) as MarkdownFixture] as const);

const valid = readdirSync(join(root, "valid"))
  .filter((f) => f.endsWith(".json"))
  .sort()
  .map((f) => [f, JSON.parse(readFileSync(join(root, "valid", f), "utf8")) as ValidFixture] as const);

describe("shared rich-text fixtures", () => {
  it("exist", () => {
    expect(valid.length).toBeGreaterThanOrEqual(3);
  });

  it.each(valid)("%s renders the expected HTML, text and Markdown", (_, fixture) => {
    expect(toHtml(fixture.doc)).toBe(fixture.html);
    expect(toPlainText(fixture.doc)).toBe(fixture.text);
    expect(toMarkdown(fixture.doc)).toBe(fixture.markdown);
  });
});

describe("shared Markdown fixtures", () => {
  it("exist, and most read back as themselves", () => {
    expect(markdown.length).toBeGreaterThanOrEqual(8);
    expect(markdown.filter(([, f]) => f.roundTrip).length).toBeGreaterThanOrEqual(7);
  });

  it.each(markdown)("%s parses to the expected document", (_, fixture) => {
    const result = fromMarkdown(fixture.markdown, keysOf(fixture));
    expect(result.doc).toEqual(fixture.doc);
    expect(result.unsupported).toEqual(fixture.unsupported);
    if (fixture.issues) expect(result.issues).toEqual(fixture.issues);
  });

  it.each(markdown.filter(([, f]) => f.roundTrip))("%s round-trips Markdown → AST → Markdown", (_, fixture) => {
    expect(toMarkdown(fixture.doc, { internalLinks: "ref", ...keyOfOf(fixture) })).toBe(fixture.markdown);
  });

  it.each(markdown)("%s: what toMarkdown writes parses back to the same document", (_, fixture) => {
    const again = fromMarkdown(toMarkdown(fixture.doc, { internalLinks: "ref", ...keyOfOf(fixture) }), keysOf(fixture));
    expect(again.doc).toEqual(fixture.doc);
  });
});

/** tests/fixtures/richtext/markdown/adversarial/cases.json: inputs up to the `$markdown` limit, built from repeated parts. */
interface AdversarialCase {
  name: string;
  description: string;
  parts: [string, number][];
  blocks?: number;
  depth?: number;
  unsupported?: string[];
  error?: "tooLarge";
  maxNodes?: number;
  /** Key links resolve with these (a plan's apply). */
  keys?: Record<string, string>;
}

const adversarial = JSON.parse(readFileSync(join(root, "markdown", "adversarial", "cases.json"), "utf8")) as {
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

describe("adversarial Markdown", () => {
  it.each(adversarial.cases.map((c) => [c.name, c] as const))("[timing] %s parses in bounded time, like the server", (_, fixture) => {
    const build = (divisor: number) =>
      fixture.parts.map(([text, times]) => text.repeat(Math.max(1, Math.trunc(times / divisor)))).join("");
    const input = build(1);
    const quarter = build(4);
    let result: ReturnType<typeof fromMarkdown> | null = null;
    const time = (text: string): [number, ReturnType<typeof fromMarkdown> | null] => {
      const started = performance.now();
      let parsed: ReturnType<typeof fromMarkdown> | null;
      try {
        parsed = fromMarkdown(text, {
          maxNodes: fixture.maxNodes ?? adversarial.maxNodes,
          ...(fixture.keys === undefined ? {} : { keys: (key: string) => (Object.hasOwn(fixture.keys!, key) ? fixture.keys![key] : undefined) }),
        });
      } catch (e) {
        if (!(e instanceof MarkdownTooLargeError)) throw e;
        parsed = null;
      }
      return [performance.now() - started, parsed];
    };
    // The best of three runs at each size, interleaved, so a collection or a busy machine counts against both alike. Over a bound
    // it measures on, up to 15 runs: a quadratic parse stays over it however often it runs, and one that was interrupted doesn't.
    let best = Infinity;
    let bestQuarter = Infinity;
    const within = () => best < adversarial.maxMilliseconds && best / Math.max(bestQuarter, 5) <= adversarial.maxGrowth;
    for (let run = 0; run < 3 || (run < 15 && !within()); run++) {
      const [elapsed, parsed] = time(input);
      best = Math.min(best, elapsed);
      result = parsed;
      bestQuarter = Math.min(bestQuarter, time(quarter)[0]);
    }
    expect(best).toBeLessThan(adversarial.maxMilliseconds);
    // Linear in the input: a quadratic parse takes about 16 times as long at four times the size.
    expect(best / Math.max(bestQuarter, 5)).toBeLessThanOrEqual(adversarial.maxGrowth);
    if (fixture.error === "tooLarge") {
      expect(result).toBeNull();
      return;
    }
    expect(result).not.toBeNull();
    expect(result!.doc.content.length).toBe(fixture.blocks);
    expect(depth(result!.doc)).toBe(fixture.depth);
    expect(result!.unsupported).toEqual(fixture.unsupported);
  });
});

// Documents as the Query API returns them (links resolved, URLs the validator would refuse): the markup Aronia.Razor's
// RichTextView writes too (RichTextFixtureTests in tests/Aronia.Razor.Tests, which also renders every valid document).
const readCases = JSON.parse(readFileSync(join(root, "html", "read.json"), "utf8")) as {
  cases: { description: string; doc: RichText; links?: { locale: string; origins: Record<string, string> }; html: string }[];
};

describe("rich text as read", () => {
  it.each(readCases.cases)("$description", ({ doc, links, html }) => expect(toHtml(doc, links ? { links } : {})).toBe(html));
});
