// The shared address fixtures (tests/fixtures/addresses), also run by the core's tests (AddressFixtureTests, the engine's
// marks) and Aronia.Razor's (FixtureTests): where a component's fields are addressed is one rule, written in each.
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { componentScope, editableComponentAttributes, editableRef, entryScope, type EditableEntry } from "../src/index.js";

interface Place {
  field: string;
  holds: "list" | "one" | "richText";
  key: string;
  sys?: { ref: string | null; locale?: string };
}

const { entry, cases } = JSON.parse(readFileSync(new URL("../../../tests/fixtures/addresses/cases.json", import.meta.url), "utf8")) as {
  entry: { id: string; locale: string };
  cases: { name: string; in: Place[]; field: string; address: string }[];
};

describe("the address fixtures", () => {
  it.each(cases)("$name", ({ in: places, field, address }) => {
    const scope = places.reduce((at, p) => componentScope(at, p.field, p.holds === "one" ? null : p.key, p.sys), entryScope(entry));
    expect(editableRef(scope.entry, scope.locale, scope.prefix + field)).toBe(address);
  });

  // `editable.component` finds out itself whether the entry's field holds a list or one component.
  it.each(cases.filter((c) => c.in.length === 1 && c.in[0]!.holds !== "richText" && !c.field.includes(".")))("editable.component: $name", ({ in: places, field, address }) => {
    const { field: holder, holds, key, sys } = places[0]!;
    const component = { key, type: "part", sys: sys ?? { ref: null }, fields: { [field]: "x" } };
    const of: EditableEntry & { fields: Record<string, (typeof component)[] | typeof component> } = { ...entry, fields: { [holder]: holds === "list" ? [component] : component } };
    expect(editableComponentAttributes(of, holder, component, field, true)).toEqual({ "data-aronia": address });
  });
});
