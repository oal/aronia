// The shared hint fixtures (tests/fixtures/hints), also run by the core's tests (HintFixtureTests): a field's name and
// placeholder in the admin's language, as the preview's sys.hints carries them (docs/spec/06-api.md#field-hints).
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { fieldLabel, fieldPlaceholder, readForm, type FieldOwner } from "../src/model/form.js";

interface Case {
  name: string;
  owner: FieldOwner;
  field: string;
  language: string | null;
  label: string;
  placeholder: string | null;
}
interface Fixtures {
  manifest: JsonValue;
  cases: Case[];
}

const fixtures = JSON.parse(readFileSync(join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/hints/cases.json"), "utf8")) as Fixtures;

describe("field hints", () => {
  it.each(fixtures.cases.map((c) => [c.name, c] as const))("%s", (_name, c) => {
    const model = readForm(fixtures.manifest, c.language ?? "en");
    const field = "type" in c.owner
      ? model.types.get(c.owner.type)!.fields.find((f) => f.key === c.field)!
      : model.objects.get(c.owner.object)!.fields.find((f) => f.key === c.field)!;
    expect(fieldLabel(model, c.owner, field)).toBe(c.label);
    expect(fieldPlaceholder(model, c.owner, field)).toBe(c.placeholder);
  });
});
