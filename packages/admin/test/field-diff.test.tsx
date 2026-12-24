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

  it("says that a rich-text link opens in a new tab, and shows the change to it", () => {
    const body = (text: string, newTab: boolean): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Sign up on " }, { type: "text", text, marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com/talk", ...(newTab ? { newTab: true } : {}) } }] }, { type: "text", text: " before Friday." }] }],
    });
    const { container } = show("en", [{ path: "body", before: body("the page", false), after: body("the page", true) }]);
    const block = container.querySelector(".block-edited")!;
    expect(block.querySelector("del")?.textContent).toBe("the page goes to (https://example.com/talk)");
    expect(block.querySelector("ins")?.textContent).toBe("the page goes to (https://example.com/talk, opens in a new tab)");
    cleanup();
    // Its text is the address already: only the new tab is said.
    const { container: added } = show("en", [{ path: "body", before: null, after: body("https://example.com/talk", true) }]);
    expect(added.querySelector("[data-testid=link-note]")?.textContent).toBe("(opens in a new tab)");
  });

  it("shows a changed link's old and new address, and one address for a link with a word changed", () => {
    const body = (text: string, href: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Sign up on " }, { type: "text", text, marks: [{ type: "link", attrs: { kind: "external", href } }] }, { type: "text", text: " before Friday." }] }],
    });
    const read = (before: JsonValue, after: JsonValue) => {
      const { container } = show("en", [{ path: "body", before, after }]);
      for (const hidden of container.querySelectorAll(".visually-hidden")) hidden.remove();
      const block = container.querySelector(".block-edited")!;
      const texts = (name: string) => [...block.querySelectorAll(name)].map((e) => e.textContent);
      const out = { all: block.textContent, del: texts("del"), ins: texts("ins") };
      cleanup();
      return out;
    };
    const [one, two] = ["https://example.org/talk", "https://example.net/talk"];
    expect(read(body("the page", one), body("the page", two))).toMatchObject({ del: [`the page (${one})`], ins: [`the page (${two})`] });
    expect(read(body("the page", one), body("the new page", one))).toEqual({ all: `Sign up on the new page (${one}) before Friday.`, del: [], ins: ["new "] });
    // The changed word is the link's last: the address isn't new.
    expect(read(body("the page", one), body("the page here", one))).toEqual({ all: `Sign up on the page here (${one}) before Friday.`, del: [], ins: [" here"] });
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
