// The shared slug fixtures (tests/fixtures/slugs), also run by the core's tests (SlugFixtureTests): the admin's copy of
// the slug rule gives what the core's Routing.Slugify gives.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { slugify } from "../src/model/slug.js";

const file = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/slugs/cases.json");
const fixtures = JSON.parse(readFileSync(file, "utf8")) as { cases: { text: string; slug: string }[] };

describe("slugs from text, as the core makes them", () => {
  it.each(fixtures.cases.map((c) => [c.text, c.slug] as const))("%j is %j", (text, slug) => {
    expect(slugify(text)).toBe(slug);
  });
});
