import { readFileSync } from "node:fs";
import { afterEach, describe, expect, it, vi } from "vitest";
import { componentEdit, viewFor, type Edit, type EditableEntry } from "../src/index.js";

interface Place {
  field: string;
  holds: "list" | "one" | "richText";
  key: string;
  sys?: { ref: string | null; locale?: string };
}

const { entry, cases } = JSON.parse(readFileSync(new URL("../../../tests/fixtures/addresses/cases.json", import.meta.url), "utf8")) as {
  entry: { id: string; locale: string };
  cases: { name: string; in: [Place, ...Place[]]; field: string; address: string }[];
};
const page: EditableEntry = { ...entry, fields: {} };

const within = (places: Place[], active: boolean) =>
  places.reduce<EditableEntry | Edit>((of, p) => componentEdit(of, p.field, p.holds === "one" ? null : p.key, p.sys, active), page) as Edit;

describe("componentEdit", () => {
  it.each(cases.filter((c) => c.in.length > 0))("$name", ({ in: places, field, address }) => {
    expect(within(places, true)(field)).toEqual({ "data-aronia": address });
    expect(within(places, false)(field)).toEqual({});
  });

  it("takes whether the page is in preview from the edit around it", () => {
    const outer = componentEdit(page, "list", "a", undefined, true);
    expect(componentEdit(outer, "one", null, undefined, false)("text")).toEqual({ "data-aronia": `${entry.id}:en:list[k:a].one.text` });
  });

  it("addresses only a shared component when it isn't told where it is", () => {
    expect(componentEdit(null, undefined, "a", { ref: null }, true)("text")).toEqual({});
    expect(componentEdit(page, undefined, "a", { ref: null }, true)("text")).toEqual({});
    expect(componentEdit(null, undefined, "a", { ref: "shared", locale: "nb" }, true)("text")).toEqual({ "data-aronia": "shared:nb:text" });
    expect(componentEdit(null, undefined, "a", { ref: "shared" }, true)("text")).toEqual({});
  });

  it("types the paths: plain objects' fields, and no field of a value edited whole", () => {
    type Fields = { title: string; source: { name: string | null; link: { kind: "external"; href: string } | null }; image: { id: string; sys: { title: string | null } } | null };
    const edit: Edit<Fields> = componentEdit(page, "one", null, undefined, true);
    expect(edit("source.name")).toEqual({ "data-aronia": `${entry.id}:en:one.source.name` });
    edit("source.link");
    edit("image");
    // @ts-expect-error no such field
    edit("titel");
    // @ts-expect-error an image is picked whole
    edit("image.id");
    // @ts-expect-error a link is edited whole
    edit("source.link.href");
    const any: Edit = edit;
    any("whatever");
  });
});

describe("viewFor", () => {
  afterEach(() => vi.restoreAllMocks());

  it("leaves out a type without a view, with one warning, and says nothing of one left out on purpose", () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    expect(viewFor({ hero: "view" }, "hero")).toBe("view");
    expect(viewFor({ hero: null }, "hero")).toBeNull();
    expect(viewFor({}, "toString")).toBeNull();
    expect(viewFor({}, "toString")).toBeNull();
    expect(warn).toHaveBeenCalledTimes(1);
    expect(warn.mock.calls[0]![0]).toContain('"toString"');
  });
});
