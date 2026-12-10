// The client's copy of the stega clean rule (src/marks.ts) against the shared fixtures, which the engine's
// `Aronia.Content.Stega` and `@aronia-cms/preview`'s `stegaClean` also run (docs/spec/07-frontend.md#stega).
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { withoutMarks } from "../src/marks.js";

interface Fixtures {
  encode: { name: string; value: string; marked: string }[];
  encodeBefore: { name: string; value: string; marked: string }[];
  decode: { name: string; input: string; clean: string }[];
}

const file = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/stega/cases.json");
const fixtures = JSON.parse(readFileSync(file, "utf8")) as Fixtures;

describe("withoutMarks, as stegaClean cleans", () => {
  it.each(fixtures.decode.map((c) => [c.name, c] as const))("%s", (_, c) => {
    expect(withoutMarks(c.input)).toBe(c.clean);
  });

  it("gives every encoded value back", () => {
    for (const c of [...fixtures.encode, ...fixtures.encodeBefore].filter((e) => e.value.length > 0 && !e.value.includes("⁤"))) {
      expect(withoutMarks(c.marked)).toBe(c.value);
    }
  });
});
