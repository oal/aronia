// The shared stega fixtures (tests/fixtures/stega), also run by the core's tests (StegaFixtureTests): this codec
// marks, reads and cleans what the engine's `Aronia.Content.Stega` does (docs/spec/07-frontend.md#stega).
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { hasStega, stegaClean, stegaDecode, stegaEncode, stegaEncodeBefore, stegaSplit } from "../src/index.js";

interface Fixtures {
  encode: { name: string; value: string; address: string; marked: string }[];
  encodeBefore: { name: string; value: string; address: string; marked: string }[];
  decode: { name: string; input: string; address: string | null; clean: string; split: { text: string; address: string | null }[] }[];
  nested: Fixtures["decode"];
}

const file = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/stega/cases.json");
const fixtures = JSON.parse(readFileSync(file, "utf8")) as Fixtures;

describe("stegaEncode, as the engine marks", () => {
  it.each(fixtures.encode.map((c) => [c.name, c] as const))("%s", (_, c) => {
    expect(stegaEncode(c.value, c.address)).toBe(c.marked);
  });
});

describe("stegaEncodeBefore, as the engine marks a rich-text block's first text", () => {
  it.each(fixtures.encodeBefore.map((c) => [c.name, c] as const))("%s", (_, c) => {
    expect(stegaEncodeBefore(c.value, c.address)).toBe(c.marked);
    if (c.value.length > 0 && !hasStega(c.value)) {
      expect(stegaDecode(c.marked)).toBe(c.address);
      expect(stegaClean(c.marked)).toBe(c.value);
    }
  });
});

describe("stegaDecode, stegaClean and stegaSplit", () => {
  it.each([...fixtures.decode, ...fixtures.nested].map((c) => [c.name, c] as const))("%s", (_, c) => {
    expect(stegaDecode(c.input)).toBe(c.address);
    expect(stegaClean(c.input)).toBe(c.clean);
    expect(stegaSplit(c.input).map(({ text, address }) => ({ text, address }))).toEqual(c.split);
  });

  it("round-trips every encoded case", () => {
    for (const c of fixtures.encode.filter((e) => e.value.length > 0 && !hasStega(e.value))) {
      expect(stegaDecode(c.marked)).toBe(c.address);
      expect(stegaClean(c.marked)).toBe(c.value);
    }
  });

  it("leaves nothing of a mark to read once cleaned, and takes time in step with the length", () => {
    for (const c of fixtures.nested) expect(hasStega(stegaClean(c.input))).toBe(false);
    const mark = stegaEncodeBefore("x", "a:b:c").slice(0, -1);
    const half = mark.length / 2;
    const started = performance.now();
    for (const input of [mark.slice(0, half).repeat(50_000) + mark.slice(half).repeat(50_000), "\u2064" + `${mark}\u200c`.repeat(50_000), "\u2064".repeat(1_000_000), "\u2064\u200c".repeat(500_000)]) {
      expect(hasStega(stegaClean(input))).toBe(false);
      stegaSplit(input);
    }
    expect(performance.now() - started).toBeLessThan(10_000);
  });

  it("gives each piece's offsets in the marked string", () => {
    const a = "e1:en:author";
    const b = "e1:en:date";
    const marked = `By ${stegaEncode("Kari", a)} on ${stegaEncode("3 May", b)}.`;
    const [first, second, rest] = stegaSplit(marked);
    expect(marked.slice(first!.start, first!.end).startsWith("By Kari")).toBe(true);
    expect(stegaClean(marked.slice(second!.start, second!.end))).toBe(" on 3 May");
    expect(rest).toEqual({ text: ".", address: null, start: second!.end, end: marked.length });
  });

  it("cleans deeply and passes other values through", () => {
    const marked = { title: stegaEncode("Home", "e1:en:title"), list: [stegaEncode("a", "e1:en:tags"), 3, null], nested: { ok: true } };
    expect(stegaClean(marked)).toEqual({ title: "Home", list: ["a", 3, null], nested: { ok: true } });
    const date = new Date(0);
    expect(stegaClean(date)).toBe(date);
    expect(stegaClean(undefined)).toBe(undefined);
  });
});
