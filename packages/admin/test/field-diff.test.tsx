import { readFileSync } from "node:fs";
import { join } from "node:path";
// The diff names what changed by the model's labels, in the UI language: components by their type and summary, plain
// objects as labelled fields, places inside a value by their fields' labels. Item keys appear only in tooltips.
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { FieldChanges } from "../src/components/FieldDiff.js";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { I18nProvider, type UiLanguage } from "../src/i18n/i18n.js";
import { groupChanges, type Change } from "../src/model/diff.js";
import { readForm } from "../src/model/form.js";

afterEach(cleanup);

const manifest: JsonValue = {
  types: [
    {
      key: "landing",
      kind: "entry",
      label: "Landing page",
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title" },
        { key: "seo", kind: "object", object: "Seo", label: "Search engines" },
        { key: "sections", kind: "components", components: ["hero", "faq"], label: "Sections" },
        { key: "file", kind: "blob", label: "File" },
      ],
    },
    { key: "hero", kind: "component", label: "Hero", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline" }, { key: "tone", kind: "enum", enum: "Tone", label: "Tone" }] },
    {
      key: "faq",
      kind: "component",
      label: "FAQ",
      titleField: "heading",
      fields: [
        { key: "heading", kind: "text", label: "Heading" },
        { key: "items", kind: "objects", object: "Question", label: "Questions" },
      ],
    },
  ],
  objects: [
    { name: "Seo", fields: [{ key: "metaTitle", kind: "text", label: "Meta title" }, { key: "noIndex", kind: "boolean", label: "Hide from search" }] },
    { name: "Question", fields: [{ key: "question", kind: "text", label: "Question" }, { key: "answer", kind: "text", label: "Answer" }] },
  ],
  enums: [{ name: "Tone", values: ["calm", "loud"], labels: { calm: "Calm", loud: "Loud" } }],
  labels: {
    nb: {
      landing: "Landingsside",
      "landing.seo": "Søkemotorer",
      "landing.sections": "Seksjoner",
      hero: "Toppbanner",
      "hero.headline": "Overskrift",
      faq: "Spørsmål og svar",
      "faq.heading": "Tittel",
      "faq.items": "Spørsmål",
      "Seo.metaTitle": "Metatittel",
      "landing.seo.noIndex": "Skjul for søk",
      "Question.question": "Spørsmålet",
    },
  },
};

const changes: Change[] = [
  { path: "seo", before: { metaTitle: "Old meta", noIndex: false }, after: { metaTitle: "New meta", noIndex: true } },
  { path: "sections[k:h1].headline", before: "Old headline", after: "New headline", component: "hero" },
  { path: "sections[k:f1]", before: null, after: { key: "f1", type: "faq", fields: { heading: "Shipping", items: [{ key: "q1", fields: { question: "How long?", answer: "Two days" } }] } }, component: "faq" },
  { path: "sections[k:f2].items[k:q9].answer", before: "Soon", after: "Tomorrow", component: "faq" },
  { path: "sections[k:f2].items#order", before: [{ key: "q8" }, { key: "q9" }], after: [{ key: "q9" }, { key: "q8" }], component: null },
];

function show(lang: UiLanguage, list: Change[] = changes) {
  const model = readForm(manifest, lang);
  // A file's thumbnail, read through uploads.file.
  const host = fakeHost((call) => (call.path.startsWith("/api/authoring/v1/uploads/") && call.path.includes("/file") ? { status: 200, body: "image" } : undefined));
  return render(
    <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
      <I18nProvider lang={lang}>
        {groupChanges(list).map((group) => (
          <FieldChanges key={group.field} group={group} type="landing" model={model} titles={new Map()} />
        ))}
      </I18nProvider>
    </FakeAdmin>,
  );
}

/** Text a reader sees (tooltips aside): no item key, no raw field key, no JSON. */
function expectNoKeys(text: string) {
  for (const raw of ["h1", "f1", "f2", "q1", "q8", "q9", "metaTitle", "noIndex", "[k:", "{", "items", "sections"]) expect(text).not.toContain(raw);
}

describe("the diff's labels", () => {
  it("shows an object's fields, components and places by their labels, never by keys", () => {
    const { container } = show("en");
    const seo = container.querySelector('[data-field="seo"]') as HTMLElement;
    expect(within(seo).getByRole("heading", { level: 4 }).textContent).toContain("Search engines");
    expect(within(seo).getAllByText("Meta title").length).toBe(2);
    expect(within(seo).getByText("New meta")).toBeTruthy();
    expect(within(seo).getAllByText("Hide from search").length).toBe(2);
    expect(within(seo).getByText("Yes")).toBeTruthy();

    const added = container.querySelector('[data-item="sections[k:f1]"]') as HTMLElement;
    expect(within(added).getByText("FAQ")).toBeTruthy();
    expect(within(added).getAllByText("Shipping").length).toBeGreaterThan(0);
    expect(within(added).getByText("Questions")).toBeTruthy();
    expect(within(added).getAllByText("How long?").length).toBeGreaterThan(0);
    // The key stays available to developers, in the tooltip.
    expect(added.querySelector('[title="key f1"]')).not.toBeNull();

    // A place inside a nested list reads by its labels, with the item's type where the diff knows it.
    const nested = container.querySelector('[data-item="sections[k:f2].items[k:q9]"]') as HTMLElement;
    expect(nested.textContent).toContain("in Questions");
    expect(within(nested).getByText("Answer")).toBeTruthy();
    const order = container.querySelector('[data-order="sections[k:f2].items"]') as HTMLElement;
    expect(order.textContent).toContain("Questions");

    // A changed item is named by its title field's new value.
    const changedHero = container.querySelector('[data-item="sections[k:h1]"] > p') as HTMLElement;
    expect(changedHero.textContent).toContain("Hero");
    expect(changedHero.textContent).toContain("New headline");

    const text = (container.textContent ?? "").replace(/key \w+/g, "");
    expectNoKeys(text);
  });

  it("shows a file's details in words, in the UI language, with its fingerprint shortened", () => {
    const blob = (sha: string, name: string, size: number) => ({ sha256: sha, name, size, mediaType: "image/jpeg", width: 1600, height: 900, focalPoint: { x: 0.25, y: 0.5 } });
    const fileChange: Change[] = [{ path: "file", before: blob("a".repeat(64), "old.jpg", 1_234_567), after: blob("b".repeat(64), "garden.jpg", 2_400_000) }];
    const { container } = show("nb", fileChange);
    const text = container.textContent ?? "";
    for (const label of ["Filnavn", "Størrelse", "Bredde", "Høyde", "Type", "Fokuspunkt", "Fingeravtrykk"]) expect(text).toContain(label);
    expect(text).toContain("garden.jpg");
    expect(text).toContain("1600 piksler".replace("1600", (1600).toLocaleString("nb")));
    expect(text).toContain("25 % fra venstre, 50 % ned");
    expect(text).toMatch(/2[,.]4 MB|2[,.]3 MB/);
    expect(text).not.toContain("b".repeat(64));
    expect(container.querySelector(`code[title="${"b".repeat(64)}"]`)?.textContent).toBe("bbbbbbbb");
    expect(text).not.toContain("sha256");
    expect(text).not.toContain("{");
  });

  it("shows a file's thumbnail on each side, read through uploads.file", async () => {
    const blob = (sha: string, name: string) => ({ sha256: sha, name, size: 1000, mediaType: "image/jpeg", width: 10, height: 10 });
    const { container } = show("en", [{ path: "file", before: blob("a".repeat(64), "old.jpg"), after: blob("b".repeat(64), "new.jpg") }]);
    await waitFor(() => expect(container.querySelectorAll(".side .diff-thumb img")).toHaveLength(2));
  });


  it("shows a rich-text link's anchor and query", () => {
    const linked = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        {
          type: "paragraph",
          content: [
            {
              type: "text",
              text: "the guide",
              marks: [
                {
                  type: "link",
                  attrs: {
                    kind: "internal",
                    ref: { id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", type: "article", sys: { title: "Guide", url: "/guide" } },
                    anchor: "install",
                    query: "tab=all",
                    url: "/guide?tab=all#install",
                  },
                },
              ],
            },
          ],
        },
      ],
    };
    const { container } = show("en", [{ path: "body", before: null, after: linked }]);
    expect(container.textContent).toContain("#install");
    expect(container.textContent).toContain("?tab=all");
  });

  it("uses the model's translations in Norwegian", () => {
    const { container } = show("nb");
    const seo = container.querySelector('[data-field="seo"]') as HTMLElement;
    expect(within(seo).getByRole("heading", { level: 4 }).textContent).toContain("Søkemotorer");
    expect(within(seo).getAllByText("Metatittel").length).toBe(2);
    // An object field's translation under the field it is used in.
    expect(within(seo).getAllByText("Skjul for søk").length).toBe(2);
    expect(within(seo).getByText("Ja")).toBeTruthy();

    const added = container.querySelector('[data-item="sections[k:f1]"]') as HTMLElement;
    expect(within(added).getByText("Spørsmål og svar")).toBeTruthy();
    expect(within(added).getByText("Spørsmålet")).toBeTruthy();
    const headline = container.querySelector('[data-item="sections[k:h1]"]') as HTMLElement;
    expect(within(headline).getByText("Toppbanner")).toBeTruthy();
    expect(within(headline).getByText("Overskrift")).toBeTruthy();
    expectNoKeys((container.textContent ?? "").replace(/nøkkel \w+/g, ""));
  });

  it("shows a component list written whole by type, summary and labelled fields, enums by their labels", () => {
    const { container } = show("en", [
      {
        path: "sections",
        before: [{ key: "h1", type: "hero", fields: { headline: "Welcome", tone: "calm" } }],
        after: [
          { key: "h1", type: "hero", fields: { headline: "Welcome", tone: "loud" } },
          { key: "f1", type: "faq", fields: { heading: "Returns", items: [] } },
        ],
      },
    ]);
    const field = container.querySelector('[data-field="sections"]') as HTMLElement;
    expect(within(field).getAllByText("Hero").length).toBeGreaterThan(0);
    expect(within(field).getAllByText("Welcome").length).toBeGreaterThan(0);
    expect(within(field).getByText("Loud")).toBeTruthy();
    expect(within(field).getByText("Calm")).toBeTruthy();
    expect(within(field).getAllByText("Returns").length).toBeGreaterThan(0);
    expect(screen.queryByText(/"headline"/)).toBeNull();
    expectNoKeys((container.textContent ?? "").replace(/key \w+/g, ""));
  });
});

describe("rich-text tables in a diff", () => {
  const cell = (type: "tableHeader" | "tableCell", text: string) => ({ type, content: [{ type: "paragraph", content: [{ type: "text", text }] }] });
  const table = (...rows: string[][]) => ({
    type: "table",
    content: rows.map((row, i) => ({ type: "tableRow", content: row.map((text) => cell(i === 0 ? "tableHeader" : "tableCell", text)) })),
  });

  it("shows the header row, folds unchanged rows into how many, and marks a changed cell word by word", () => {
    const before = { type: "doc", attrs: { schemaVersion: 1 }, content: [table(["Name", "Value"], ["Alpha", "One"], ["Beta", "Two"], ["Gamma", "Three"])] };
    const after = { type: "doc", attrs: { schemaVersion: 1 }, content: [table(["Name", "Value"], ["Alpha", "One"], ["Beta", "Two changed"], ["Gamma", "Three"])] };
    const { container } = show("en", [{ path: "body", before, after }]);
    const tableEl = container.querySelector(".diff-table") as HTMLElement;
    expect(tableEl).not.toBeNull();
    const rows = [...tableEl.querySelectorAll("tr")];
    // Header row, a fold, the changed row, and another fold.
    expect(rows.map((r) => r.className)).toEqual(["diff-table-row diff-table-same", "diff-table-fold", "diff-table-row diff-table-edited", "diff-table-fold"]);
    expect(rows[0]!.textContent).toContain("Name");
    expect(rows[1]!.textContent).toBe("1 unchanged row");
    expect(rows[3]!.textContent).toBe("1 unchanged row");
    expect(rows[2]!.querySelector("ins")?.textContent).toBe(" changed");
    expect(rows[2]!.querySelectorAll("td")).toHaveLength(2);
    expect(tableEl.textContent).not.toContain("Alpha");
  });

  it("marks a row removed whole without striking its text through", () => {
    const before = { type: "doc", attrs: { schemaVersion: 1 }, content: [table(["A", "B"], ["Old one", "Old two"], ["Keep", "Here"])] };
    const after = { type: "doc", attrs: { schemaVersion: 1 }, content: [table(["A", "B"], ["New three", "New four"], ["Keep", "Here"])] };
    const { container } = show("en", [{ path: "body", before, after }]);
    const removed = container.querySelector("tr.diff-table-removed") as HTMLElement;
    expect(removed).not.toBeNull();
    expect(removed.querySelector("del")).toBeNull();
    expect(removed.textContent).toContain("Old one");
    expect(container.querySelector("tr.diff-table-added")?.textContent).toContain("New three");
    // The removed row keeps its background/bar through the cell, and its accessible label.
    expect(removed.getAttribute("aria-label")).toBe("Removed");
  });

  it("shows a small changed list item by item, with a changed item's words diffed and added or removed items whole", () => {
    const doc = (items: string[]): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "bulletList", content: items.map((text) => ({ type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text }] }] })) }],
    });
    const { container } = show("en", [{ path: "body", before: doc(["Alpha one", "Beta two", "Gamma three"]), after: doc(["Alpha one changed", "Beta two", "Delta four entire"]) }]);
    const list = container.querySelector(".block-list ul") as HTMLElement;
    expect(list).not.toBeNull();
    expect([...list.querySelectorAll("li")].map((li) => li.className)).toEqual(["", "", "list-item-removed", "list-item-added"]);
    expect(list.querySelector("li ins")?.textContent).toBe(" changed");
    expect(list.querySelector("li.list-item-removed")?.getAttribute("aria-label")).toBeNull();
    expect(list.querySelector("li.list-item-removed .visually-hidden")?.textContent).toBe("Removed");
    expect(list.querySelector("li.list-item-added")?.textContent).toContain("Delta four entire");
  });

  it("marks formatting and link target changes on kept words and names them in words, in paragraphs and table cells", () => {
    const doc = (text: string, marks?: JsonValue): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text, ...(marks ? { marks: [marks] } : {}) }] }],
    });
    const bold: JsonValue = { type: "bold" };
    const plain = doc("Make this bold");
    const formatted = doc("Make this bold", bold);
    const formatting = show("en", [{ path: "body", before: plain, after: formatted }]);
    const marked = formatting.container.querySelector(".diff-mark-change") as HTMLElement;
    expect(marked).not.toBeNull();
    expect(marked.textContent).toBe("Make this bold");
    expect(marked.getAttribute("data-change")).toBe("formatting");
    expect(within(formatting.container).getByText("Formatting changed")).toBeTruthy();
    formatting.unmount();

    const link = (href: string): JsonValue => ({ type: "link", attrs: { kind: "external", href } });
    const linkDoc = doc("Read the guide", link("https://example.com/old"));
    const linkChanged = show("en", [{ path: "body", before: linkDoc, after: doc("Read the guide", link("https://example.com/new")) }]);
    expect(linkChanged.container.querySelector(".diff-mark-change")?.getAttribute("data-change")).toBe("link");
    expect(within(linkChanged.container).getByText("Link changed")).toBeTruthy();
    linkChanged.unmount();

    // The same inside a table cell: the cell is diffed word by word, and its changed link is named there too.
    const cell = (type: "tableHeader" | "tableCell", value: JsonValue) => ({ type, content: [(value as { content: JsonValue[] }).content[0]!] });
    const tableDoc = (href: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "table", content: [{ type: "tableRow", content: [cell("tableCell", doc("Read the guide", link(href)))] }] }],
    });
    const table = show("en", [{ path: "body", before: tableDoc("https://example.com/old"), after: tableDoc("https://example.com/new") }]);
    const scroller = table.container.querySelector(".diff-table-scroll") as HTMLElement;
    expect(scroller.getAttribute("role")).toBe("region");
    expect(scroller.getAttribute("aria-label")).toBe("Table changes");
    expect(scroller.tabIndex).toBe(0);
    expect(scroller.querySelector(".diff-mark-change")?.getAttribute("data-change")).toBe("link");
    expect(within(scroller).getByText("Link changed")).toBeTruthy();
  });

  it("shows inserted and deleted line breaks as a visible arrow with words for screen readers", () => {
    const paragraph = (content: JsonValue[]): JsonValue => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content }] });
    const withBreak = paragraph([{ type: "text", text: "Line one " }, { type: "hardBreak" }, { type: "text", text: "line two" }]);
    const withoutBreak = paragraph([{ type: "text", text: "Line one line two" }]);
    const { container } = show("en", [{ path: "body", before: withBreak, after: withoutBreak }]);
    const removed = container.querySelector(".rich-diff del.diff-break") as HTMLElement;
    expect(removed).not.toBeNull();
    expect(removed.textContent).toContain("↵");
    expect(removed.querySelector(".visually-hidden")?.textContent).toBe("line break");
    expect(removed.getAttribute("data-mark")).toBe("deleted:");
    expect(container.querySelector("ins.diff-break")).toBeNull();
    cleanup();
    const added = show("en", [{ path: "body", before: withoutBreak, after: withBreak }]).container;
    const inserted = added.querySelector(".rich-diff ins.diff-break") as HTMLElement;
    expect(inserted).not.toBeNull();
    expect(inserted.textContent).toContain("↵");
    expect(inserted.querySelector(".visually-hidden")?.textContent).toBe("line break");
    expect(inserted.getAttribute("data-mark")).toBe("inserted:");
    cleanup();
    const nb = show("nb", [{ path: "body", before: withoutBreak, after: withBreak }]).container;
    expect(nb.querySelector(".rich-diff ins.diff-break .visually-hidden")?.textContent).toBe("linjeskift");
  });

  it("does not pair table cells whose block type changed as an invisible word edit", () => {
    const cellBlock = (type: "paragraph" | "heading") => ({ type, ...(type === "heading" ? { attrs: { level: 2 } } : {}), content: [{ type: "text", text: "Same words" }] });
    const table = (type: "paragraph" | "heading"): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "table", content: [{ type: "tableRow", content: [{ type: "tableCell", content: [cellBlock(type)] }] }] }],
    });
    const { container } = show("en", [{ path: "body", before: table("paragraph"), after: table("heading") }]);
    expect(container.querySelector("tr.diff-table-removed")).not.toBeNull();
    expect(container.querySelector("tr.diff-table-added")).not.toBeNull();
    expect(container.querySelector("tr.diff-table-edited")).toBeNull();
  });

  it("renders a multi-line code block as one block, without inline-code borders per line", () => {
    const code = (text: string): JsonValue => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "codeBlock", attrs: { language: "sh" }, content: [{ type: "text", text }] }] });
    const { container } = show("en", [{ path: "body", before: code("one\ntwo"), after: code("one\nTWO") }]);
    const pre = container.querySelector(".rich-diff pre.block-edited") as HTMLElement;
    expect(pre).not.toBeNull();
    expect(pre.querySelectorAll("code")).toHaveLength(1);
    expect(pre.textContent).toContain("one");
    expect(pre.textContent).toContain("TWO");
    const css = readFileSync(join(process.cwd(), "src/styles.css"), "utf8");
    const reset = /\.field-diff pre code,[^}]*\}/.exec(css)?.[0] ?? "";
    expect(reset).toContain("display: block");
    expect(reset).toContain("border: 0");
  });
});
