// The shared slug fixtures (tests/fixtures/slugs), also run by the core's tests (SlugFixtureTests): the admin's copy of
// the slug rule gives what the core's Routing.Slugify gives.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { isValidSlug, slugify } from "../src/model/slug.js";

const file = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/slugs/cases.json");
const fixtures = JSON.parse(readFileSync(file, "utf8")) as { cases: { text: string; slug: string }[] };

describe("slugs from text, as the core makes them", () => {
  it.each(fixtures.cases.map((c) => [c.text, c.slug] as const))("%j is %j", (text, slug) => {
    expect(slugify(text)).toBe(slug);
  });
});

const validFile = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/slugs/valid.json");
const valid = JSON.parse(readFileSync(validFile, "utf8")) as { cases: { slug: string; valid: boolean }[] };

describe("valid slugs, as the core checks them", () => {
  it.each(valid.cases.map((c) => [c.slug, c.valid] as const))("%j is %j", (slug, expected) => {
    expect(isValidSlug(slug)).toBe(expected);
  });
});
