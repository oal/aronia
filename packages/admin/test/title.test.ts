// The shared title fixtures (tests/fixtures/titles), also run by the core's tests (TitleFixtureTests): the admin's copy
// of the title rule gives what the core's EntryLoader.Title stores as sys.title.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import type { JsonObject } from "../src/model/diff.js";
import { titleOf, type TitleType } from "../src/model/title.js";

interface FixtureField {
  key: string;
  kind: string;
  retired?: boolean;
  requiresPermission?: string;
  visibility?: string[];
  computed?: boolean;
}

interface Case {
  name: string;
  type: { titleField: string | null; assetKind?: string; fields: FixtureField[] };
  fields: JsonObject;
  title: string | null;
}

const file = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/titles/cases.json");
const fixtures = JSON.parse(readFileSync(file, "utf8")) as { cases: Case[] };

describe("titles from fields, as the core makes them", () => {
  it.each(fixtures.cases.map((c) => [c.name, c] as const))("%s", (_, c) => {
    const type: TitleType = {
      titleField: c.type.titleField,
      assetKind: c.type.assetKind ?? null,
      fields: c.type.fields.map((f) => ({ key: f.key, kind: f.kind, retired: f.retired === true, requiresPermission: f.requiresPermission ?? null, visibility: f.visibility ?? null, computed: f.computed === true })),
    };
    expect(titleOf(type, c.fields)).toBe(c.title);
  });
});
