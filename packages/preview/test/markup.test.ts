// The shared markup fixtures (tests/fixtures/stega/markup.json), also run by Aronia.Razor's tests (FixtureTests): this
// walk leaves marks where Aronia.Razor's `Markup.WithMarksInTextOnly` does (docs/spec/07-frontend.md#stega).
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { stegaEncode, withMarksInTextOnly } from "../src/index.js";

interface Fixtures {
  address: string;
  cases: { name: string; html: string; clean: string; keep?: string[] }[];
}

const file = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/stega/markup.json");
const fixtures = JSON.parse(readFileSync(file, "utf8")) as Fixtures;
const mark = stegaEncode("x", fixtures.address).slice(1);
const marked = (html: string): string => html.replaceAll("{m}", mark);

describe("withMarksInTextOnly, as Aronia.Razor leaves marks", () => {
  it.each(fixtures.cases.map((c) => [c.name, c] as const))("%s", (_, c) => {
    expect(withMarksInTextOnly(marked(c.html), c.keep ? { keep: c.keep } : {})).toBe(marked(c.clean));
  });

  it("[timing] stays linear on a page of many scripts and tags", () => {
    const html = (`<script>a${mark}</script><p class="b${mark}">c${mark}</p>`).repeat(20_000);
    const started = performance.now();
    expect(withMarksInTextOnly(html)).toBe((`<script>a</script><p class="b">c${mark}</p>`).repeat(20_000));
    expect(performance.now() - started).toBeLessThan(2_000);
  });
});
