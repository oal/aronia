// The open form's fields the preview's page may edit in place (M17-C, docs/spec/13-admin.md#on-the-page): plain text
// the person may write, at the form's paths, components by key, and a shared component's fields never (they are its
// own entry's).
import { describe, expect, it } from "vitest";
import { readForm } from "../src/model/form.js";
import { builtInEditors } from "../src/editor/builtins.js";
import { onPageFields } from "../src/editor/preview/pageFields.js";

const manifest = {
  types: [
    {
      key: "page",
      kind: "entry",
      name: "Page",
      label: "Page",
      titleField: "heading",
      fields: [
        { key: "heading", kind: "text", label: "Heading" },
        { key: "email", kind: "text", label: "Email", format: "email", nullable: true },
        { key: "note", kind: "text", label: "Note", readOnly: true, nullable: true },
        { key: "sections", kind: "components", components: ["quote"], label: "Sections" },
      ],
    },
    { key: "quote", kind: "component", name: "Quote", label: "Quote", fields: [{ key: "text", kind: "text", label: "Quotation", multiLine: true }] },
  ],
};

describe("onPageFields", () => {
  it("lists plain text the person may write, components by key, and leaves out a shared component's fields", () => {
    const model = readForm(manifest, "en");
    const type = model.types.get("page")!;
    const values = {
      heading: "Hello",
      email: "a@example.com",
      note: "n",
      sections: [
        { key: "a1", type: "quote", fields: { text: "Own" } },
        { key: "b2", type: "quote", fields: { text: "Shared" }, sys: { ref: "0d8f7a3e-2b1c-4e5f-9a6b-7c8d9e0f1a2b" } },
      ],
    };
    const fields = onPageFields(model, type, values, builtInEditors(), { readOnly: false, readOnlyFields: new Set(), label: (_owner, field) => field.label ?? field.key });
    expect(fields.map((f) => [f.path, f.multiLine])).toEqual([
      ["heading", false],
      ["sections[k:a1].text", true],
    ]);
    expect(onPageFields(model, type, values, builtInEditors(), { readOnly: true, readOnlyFields: new Set(), label: () => "" })).toEqual([]);
    expect(onPageFields(model, type, values, builtInEditors(), { readOnly: false, readOnlyFields: new Set(["heading"]), label: () => "" }).map((f) => f.path)).toEqual(["sections[k:a1].text"]);
  });
});
