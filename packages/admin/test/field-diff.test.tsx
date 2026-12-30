import { readFileSync } from "node:fs";
import { join } from "node:path";
// The diff names what changed by the model's labels, in the UI language: components by their type and summary, plain
// objects as labelled fields, places inside a value by their fields' labels. Item keys appear only in tooltips.
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import type { JsonValue } from "@aronia-cms/client";
import { FieldChanges, type Titles } from "../src/components/FieldDiff.js";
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
        { key: "more", kind: "link", label: "Read more" },
        { key: "menu", kind: "object", object: "Menu", label: "Menu" },
        { key: "cta", kind: "component", components: ["button"], label: "Button" },
        { key: "author", kind: "ref", label: "Author" },
        { key: "authors", kind: "refs", label: "Authors" },
        { key: "internal", kind: "text", label: "Internal note", hidden: true },
      ],
      computed: [
        { key: "readingTime", kind: "number", label: "Reading time" },
        { key: "secretScore", kind: "number", label: "Secret score", hidden: true },
      ],
    },
    { key: "button", kind: "component", label: "Button", titleField: "label", fields: [{ key: "label", kind: "text", label: "Label" }, { key: "to", kind: "link", label: "Goes to" }] },
    { key: "hero", kind: "component", label: "Hero", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline" }, { key: "tone", kind: "enum", enum: "Tone", label: "Tone" }, { key: "author", kind: "ref", label: "Author" }] },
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
    { name: "Menu", fields: [{ key: "first", kind: "link", label: "First link" }] },
    { name: "Seo", fields: [{ key: "metaTitle", kind: "text", label: "Meta title" }, { key: "noIndex", kind: "boolean", label: "Hide from search" }] },
    { name: "Question", fields: [{ key: "question", kind: "text", label: "Question" }, { key: "answer", kind: "text", label: "Answer" }] },
  ],
  enums: [{ name: "Tone", values: ["calm", "loud"], labels: { calm: "Calm", loud: "Loud" } }],
  labels: {
    nb: {
      landing: "Landingsside",
      "landing.seo": "Søkemotorer",
      "landing.sections": "Seksjoner",
      "landing.readingTime": "Lesetid",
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

function show(lang: UiLanguage, list: Change[] = changes, titles: Titles = new Map()) {
  const model = readForm(manifest, lang);
  // A file's thumbnail, read through uploads.file.
  const host = fakeHost((call) => (call.path.startsWith("/api/authoring/v1/uploads/") && call.path.includes("/file") ? { status: 200, body: "image" } : undefined));
  return render(
    <FakeAdmin services={servicesFor(host)} queries={testQueryClient()}>
      <I18nProvider lang={lang}>
        {groupChanges(list).map((group) => (
          <FieldChanges key={group.field} group={group} type="landing" model={model} titles={titles} />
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
  it("labels a computed value from its display name and translation, and shows a hidden one as a hidden field", () => {
    const translated = show("nb", [{ path: "readingTime", before: 2, after: 3 }]);
    expect(within(translated.container).getByRole("heading", { level: 4 }).textContent?.trim()).toBe("Lesetid");
    translated.unmount();

    // A hidden ordinary field and a hidden computed value both stay in the diff: [Hidden] is about the form.
    const hidden = show("en", [
      { path: "internal", before: "old", after: "new" },
      { path: "secretScore", before: 1, after: 2 },
    ]);
    expect(within(hidden.container).getByRole("heading", { level: 4, name: "Internal note" })).toBeTruthy();
    expect(within(hidden.container).getByRole("heading", { level: 4, name: "Secret score" })).toBeTruthy();
  });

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
    for (const label of ["Filnavn", "Størrelse", "Bredde", "Høyde", "Type", "Det som alltid skal vises", "Fingeravtrykk"]) expect(text).toContain(label);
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
    expect(block.querySelector("del")).toBeNull();
    expect(block.querySelector("ins")).toBeNull();
    expect(block.querySelector(".diff-mark-change")?.textContent).toBe("the page");
    expect(block.querySelector("[data-change=link] .diff-change-note, .diff-change-note[data-change=link]")?.textContent).toBe(
      "Link changed from https://example.com/talk to https://example.com/talk, opens in a new tab",
    );
    cleanup();
    // The same in a table's cell.
    const table = (newTab: boolean): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "table", content: [{ type: "tableRow", content: [{ type: "tableCell", content: [(body("the page", newTab) as { content: JsonValue[] }).content[0]!] }] }] }],
    });
    const { container: cells } = show("en", [{ path: "body", before: table(false), after: table(true) }]);
    expect(cells.querySelector("td del")).toBeNull();
    expect(cells.querySelector("td ins")).toBeNull();
    expect(cells.querySelector("td .diff-change-note[data-change=link]")?.textContent).toBe("Link changed from https://example.com/talk to https://example.com/talk, opens in a new tab");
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
      const out = { all: block.textContent, del: texts("del"), ins: texts("ins"), change: block.querySelector(".diff-change-note[data-change=link]")?.textContent };
      cleanup();
      return out;
    };
    const [one, two] = ["https://example.org/talk", "https://example.net/talk"];
    expect(read(body("the page", one), body("the page", two))).toEqual({
      all: `Sign up on the page Link changed from ${one} to ${two} before Friday.`,
      del: [],
      ins: [],
      change: `Link changed from ${one} to ${two}`,
    });
    expect(read(body("the page", one), body("the new page", one))).toEqual({ all: `Sign up on the new page (${one}) before Friday.`, del: [], ins: ["new "], change: undefined });
    // The changed word is the link's last: the address isn't new.
    expect(read(body("the page", one), body("the page here", one))).toEqual({ all: `Sign up on the page here (${one}) before Friday.`, del: [], ins: [" here"], change: undefined });
    // A link added to or taken off words that stay is named with its address, in words.
    const plain = (text: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Sign up on " }, { type: "text", text }, { type: "text", text: " before Friday." }] }],
    });
    expect(read(plain("the page"), body("the page", one))).toMatchObject({
      del: [],
      ins: [],
      change: `Link added: ${one}`,
    });
    expect(read(body("the page", one), plain("the page"))).toMatchObject({
      del: [],
      ins: [],
      change: `Link removed: ${one}`,
    });
  });

  it("puts a changed link's note after its words, once for a link with bold inside, before the text that follows", () => {
    const para = (href: string): JsonValue => ({
      type: "paragraph",
      content: [
        { type: "text", text: "Sign up on " },
        { type: "text", text: "the events page", marks: [{ type: "link", attrs: { kind: "external", href: "https://events.example.org/talk" } }] },
        { type: "text", text: " or read " },
        { type: "text", text: "the ", marks: [{ type: "link", attrs: { kind: "external", href } }] },
        { type: "text", text: "programme", marks: [{ type: "link", attrs: { kind: "external", href } }, { type: "bold" }] },
        { type: "text", text: " first." },
      ],
    });
    const doc = (href: string): JsonValue => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [para(href)] });
    const [oldUrl, newUrl] = ["https://events.example.org/old", "https://events.example.org/new"];
    const { container } = show("en", [{ path: "body", before: doc(oldUrl), after: doc(newUrl) }]);
    const notes = container.querySelectorAll(".diff-change-note[data-change=link]");
    expect(notes).toHaveLength(1);
    const note = notes[0] as HTMLElement;
    expect(note.textContent).toBe(`Link changed from ${oldUrl} to ${newUrl}`);
    const paragraph = container.querySelector("p.block-edited") as HTMLElement;
    expect(paragraph.textContent).toContain(`or read the programme Link changed from ${oldUrl} to ${newUrl} first.`);
    expect(paragraph.querySelector(".diff-mark-change[data-change=link]")).not.toBeNull();
    // The unchanged first link still names its own address beside its words, before the changed one.
    expect(paragraph.textContent?.indexOf("the events page")).toBeLessThan(paragraph.textContent?.indexOf("Link changed") ?? -1);
  });

  it("says a changed link once when words inside its text are inserted or deleted", () => {
    const body = (text: string, href: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Read " }, { type: "text", text, marks: [{ type: "link", attrs: { kind: "external", href } }] }, { type: "text", text: " before you come." }] }],
    });
    const [oldUrl, newUrl] = ["https://example.org/old", "https://example.org/new"];
    const { container } = show("en", [{ path: "body", before: body("the page", oldUrl), after: body("the new page", newUrl) }]);
    const notes = container.querySelectorAll(".diff-change-note[data-change=link]");
    expect(notes).toHaveLength(1);
    expect(notes[0]?.textContent).toBe(`Link changed from ${oldUrl} to ${newUrl}`);
    const paragraph = container.querySelector("p.block-edited") as HTMLElement;
    expect(paragraph.textContent).toContain(`Read the new page Link changed from ${oldUrl} to ${newUrl} before you come.`);
    cleanup();
    const removedWord = show("en", [{ path: "body", before: body("the old page", oldUrl), after: body("the page", newUrl) }]).container;
    expect(removedWord.querySelectorAll(".diff-change-note[data-change=link]")).toHaveLength(1);
  });

  it("says where a changed link went when the link ends in an inserted or deleted word or a line break", () => {
    const [one, two] = ["https://example.org/old", "https://example.org/new"];
    const body = (text: string, href: string | null, lineBreak = false): JsonValue => {
      const marks = href === null ? {} : { marks: [{ type: "link", attrs: { kind: "external", href } }] };
      return {
        type: "doc",
        attrs: { schemaVersion: 1 },
        content: [{ type: "paragraph", content: [{ type: "text", text: "Read " }, { type: "text", text, ...marks }, ...(lineBreak ? [{ type: "hardBreak", ...marks }] : []), { type: "text", text: " before you come." }] }],
      };
    };
    const notes = (before: JsonValue, after: JsonValue) => {
      const { container } = show("en", [{ path: "body", before, after }]);
      const out = [...container.querySelectorAll(".diff-change-note[data-change=link]")].map((e) => e.textContent);
      cleanup();
      return out;
    };
    const changed = [`Link changed from ${one} to ${two}`];
    expect(notes(body("the page", one), body("the page now", two))).toEqual(changed);
    expect(notes(body("the page now", one), body("the page", two))).toEqual(changed);
    expect(notes(body("the old programme", one), body("the old schedule", two))).toEqual(changed);
    expect(notes(body("the page", one, true), body("the page", two, true))).toEqual(changed);
    expect(notes(body("the old programme", null), body("the old schedule", two))).toEqual([`Link added: ${two}`]);
    expect(notes(body("the old programme", one), body("the old schedule", null))).toEqual([`Link removed: ${one}`]);
  });

  it("names a mark whose settings changed as changed, not added and removed", () => {
    const body = (color: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Highlighted", marks: [{ type: "highlight", attrs: { color } }] }] }],
    });
    const { container } = show("en", [{ path: "body", before: body("yellow"), after: body("green") }]);
    const note = container.querySelector(".diff-change-note[data-change=formatting]") as HTMLElement;
    expect(note.textContent).toBe("Formatting changed: highlight changed");
    cleanup();
  });

  const [guide, other] = ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02"];
  const visible = (root: Element) => {
    for (const hidden of root.querySelectorAll(".visually-hidden")) hidden.remove();
    return root.textContent;
  };

  it("tells two entries with one title apart, by address or id", () => {
    const body = (id: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Read the " }, { type: "text", text: "Guide", marks: [{ type: "link", attrs: { kind: "internal", ref: { id, type: "landing" } } }] }, { type: "text", text: " before you come." }] }],
    });
    const read = (titles: Titles, lang: UiLanguage = "en") => {
      const { container } = show(lang, [{ path: "body", before: body(guide), after: body(other) }], titles);
      const note = container.querySelector(".diff-change-note[data-change=link]") as HTMLElement;
      const out = visible(note);
      cleanup();
      return out;
    };
    const known = (title: string | null, one: string | null, two: string | null): Titles => new Map([[guide, { title, type: "landing", url: one }], [other, { title, type: "landing", url: two }]]);
    expect(read(known("Guide", "/guide", "/en/guide"))).toBe("Link changed from Guide, /guide to Guide, /en/guide");
    expect(read(known("Guide", null, null))).toBe(`Link changed from Guide, ${guide} to Guide, ${other}`);
    expect(read(known(null, null, null), "nb")).toBe(`Lenken er endret fra Uten tittel, ${guide} til Uten tittel, ${other}`);
    expect(read(new Map([[guide, null], [other, null]]), "nb")).toBe(
      `Lenken er endret fra en oppføring du ikke har tilgang til, ${guide} til en oppføring du ikke har tilgang til, ${other}`,
    );
  });

  it("tells two references with one title apart by address or id, and adds nothing when their titles differ", () => {
    const [kari, nora, landing, branch] = [
      "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e11",
      "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e12",
      "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e13",
      "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e14",
    ];
    const ref = (id: string, type = "author"): JsonValue => ({ id, type });
    const title = (entry: string, name: string, url: string | null = null) => [entry, { title: name, type: "author", url }] as const;
    const authors: Titles = new Map([title(kari, "Kari Nordmann"), title(nora, "Kari Nordmann")]);
    const read = (change: Change, titles: Titles = authors) => {
      const { container } = show("en", [change], titles);
      const out = {
        before: container.querySelector(".side-before .reference-address")?.textContent,
        after: container.querySelector(".side-after .reference-address")?.textContent,
      };
      cleanup();
      return out;
    };
    expect(read({ path: "author", before: ref(kari), after: ref(nora) })).toEqual({ before: ` (${kari})`, after: ` (${nora})` });
    // Addresses are shown when the entries have them.
    const pages: Titles = new Map([
      [landing, { title: "Kari Nordmann", type: "author", url: "/team/kari" }],
      [branch, { title: "Kari Nordmann", type: "author", url: "/team/nora" }],
    ]);
    expect(read({ path: "author", before: ref(landing), after: ref(branch) }, pages)).toEqual({ before: " (/team/kari)", after: " (/team/nora)" });
    // Two entries with one path in two sites are told apart by their ids.
    const sharedPath: Titles = new Map([
      [landing, { title: "Kari Nordmann", type: "author", url: "/team/kari" }],
      [branch, { title: "Kari Nordmann", type: "author", url: "/team/kari" }],
    ]);
    expect(read({ path: "author", before: ref(landing), after: ref(branch) }, sharedPath)).toEqual({ before: ` (${landing})`, after: ` (${branch})` });
    // Different titles already tell them apart; one entry on both sides is not changed.
    expect(read({ path: "author", before: ref(kari), after: ref(nora) }, new Map([title(kari, "Per Hansen"), title(nora, "Kari Nordmann")]))).toEqual({ before: undefined, after: undefined });
    expect(read({ path: "author", before: ref(kari), after: ref(kari) })).toEqual({ before: undefined, after: undefined });
    // A reference list collects the field's ids on both sides: every entry with a shared title gets its address or id.
    const { container } = show("en", [{ path: "authors", before: [ref(kari), ref(landing)], after: [ref(nora), ref(landing)] }], new Map([...authors, ...pages]));
    expect([...container.querySelectorAll(".side-before .reference-address")].map((e) => e.textContent)).toEqual([` (${kari})`, " (/team/kari)"]);
    expect([...container.querySelectorAll(".side-after .reference-address")].map((e) => e.textContent)).toEqual([` (${nora})`, " (/team/kari)"]);
    cleanup();
  });

  it("tells equal-title references apart across insertions, removals and reorders in one field", () => {
    const [kari, nora, ola] = [
      "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e11",
      "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e12",
      "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e13",
    ];
    const titles: Titles = new Map([
      [kari, { title: "Kari Nordmann", type: "author", url: null }],
      [nora, { title: "Kari Nordmann", type: "author", url: null }],
      [ola, { title: "Ola Hansen", type: "author", url: null }],
    ]);
    const ref = (id: string): JsonValue => ({ id, type: "author" });
    const read = (before: JsonValue[], after: JsonValue[]) => {
      const { container } = show("en", [{ path: "authors", before, after }], titles);
      const collect = (side: string) => [...container.querySelectorAll(`${side} .value-list li`)].map((li) => li.querySelector(".reference-address")?.textContent ?? null);
      const out = { before: collect(".side-before"), after: collect(".side-after") };
      cleanup();
      return out;
    };
    // Insert before Kari: both Karis show their ids; Ola does not.
    expect(read([ref(kari)], [ref(ola), ref(nora)])).toEqual({ before: [` (${kari})`], after: [null, ` (${nora})`] });
    // Reorder with a swap: [Kari, Ola] -> [Ola, Kari] still tells the two Karis apart.
    expect(read([ref(kari), ref(ola)], [ref(ola), ref(nora)])).toEqual({ before: [` (${kari})`, null], after: [null, ` (${nora})`] });
    // Removing one of two Karis names both so the one left is identifiable.
    expect(read([ref(kari), ref(nora)], [ref(kari)])).toEqual({ before: [` (${kari})`, ` (${nora})`], after: [` (${kari})`] });
  });

  it("tells equal-title references in different items of one field apart, and says nothing of titles still loading", () => {
    const [kari, nora, ola] = ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e11", "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e12", "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e13"];
    const titles: Titles = new Map([
      [kari, { title: "Kari Nordmann", type: "author", url: null }],
      [nora, { title: "Kari Nordmann", type: "author", url: null }],
      [ola, { title: "Ola Hansen", type: "author", url: null }],
    ]);
    const ref = (id: string): JsonValue => ({ id, type: "author" });
    const card = (key: string, id: string): JsonValue => ({ key, type: "hero", fields: { headline: key, author: ref(id) } });
    const addresses = (changes: Change[], known: Titles = titles) => {
      const { container } = show("en", changes, known);
      const out = [...container.querySelectorAll(".reference-address")].map((e) => e.textContent);
      cleanup();
      return out;
    };
    const author = (key: string, before: string, after: string): Change => ({ path: `sections[k:${key}].author`, before: ref(before), after: ref(after), component: "hero" });
    expect(addresses([author("a", ola, kari), author("b", ola, nora)])).toEqual([` (${kari})`, ` (${nora})`]);
    expect(addresses([author("a", kari, ola), author("b", ola, nora)])).toEqual([` (${kari})`, ` (${nora})`]);
    expect(addresses([author("a", ola, kari), { path: "sections[k:c]", before: null, after: card("c", nora), component: "hero" } as Change])).toEqual([` (${kari})`, ` (${nora})`]);
    expect(addresses([author("a", kari, nora)], new Map())).toEqual([]);
  });

  it("tells equal-title references apart inside a component in rich text and a component replaced by a new key", () => {
    const [kari, nora] = ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e11", "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e12"];
    const titles: Titles = new Map([
      [kari, { title: "Kari Nordmann", type: "author", url: null }],
      [nora, { title: "Kari Nordmann", type: "author", url: null }],
    ]);
    const ref = (id: string): JsonValue => ({ id, type: "author" });
    const card = (key: string, id: string, headline: string): JsonValue => ({ key, type: "hero", fields: { headline, author: ref(id) } });
    const rich = (key: string, id: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "component", attrs: { key, componentType: "hero", fields: { headline: "Opening hours", author: ref(id) } } }],
    });
    const richDiff = show("en", [{ path: "body", before: rich("c1", kari), after: rich("c1", nora) }], titles).container;
    expect([...richDiff.querySelectorAll(".reference-address")].map((e) => e.textContent)).toEqual([` (${kari})`, ` (${nora})`]);
    cleanup();
    const sectionsDiff = show(
      "en",
      [
        { path: "sections[k:old]", before: card("old", kari, "Old"), after: null, component: "hero" },
        { path: "sections[k:new]", before: null, after: card("new", nora, "New"), component: "hero" },
      ] as Change[],
      titles,
    ).container;
    expect([...sectionsDiff.querySelectorAll(".reference-address")].map((e) => e.textContent)).toEqual([` (${kari})`, ` (${nora})`]);
    cleanup();
  });

  it("tells two shared components with one title apart by address or id, and adds nothing when their titles differ", () => {
    const [one, two] = ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e21", "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e22"];
    const component = (ref: string, headline: string): JsonValue => ({ key: "s1", type: "hero", sys: { ref }, fields: { headline } });
    const change: Change = { path: "sections[k:s1]", before: component(one, "Same headline"), after: component(two, "Same headline"), component: "hero" };
    const titles: Titles = new Map([
      [one, { title: "Opening hours", type: "hero", url: "/hours" }],
      [two, { title: "Opening hours", type: "hero", url: "/branches/harbour/hours" }],
    ]);
    const { container } = show("en", [change], titles);
    expect(container.querySelector(".side-before .component-head")?.textContent).toContain("shared, from Opening hours");
    expect(container.querySelector(".side-before .reference-address")?.textContent).toBe(" (/hours)");
    expect(container.querySelector(".side-after .reference-address")?.textContent).toBe(" (/branches/harbour/hours)");
    cleanup();
    const different: Titles = new Map([
      [one, { title: "Opening hours", type: "hero", url: "/hours" }],
      [two, { title: "Garden talk", type: "hero", url: "/talk" }],
    ]);
    const { container: none } = show("en", [change], different);
    expect(none.querySelector(".reference-address")).toBeNull();
    cleanup();
    // References inside a component follow the same rule.
    const [kari, nora] = ["0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e11", "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e12"];
    const authors: Titles = new Map([[kari, { title: "Kari Nordmann", type: "author", url: null }], [nora, { title: "Kari Nordmann", type: "author", url: null }]]);
    const { container: inside } = show("en", [{ path: "sections[k:s1].author", before: { id: kari, type: "author" }, after: { id: nora, type: "author" }, component: "hero" }], authors);
    expect(inside.querySelector(".side-before .reference-address")?.textContent).toBe(` (${kari})`);
    expect(inside.querySelector(".side-after .reference-address")?.textContent).toBe(` (${nora})`);
    cleanup();
  });

  it("shows a link's address when only its old and new text together spell it", () => {
    const href = "https://example.org/a b";
    const body = (text: string): JsonValue => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Sign up here today: " }, { type: "text", text, marks: [{ type: "link", attrs: { kind: "external", href } }] }] }] });
    const { container } = show("en", [{ path: "body", before: body("https://example.org/a"), after: body(" b") }]);
    expect(container.querySelector("[data-testid=link-note]")?.textContent).toContain("https://example.org/a%20b");
  });

  it("shows where a link field goes, on its own and in a plain object and a component", () => {
    const to = (id: string, anchor: string | null = null): JsonValue => ({ kind: "internal", ref: { id, type: "landing" }, anchor, query: null });
    const titles: Titles = new Map([[guide, { title: "Guide", type: "landing", url: "/guide" }], [other, { title: "Guide", type: "landing", url: "/en/guide" }]]);
    const sides = (path: string, wrap: (link: JsonValue) => JsonValue) => {
      const { container } = show("en", [{ path, before: wrap(to(guide)), after: wrap(to(other, "easter")) }], titles);
      const out = [...container.querySelectorAll(".link-note")].map((e) => e.textContent);
      expect(container.textContent).toContain("Guide Landing page (/guide)");
      cleanup();
      return out;
    };
    const both = ["(/guide)", "(/en/guide#easter)"];
    expect(sides("more", (link) => link)).toEqual(both);
    expect(sides("menu", (first) => ({ first }))).toEqual(both);
    expect(sides("cta", (link) => ({ key: "b1", type: "button", fields: { label: "Read", to: link } }))).toEqual(both);
    // Without a title, or one the reviewer can't read.
    const { container } = show("en", [{ path: "more", before: to(guide), after: to(other) }], new Map([[guide, { title: null, type: "landing", url: null }], [other, null]]));
    expect(container.querySelector(".side-before")?.textContent).toContain(`Untitled Landing page (${guide})`);
    expect(container.querySelector(".side-after")?.textContent).toContain(`(an entry you can't read) Landing page (${other})`);
    cleanup();
    // One that couldn't be loaded, and a title with a direction of its own, isolated from what follows it.
    const failed = show("nb", [{ path: "more", before: to(guide), after: to(other) }], new Map([[guide, { title: null, type: null, url: null, failed: true }], [other, { title: "Guide \u202eediug", type: "landing", url: "/guide" }]])).container;
    expect(failed.querySelector(".side-before")?.textContent).toContain("(en oppføring som ikke kunne lastes)");
    expect(failed.querySelector(".side-before")?.textContent).toContain(`(${guide})`);
    expect(failed.querySelector(".side-after .reference bdi")?.textContent).toBe("Guide \u202eediug");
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

  it("marks formatting changes on kept words and names them in words, in paragraphs and table cells", () => {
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
    expect(within(formatting.container).getByText("Formatting changed: Bold added")).toBeTruthy();
    formatting.unmount();

    // The same inside a table cell: the cell is diffed word by word, and its formatting is named there too.
    const cell = (value: JsonValue) => ({ type: "tableCell", content: [(value as { content: JsonValue[] }).content[0]!] });
    const tableDoc = (marks?: JsonValue): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "table", content: [{ type: "tableRow", content: [cell(doc("Make this bold", marks))] }] }],
    });
    const table = show("en", [{ path: "body", before: tableDoc(), after: tableDoc(bold) }]);
    const scroller = table.container.querySelector(".diff-table-scroll") as HTMLElement;
    expect(scroller.getAttribute("role")).toBe("region");
    expect(scroller.getAttribute("aria-label")).toBe("Table changes");
    expect(scroller.tabIndex).toBe(0);
    expect(scroller.querySelector(".diff-mark-change")?.getAttribute("data-change")).toBe("formatting");
    expect(within(scroller).getByText("Formatting changed: Bold added")).toBeTruthy();
  });

  it("names which formatting changed, added and removed, in English and Norwegian", () => {
    const doc = (text: string, marks: JsonValue[]): JsonValue => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text, marks }] }] });
    const bold: JsonValue = { type: "bold" };
    const italic: JsonValue = { type: "italic" };
    const italicBold = show("en", [{ path: "body", before: doc("Both", [bold]), after: doc("Both", [italic]) }]);
    expect(within(italicBold.container).getByText("Formatting changed: Italic added and Bold removed")).toBeTruthy();
    cleanup();
    const removed = show("en", [{ path: "body", before: doc("Was bold", [bold]), after: doc("Was bold", []) }]);
    expect(within(removed.container).getByText("Formatting changed: Bold removed")).toBeTruthy();
    cleanup();
    const nb = show("nb", [{ path: "body", before: doc("Begge", [bold]), after: doc("Begge", [italic]) }]);
    expect(nb.container.textContent).toContain("Formateringen er endret: Kursiv lagt til og Fet fjernet");
    expect(nb.container.querySelector(".diff-mark-change")?.getAttribute("data-change")).toBe("formatting");
  });

  it("shows a changed link target's old and new address in a paired table cell, and addresses in unchanged cells", () => {
    const txt = (text: string, href?: string): JsonValue => ({ type: "text", text, ...(href ? { marks: [{ type: "link", attrs: { kind: "external", href } }] } : {}) });
    const paragraph = (...pieces: JsonValue[]): JsonValue => ({ type: "paragraph", content: pieces });
    const cell = (content: JsonValue): JsonValue => ({ type: "tableCell", content: [content] });
    const tableDoc = (href: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{
        type: "table",
        content: [{
          type: "tableRow",
          content: [
            cell(paragraph(txt("Read our "), txt("guide", href), txt(" first"))),
            cell(paragraph(txt("Read our "), txt("note", "https://example.org/note"), txt(" first"))),
          ],
        }],
      }],
    });
    const [oldUrl, newUrl] = ["https://example.org/old-guide", "https://example.org/new-guide"];
    const { container } = show("en", [{ path: "body", before: tableDoc(oldUrl), after: tableDoc(newUrl) }]);
    const row = container.querySelector(".diff-table-row.diff-table-edited") as HTMLElement;
    expect(row).not.toBeNull();
    const [changed, unchanged] = [...row.querySelectorAll("td")];
    expect(unchanged!.textContent).toContain("https://example.org/note");
    expect(changed!.querySelector("del")).toBeNull();
    expect(changed!.querySelector("ins")).toBeNull();
    expect(changed!.querySelector(".diff-mark-change")?.getAttribute("data-change")).toBe("link");
    expect(changed!.querySelector(".diff-change-note[data-change=link]")?.textContent).toBe(`Link changed from ${oldUrl} to ${newUrl}`);
    expect(changed!.textContent).toContain("guide");
  });

  it("shows a changed link target's old and new address in a paired list item, in unchanged items and in whole items", () => {
    const txt = (text: string, href?: string): JsonValue => ({ type: "text", text, ...(href ? { marks: [{ type: "link", attrs: { kind: "external", href } }] } : {}) });
    const item = (...pieces: JsonValue[]): JsonValue => ({ type: "listItem", content: [{ type: "paragraph", content: pieces }] });
    const listDoc = (guide: string, eventText: string, eventUrl: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{
        type: "bulletList",
        content: [
          item(txt("Keep our "), txt("guide", "https://example.org/keep"), txt(" close")),
          item(txt("Read our "), txt("guide", guide), txt(" first")),
          item(txt(eventText), txt(" programme", eventUrl)),
        ],
      }],
    });
    const [oldUrl, newUrl] = ["https://example.org/old-guide", "https://example.org/new-guide"];
    const [oldEvent, newEvent] = ["https://example.org/old-festival", "https://example.org/new-programme"];
    const { container } = show("en", [{ path: "body", before: listDoc(oldUrl, "Old festival", oldEvent), after: listDoc(newUrl, "Brand new", newEvent) }]);
    const list = container.querySelector(".block-list ul") as HTMLElement;
    expect(list).not.toBeNull();
    // Only an ordered list gets a start attribute.
    expect(list.hasAttribute("start")).toBe(false);
    const items = [...list.querySelectorAll("li")];
    const unchanged = items[0]!;
    expect(unchanged.textContent).toContain("https://example.org/keep");
    const edited = items[1]!;
    expect(edited.querySelector("del")).toBeNull();
    expect(edited.querySelector("ins")).toBeNull();
    expect(edited.querySelector(".diff-change-note[data-change=link]")?.textContent).toBe(`Link changed from ${oldUrl} to ${newUrl}`);
    // The third item's words stay paired by text too: only its words and link change are named.
    const changedItem = items[2]!;
    expect(changedItem.querySelector(".diff-change-note[data-change=link]")?.textContent).toBe(`Link changed from ${oldEvent} to ${newEvent}`);
    expect(changedItem.textContent).toContain("programme");
  });

  it("shows link addresses in whole blocks and whole table rows added or removed", () => {
    const txt = (text: string, href: string): JsonValue => ({ type: "text", text, marks: [{ type: "link", attrs: { kind: "external", href } }] });
    const paragraphDoc = (text: string, href: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [txt(text, href)] }],
    });
    const oldUrl = "https://example.org/old-page";
    const newUrl = "https://example.org/new-page";
    const blockDiff = show("en", [{ path: "body", before: paragraphDoc("Alpha beta gamma", oldUrl), after: paragraphDoc("Delta epsilon zeta", newUrl) }]).container;
    expect(blockDiff.querySelector(".block-removed")?.textContent).toContain(oldUrl);
    expect(blockDiff.querySelector(".block-added")?.textContent).toContain(newUrl);
    cleanup();

    const tableDoc = (text: string, href: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{
        type: "table",
        content: [{ type: "tableRow", content: [{ type: "tableCell", content: [{ type: "paragraph", content: [txt(text, href)] }] }] }],
      }],
    });
    const oldRow = "https://example.org/old-row";
    const newRow = "https://example.org/new-row";
    const tableDiff = show("en", [{ path: "body", before: tableDoc("Alpha beta gamma", oldRow), after: tableDoc("Delta epsilon zeta", newRow) }]).container;
    expect(tableDiff.querySelector("tr.diff-table-removed")?.textContent).toContain(oldRow);
    expect(tableDiff.querySelector("tr.diff-table-added")?.textContent).toContain(newRow);
  });

  it("shows newlines inside changed code as arrows with hidden words while keeping the newline", () => {
    const code = (text: string): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "codeBlock", attrs: { language: "sh" }, content: [{ type: "text", text }] }],
    });
    const { container } = show("en", [{ path: "body", before: code("line one\nline two"), after: code("line one\n\nline two") }]);
    const inserted = container.querySelector(".block-edited ins") as HTMLElement;
    expect(inserted).not.toBeNull();
    expect(inserted.querySelector(".diff-break-marker")?.textContent).toContain("↵");
    expect(inserted.querySelector(".visually-hidden")?.textContent).toBe("line break");
    const kept = inserted.cloneNode(true) as HTMLElement;
    for (const hidden of kept.querySelectorAll(".visually-hidden")) hidden.remove();
    expect(kept.textContent).toContain("↵\n");
    cleanup();
    const removed = show("en", [{ path: "body", before: code("line one\n\nline two"), after: code("line one\nline two") }]).container.querySelector(".block-edited del") as HTMLElement;
    expect(removed).not.toBeNull();
    expect(removed.querySelector(".diff-break-marker")?.textContent).toContain("↵");
    expect(removed.querySelector(".visually-hidden")?.textContent).toBe("line break");
    cleanup();
    const nb = show("nb", [{ path: "body", before: code("line one\nline two"), after: code("line one\n\nline two") }]).container;
    expect(nb.querySelector(".block-edited ins .visually-hidden")?.textContent).toBe("linjeskift");
  });

  it("marks a table cell's block boundary moved past a hard break", () => {
    const txt = (text: string): JsonValue => ({ type: "text", text });
    const paragraph = (...content: JsonValue[]): JsonValue => ({ type: "paragraph", content });
    const tableDoc = (blocks: JsonValue[]): JsonValue => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "table", content: [{ type: "tableRow", content: [{ type: "tableCell", content: blocks }] }] }],
    });
    const before = tableDoc([paragraph(txt("one")), paragraph(txt("two"), { type: "hardBreak" }, txt("three"))]);
    const after = tableDoc([paragraph(txt("one"), { type: "hardBreak" }, txt("two")), paragraph(txt("three"))]);
    const { container } = show("en", [{ path: "body", before, after }]);
    const row = container.querySelector(".diff-table-row.diff-table-edited") as HTMLElement;
    expect(row).not.toBeNull();
    expect(row.querySelectorAll(".diff-break").length).toBeGreaterThanOrEqual(2);
    expect(row.querySelector("del.diff-break") ?? row.querySelector("ins.diff-break")).not.toBeNull();
    expect(row.textContent).toContain("one");
    expect(row.textContent).toContain("three");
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
