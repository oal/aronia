// A matched list's fields: invariant containers and their reasons, a rich-text hint's markup, and an empty rich text.
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type Answer, type Call, type Json } from "../testing/fakeHost.js";
import { formHost, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { StoryRouter } from "../testing/StoryRouter.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const doc = (...paragraphs: string[]): Json => ({
  type: "doc",
  attrs: { schemaVersion: 1 },
  content: paragraphs.map((text) => ({ type: "paragraph", ...(text.length > 0 ? { content: [{ type: "text", text }] } : {}) })),
});
const item = (fields: { [key: string]: Json }) => ({ key: "a1", type: "item", sys: { ref: null }, fields });

const types: Json[] = [
  {
    key: "item",
    kind: "component",
    name: "Item",
    label: "Item",
    fields: [
      { key: "text", kind: "text", label: "Text", nullable: true },
      { key: "body", kind: "richText", label: "Body", nullable: true },
      { key: "extra", kind: "component", label: "Extra", components: ["extra"], matchedInvariant: true, nullable: true },
      { key: "pick", kind: "component", label: "Pick", components: ["extra"], nullable: true },
      { key: "fixed", kind: "objects", object: "Choice", label: "Fixed", matchedInvariant: true, default: [] },
      { key: "notes", kind: "components", label: "Notes", components: ["note"], matchedInvariant: true, default: [] },
    ],
  },
  { key: "extra", kind: "component", name: "Extra", label: "Extra", fields: [{ key: "note", kind: "text", label: "Extra note", nullable: true }] },
  { key: "note", kind: "component", name: "Note", label: "Note", fields: [{ key: "text", kind: "text", label: "Note text", nullable: true }] },
];
const objects: Json[] = [{ name: "Choice", fields: [{ key: "text", kind: "text", label: "Choice text", nullable: true }] }];

const otherItem = item({
  text: "Norsk tekst",
  body: doc("Norsk brødtekst"),
  extra: { key: "x1", type: "extra", sys: { ref: null }, fields: { note: "Norsk notat" } },
  pick: { key: "p1", type: "extra", sys: { ref: null }, fields: { note: "Norsk valg" } },
  fixed: [{ key: "f1", fields: { text: "Fast tekst" } }],
  notes: [{ key: "n1", type: "note", sys: { ref: null }, fields: { text: "Norsk merknad" } }],
});

function scratch(fields: { [key: string]: Json }, more: Partial<Scratch> = {}): Scratch {
  return {
    localized: true,
    fields: [{ key: "items", kind: "components", label: "Items", localized: true, matched: true, components: ["item"], default: [] }],
    types,
    objects,
    values: { items: [item(fields)] },
    otherLanguages: ["nb"],
    otherValues: { nb: { items: [otherItem] } },
    ...more,
  };
}

function show(scratchForm: Scratch, more?: (call: Call) => Answer | undefined) {
  const handler = formHost(scratchForm, more);
  return render(
    <FakeAdmin services={servicesFor(fakeHost(handler))} queries={testQueryClient()}>
      <StoryRouter path="/entries/sample">
        <ScratchForm scratch={scratchForm} />
      </StoryRouter>
    </FakeAdmin>,
  );
}

const row = (path: string) => document.querySelector(`[data-path="${CSS.escape(path)}"]`) as HTMLElement | null;

describe("matched fields", () => {
  it("shows no hint inside an invariant component, object or nested list", async () => {
    show(scratch({
      text: "",
      body: doc(""),
      extra: { key: "x1", type: "extra", sys: { ref: null }, fields: { note: "" } },
      pick: null,
      fixed: [{ key: "f1", fields: { text: "" } }],
      notes: [{ key: "n1", type: "note", sys: { ref: null }, fields: { text: "" } }],
    }));
    const hints = await screen.findAllByTestId("matched-hint");
    expect(hints.map((h) => h.textContent)).toEqual(["In Norwegian Bokmål: Norsk tekst", "In Norwegian Bokmål: Norsk brødtekst"]);
    for (const path of ["items[k:a1].extra.note", "items[k:a1].fixed[k:f1].text", "items[k:a1].notes[k:n1].text"]) {
      expect(row(path)?.querySelector('[data-testid="matched-hint"]')).toBeNull();
    }
  });

  it("puts a rich text's hint in a div, never a block inside a p", async () => {
    show(scratch({
      text: "",
      body: doc(""),
      extra: null,
      fixed: [],
      notes: [],
    }));
    const hint = await waitFor(() => {
      const found = [...document.querySelectorAll<HTMLElement>('[data-testid="matched-hint"]')].find((h) => h.dataset["from"] === "nb" && h.textContent?.includes("Norsk brødtekst"));
      if (!found) throw new Error("no rich text hint yet");
      return found;
    });
    expect(hint.tagName).toBe("DIV");
    expect(hint.querySelector("p div")).toBeNull();
  });

  it("counts a rich text of only empty paragraphs as empty for the hint and for the removal question", async () => {
    // The hint: English has an empty paragraph, Norwegian has text, so the hint shows.
    show(scratch({ text: "", body: doc(""), extra: null, fixed: [], notes: [] }));
    await waitFor(() => expect(screen.getAllByTestId("matched-hint").some((h) => (h.textContent ?? "").includes("Norsk brødtekst"))).toBe(true));
    cleanup();
    sessionStorage.clear();
    // The question: Norwegian has only an empty paragraph in its text and body, so removing the item asks nothing.
    const otherText = matchedOtherEmpty();
    const scratchForm = scratch({ text: "Min tekst", body: doc("Min brødtekst"), extra: null, fixed: [], notes: [] });
    scratchForm.otherValues = { nb: { items: [otherText] } };
    const fakeHosted = formHost(scratchForm);
    let patched = 0;
    show(scratchForm, (call) => {
      if (new URL(call.path, "https://cms.example.com").pathname.endsWith("/entries/0195f3b0-0000-7000-8000-0000000005a1") && call.method === "PATCH") patched++;
      return fakeHosted(call) as Answer | undefined;
    });
    fireEvent.click(await screen.findByRole("button", { name: /^Remove Item/ }));
    expect(screen.queryByRole("alertdialog")).toBeNull();
    await waitFor(() => expect(patched).toBeGreaterThan(0));
  });

  it("asks before removing a single component inside an item when another language has its text", async () => {
    const scratchForm = scratch({
      text: "Min tekst",
      body: doc("Min brødtekst"),
      extra: null,
      pick: { key: "p1", type: "extra", sys: { ref: null }, fields: { note: "Min notat" } },
      fixed: [],
      notes: [],
    });
    scratchForm.otherValues = { nb: { items: [otherItem] } };
    show(scratchForm);
    fireEvent.click(await screen.findByRole("button", { name: "Remove" }));
    const dialog = await screen.findByRole("alertdialog");
    expect(dialog.textContent).toContain("Norwegian Bokmål");
    expect(dialog.textContent).toContain("History");
  });

  it("locks adding and removing a single component inside an item for a language-limited grant", async () => {
    const rights = { sys: { rights: { variant: ["content.write", "content.publish"], invariant: [], matchedItems: false } } };
    const empty = scratch({ text: "Min tekst", body: doc("Min brødtekst"), extra: null, pick: null, fixed: [], notes: [] }, rights);
    show(empty);
    const add = await screen.findByRole("button", { name: "Add Extra" });
    expect(add).toHaveProperty("disabled", true);
    expect(document.getElementById(add.getAttribute("aria-describedby")!)?.textContent).toContain("Your permissions don't cover that");
    cleanup();
    sessionStorage.clear();
    const filled = scratch({ text: "Min tekst", body: doc("Min brødtekst"), extra: null, pick: { key: "p1", type: "extra", sys: { ref: null }, fields: { note: "Min notat" } }, fixed: [], notes: [] }, rights);
    show(filled);
    const remove = await screen.findByRole("button", { name: "Remove" });
    expect(remove).toHaveProperty("disabled", true);
    expect(document.getElementById(remove.getAttribute("aria-describedby")!)?.textContent).toContain("Your permissions don't cover that");
  });

  it("makes [Invariant] fields read-only with the reason for a language-limited grant, also inside invariant containers", async () => {
    const limited = scratch(
      {
        text: "Min tekst",
        body: doc("Min brødtekst"),
        extra: { key: "x1", type: "extra", sys: { ref: null }, fields: { note: "Notat" } },
        fixed: [{ key: "f1", fields: { text: "Fast tekst" } }],
        notes: [{ key: "n1", type: "note", sys: { ref: null }, fields: { text: "Merknad" } }],
      },
      { sys: { rights: { variant: ["content.write", "content.publish"], invariant: [] } } },
    );
    show(limited);
    const text = await screen.findByDisplayValue("Min tekst");
    expect(text).toHaveProperty("readOnly", false);
    for (const value of ["Notat", "Fast tekst", "Merknad"]) {
      const field = screen.getByDisplayValue(value);
      expect(field, value).toHaveProperty("readOnly", true);
      expect(field.closest("[data-path]")?.textContent, value).toContain("permissions only allow editing some languages");
    }
  });
});

function matchedOtherEmpty() {
  return item({
    text: "",
    body: doc(""),
    extra: { key: "x1", type: "extra", sys: { ref: null }, fields: { note: "" } },
    pick: null,
    fixed: [{ key: "f1", fields: { text: "" } }],
    notes: [{ key: "n1", type: "note", sys: { ref: null }, fields: { text: "" } }],
  });
}
