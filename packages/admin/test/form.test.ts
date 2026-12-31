import { describe, expect, it } from "vitest";
import { enumLabel, fieldLabel, groupLabel, readForm, sections, typeLabel } from "../src/model/form.js";
import { writeLayout } from "../src/model/writeMode.js";
import { pointerToPath } from "../src/model/problems.js";
import { fromLocalInput, toLocalInput } from "../src/editor/fields.js";

const manifest = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      localized: true,
      titleField: "heading",
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true },
        { key: "heading", kind: "text", label: "Heading", required: true, localized: true, constraints: { maxLength: 120 } },
        { key: "kind", kind: "enum", enum: "ArticleKind", group: "Details" },
        { key: "secret", kind: "text", hidden: true },
        { key: "seo", kind: "object", object: "SeoMeta", group: "SEO" },
        { key: "publishedOn", kind: "date", group: "Details", order: 1 },
        { key: "sections", kind: "components", components: ["hero"], localized: true },
      ],
      computed: [{ key: "readingTime", kind: "number" }],
    },
    { key: "hero", kind: "component", name: "Hero", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline" }] },
  ],
  objects: [{ name: "SeoMeta", fields: [{ key: "title", kind: "text", label: "Title" }] }],
  enums: [{ name: "ArticleKind", values: ["story", "guide"], labels: { story: "Story", guide: "Guide" } }],
  labels: { nb: { article: "Artikkel", "article.heading": "Overskrift", "group:Details": "Detaljer", "ArticleKind.guide": "Veiledning", "SeoMeta.title": "Tittel" } },
};

describe("a type without a label of its own", () => {
  const model = (language: string, extra: object = {}) => readForm({ types: [{ key: "menuItem", kind: "component", name: "MenuItem", fields: [], ...extra }, { key: "factBox", name: "FactBox", fields: [] }] }, language);
  it("is called by its name in words, and a menu's item in the reader's language", () => {
    expect(typeLabel(model("en"), "factBox")).toBe("Fact box");
    expect(typeLabel(model("en"), "menuItem")).toBe("Menu item");
    expect(typeLabel(model("nb"), "menuItem")).toBe("Menypunkt");
    expect(typeLabel(model("nb", { label: "Lenke" }), "menuItem")).toBe("Lenke");
  });
});

describe("the form model", () => {
  it("labels fields, types, groups and enum members in the UI language, falling back to the model's names", () => {
    const nb = readForm(manifest, "nb");
    const en = readForm(manifest, "en");
    const article = nb.types.get("article")!;
    const heading = article.fields.find((f) => f.key === "heading")!;
    expect(fieldLabel(nb, { type: "article" }, heading)).toBe("Overskrift");
    expect(fieldLabel(en, { type: "article" }, heading)).toBe("Heading");
    expect(fieldLabel(nb, { type: "article" }, article.fields.find((f) => f.key === "slug")!, () => "Adressenavn")).toBe("Adressenavn");
    expect(fieldLabel(nb, { object: "SeoMeta", usedIn: "article.seo" }, nb.objects.get("SeoMeta")!.fields[0]!)).toBe("Tittel");
    expect(typeLabel(nb, "article")).toBe("Artikkel");
    expect(typeLabel(en, "hero")).toBe("Hero");
    expect(groupLabel(nb, "Details")).toBe("Detaljer");
    expect(enumLabel(nb, "ArticleKind", "guide")).toBe("Veiledning");
    expect(enumLabel(nb, "ArticleKind", "story")).toBe("Story");
  });

  it("gives a type languages when any of its fields is localized, whatever the type's own flag says, as the core does", () => {
    const model = readForm(
      {
        types: [
          // The type's flag is only the default for its fields.
          { key: "author", kind: "entry", localized: false, fields: [{ key: "name", kind: "text" }, { key: "bio", kind: "text", localized: true }] },
          { key: "retired", kind: "entry", fields: [{ key: "old", kind: "text", localized: true, retired: true }] },
          { key: "off", kind: "entry", localized: true, fields: [{ key: "code", kind: "text", localized: false }] },
          { key: "computed", kind: "entry", fields: [{ key: "name", kind: "text" }], computed: [{ key: "greeting", kind: "text", localized: true }] },
        ],
      },
      "en",
    );
    expect([...model.types.values()].map((t) => [t.key, t.localized])).toEqual([
      ["author", true],
      ["retired", true],
      ["off", false],
      ["computed", false],
    ]);
  });

  it("orders by Order then declaration, groups by where each group's first field is, and leaves hidden fields out", () => {
    const article = readForm(manifest, "en").types.get("article")!;
    const list = sections(article.fields);
    expect(list.map((s) => [s.group, s.fields.map((f) => f.key)])).toEqual([
      ["Details", ["publishedOn", "kind"]],
      [null, ["slug", "heading", "sections", "readingTime"]],
      ["SEO", ["seo"]],
    ]);
    expect(article.fields.find((f) => f.key === "readingTime")!.computed).toBe(true);
  });

  it("hides a reference with no target only while it has no value, in the form and in write mode", () => {
    const model = readForm(
      {
        types: [
          {
            key: "form",
            kind: "entry",
            writeMode: true,
            fields: [
              { key: "title", kind: "text", label: "Title" },
              { key: "successPage", kind: "ref", label: "Page after sending", nullable: true, targets: [] },
              { key: "attachments", kind: "refs", label: "Attachments", default: [], targets: [] },
              { key: "hero", kind: "asset", label: "Hero", nullable: true, targets: [] },
              { key: "link", kind: "link", label: "Link", nullable: true, targets: [] },
              { key: "author", kind: "ref", label: "Author", nullable: true, targets: ["author"] },
            ],
          },
        ],
      },
      "en",
    );
    const form = model.types.get("form")!;
    // Only the manifest's own hidden flag is on the field; having no target is a matter of the value.
    expect(form.fields.map((f) => [f.key, f.hidden])).toEqual([
      ["title", false],
      ["successPage", false],
      ["attachments", false],
      ["hero", false],
      ["link", false],
      ["author", false],
    ]);
    const keys = (view: Parameters<typeof sections>[1]) => ({
      form: sections(form.fields, view).flatMap((s) => s.fields.map((f) => f.key)),
      write: [
        ...writeLayout(form, view).places.map((place) => place.field.key),
        ...writeLayout(form, view).chips.flatMap((group) => group.fields.map((field) => field.key)),
      ],
    });
    const empty = { valueAt: () => null };
    expect(keys(empty)).toEqual({ form: ["title", "link", "author"], write: ["title", "link", "author"] });
    const stored: { [key: string]: unknown } = {
      title: "Form",
      successPage: { id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77", type: "page", sys: { title: "Thank you" } },
      attachments: [{ id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e78", type: "file" }],
      hero: { id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e79", type: "image" },
    };
    const withValues = { valueAt: (path: string) => (stored[path] ?? null) as never };
    expect(keys(withValues)).toEqual({
      form: ["title", "successPage", "attachments", "hero", "link", "author"],
      write: ["title", "successPage", "attachments", "hero", "link", "author"],
    });
    // A removal that isn't saved yet keeps the row of what the saved draft has.
    const pendingRemoval = { valueAt: () => null as never, savedAt: (path: string) => (stored[path] ?? null) as never };
    expect(keys(pendingRemoval).form).toEqual(["title", "successPage", "attachments", "hero", "link", "author"]);
    // While the form's own Undo would bring the value back, its row stays.
    const undoable = { valueAt: () => null as never, savedAt: () => null as never, canUndoAt: (path: string) => path === "successPage" };
    expect(keys(undoable).form).toEqual(["title", "successPage", "link", "author"]);
  });

  it("places a validation pointer on the form's path by item key", () => {
    const model = readForm(manifest, "en");
    const fields = model.types.get("article")!.fields;
    const values = { heading: "", seo: { title: "x" }, sections: [{ key: "a1", type: "hero", fields: { headline: "" } }] };
    expect(pointerToPath(model, fields, values, "/fields/heading")).toBe("heading");
    expect(pointerToPath(model, fields, values, "/fields/seo/title")).toBe("seo.title");
    expect(pointerToPath(model, fields, values, "/fields/sections/0/fields/headline")).toBe("sections[k:a1].headline");
    expect(pointerToPath(model, fields, values, "/fields/sections/3/fields/headline")).toBe("sections");
    expect(pointerToPath(model, fields, values, "/locale")).toBeNull();
    expect(pointerToPath(model, fields, values, null)).toBeNull();
  });
});

describe("editor values", () => {
  it("shows instants in the browser's zone and stores them in UTC", () => {
    const local = toLocalInput("2027-03-01T08:30:00Z");
    expect(fromLocalInput(local)).toBe("2027-03-01T08:30:00Z");
    expect(fromLocalInput("")).toBeNull();
  });

  it("keeps a year that is being typed", () => {
    for (const typed of ["0002-04-14T18:00", "0020-04-14T18:00", "0203-04-14T18:00", "2031-04-14T18:00"]) {
      expect(toLocalInput(fromLocalInput(typed)!)).toBe(typed);
    }
  });
});
