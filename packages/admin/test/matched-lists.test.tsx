// The admin's side of matched lists (#827): one list in every language, its item controls, the hint from another
// language, the language switcher's missing-text marks, publishing ready languages, grant limits and reading other
// languages again after a carried write. The core decides; these check what the admin reads and sends.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { matchedHost, matchedIds, matchedWorld, type MatchedWorld } from "../testing/matchedFixtures.js";
import { announceLanguagesChanged } from "../src/editor/matchedChanges.js";
import { axeViolations, fakeHost, problem, renderAt, sizeWindow, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const ID = matchedIds.form;
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const queryOf = (call: Call) => new URL(call.path, "https://cms.example.com").searchParams;
const isDry = (call: Call) => queryOf(call).get("dryRun") === "true";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const writes = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);
const entryReads = (fake: ReturnType<typeof fakeHost>, locale: string) =>
  fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/${ID}` && queryOf(c).get("locale") === locale);

async function open(world: MatchedWorld, locale = "en", more?: Parameters<typeof matchedHost>[1]) {
  const handler = matchedHost(world, more);
  const fake = fakeHost(handler);
  renderAt(`/admin/entries/${ID}?locale=${locale}`, fake);
  await screen.findByTestId("entry-editor");
  await waitFor(() => expect(screen.getAllByRole("textbox", { name: /Label|Etikett/ }).length).toBeGreaterThan(0));
  return fake;
}

/** The item card holding a text field with this value. */
function cardOf(value: string): HTMLElement {
  const input = screen.getByDisplayValue(value);
  const card = input.closest(".item-card");
  if (!(card instanceof HTMLElement)) throw new Error(`no item card around ${value}`);
  return card;
}

describe("the list in every language", () => {
  it.each([
    { locales: ["en"], name: "one language" },
    { locales: ["en", "nb"], name: "two languages" },
    { locales: ["en", "nb", "sv"], name: "three languages" },
  ])("adds and moves an item without asking, in $name", async ({ locales }) => {
    const world = matchedWorld({ locales });
    const fake = await open(world);
    expect(screen.getByRole("button", { name: /Add Input/ })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: /Add Input/ }));
    await waitFor(() => expect(screen.getAllByRole("textbox", { name: /Label|Etikett/ })).toHaveLength(3));
    // Adding asked nothing.
    expect(screen.queryByRole("alertdialog")).toBeNull();
    fireEvent.blur(screen.getAllByRole("textbox", { name: /Label|Etikett/ })[2]!);
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    const add = writes(fake).flatMap((call) => ((call.body as { ops?: { op: string; path: string }[] }).ops ?? []));
    expect(add).toContainEqual(expect.objectContaining({ op: "insert", path: "inputs" }));
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("saved"));
    // Moving the second item up asks nothing either.
    const before = writes(fake).length;
    fireEvent.click(within(cardOf("Your email")).getByRole("button", { name: /Move Input: Your email up/ }));
    expect(screen.queryByRole("alertdialog")).toBeNull();
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(before));
    const move = writes(fake).slice(before).flatMap((call) => ((call.body as { ops?: { op: string; path: string }[] }).ops ?? []));
    expect(move).toContainEqual(expect.objectContaining({ op: "move", path: "inputs" }));
  });

  it("asks before removing an item only when another language has its own text in it, naming that language and History", async () => {
    const world = matchedWorld();
    const fake = await open(world);
    const second = cardOf("Your email");
    fireEvent.click(within(second).getByRole("button", { name: /Remove Input: Your email/ }));
    const dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByTestId("matched-remove-question").textContent).toBe(
      "This item has its own text in Norwegian Bokmål. Removing it removes that text too. A version is kept in History, so the text can be brought back.",
    );
    expect(writes(fake)).toEqual([]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect(screen.getAllByRole("textbox", { name: /Label|Etikett/ })).toHaveLength(1));
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    const remove = writes(fake).flatMap((call) => ((call.body as { ops?: { op: string; key: string }[] }).ops ?? []));
    expect(remove).toContainEqual(expect.objectContaining({ op: "remove", path: "inputs", key: "a2" }));
    // The core carried the removal to Norwegian too.
    expect((world.fields["nb"]!["inputs"] as Json[]).map((item) => (item as { key: string }).key)).toEqual(["a1"]);
  });

  it("removes without asking when the item has no text of its own in another language (a new item not translated yet)", async () => {
    const world = matchedWorld();
    const en = world.fields["en"]!;
    const nb = world.fields["nb"]!;
    const newEn = { key: "a3", type: "formInput", sys: { ref: null }, fields: { label: "Your phone", name: "phone", options: [] } };
    const newNb = { key: "a3", type: "formInput", sys: { ref: null }, fields: { label: null, name: "phone", options: [] } };
    en["inputs"] = [...(en["inputs"] as Json[]), newEn];
    nb["inputs"] = [...(nb["inputs"] as Json[]), newNb];
    const fake = await open(world);
    fireEvent.click(within(cardOf("Your phone")).getByRole("button", { name: /Remove Input: Your phone/ }));
    expect(screen.queryByRole("alertdialog")).toBeNull();
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    expect((writes(fake)[0]!.body as { ops?: { op: string }[] }).ops).toContainEqual(expect.objectContaining({ op: "remove" }));
  });

  it("names every other language that has text in the item when there are three", async () => {
    const world = matchedWorld({ locales: ["en", "nb", "sv"] });
    await open(world);
    fireEvent.click(within(cardOf("Your name")).getByRole("button", { name: /Remove Input: Your name/ }));
    const dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByTestId("matched-remove-question").textContent).toContain("Norwegian Bokmål and Swedish");
  });

  it("asks in a dialog the keyboard can leave with Escape, keeping the item", async () => {
    const world = matchedWorld();
    const fake = await open(world);
    fireEvent.click(within(cardOf("Your email")).getByRole("button", { name: /Remove Input: Your email/ }));
    const dialog = await screen.findByRole("alertdialog");
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("alertdialog")).toBeNull());
    expect(writes(fake)).toEqual([]);
    expect(cardOf("Your email")).toBeTruthy();
  });
});

describe("texts that need translating", () => {
  it("shows the original language's text as a hint beside an empty field of a new item, tied to it for screen readers", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["nb"] });
    await open(world, "nb");
    const hints = await screen.findAllByTestId("matched-hint");
    expect(hints.map((h) => h.textContent)).toContain("In English: Your email");
    const input = screen.getAllByRole("textbox", { name: "Label" }).find((el) => (el as HTMLInputElement).value === "")!;
    expect(input.getAttribute("aria-describedby")?.split(" ").some((id) => document.getElementById(id)?.textContent === "In English: Your email")).toBe(true);
    expect(screen.getByDisplayValue("Ditt navn")).toBeTruthy();
  });

  it("marks the language that lacks texts in the language switcher, in words a screen reader hears, and marks no language when it has only one", async () => {
    const world = matchedWorld({ locales: ["en", "nb", "sv"], missing: ["nb", "sv"] });
    const fake = await open(world, "en");
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ID}/validate`)).toBe(true));
    fireEvent.click(await screen.findByTestId("locale-switcher"));
    const menu = await screen.findByRole("menu");
    expect(within(menu).getByTestId("locale-missing-nb").textContent).toBe("1 missing text");
    expect(within(menu).getByTestId("locale-missing-sv").textContent).toBe("1 missing text");
    expect(within(menu).queryByTestId("locale-missing-en")).toBeNull();
    expect(within(menu).getByRole("menuitem", { name: /Norwegian.*1 missing text/ })).toBeTruthy();
    expect(within(menu).getByRole("menuitem", { name: /Swedish.*1 missing text/ })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    cleanup();
    // One language: nothing to mark, and the validation isn't asked.
    sessionStorage.clear();
    const single = matchedWorld({ locales: ["en"], missing: ["en"] });
    const one = await open(single, "en");
    await waitFor(() => expect(screen.getByTestId("locale-switcher")).toBeTruthy());
    expect(one.calls.some((c) => pathOf(c) === `${BASE}/entries/${ID}/validate`)).toBe(false);
    expect(screen.queryByTestId("locale-switcher-missing")).toBeNull();
  });

  it("names the current language's missing text in the switcher's accessible name too", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["nb"] });
    await open(world, "nb");
    await waitFor(() => expect(screen.getByTestId("locale-switcher").getAttribute("aria-label")).toBe("Language: Norwegian Bokmål, 1 missing text"));
    expect(screen.getByTestId("locale-switcher-missing")).toBeTruthy();
  });
});

describe("someone who may change only some languages", () => {
  it("can edit the texts, but add, move and remove are disabled with the reason", async () => {
    const world = matchedWorld({ rights: { variant: ["content.write", "content.publish"], invariant: [] } });
    const fake = await open(world);
    await waitFor(() => expect(screen.getAllByTestId("matched-limit").length).toBeGreaterThan(0));
    const limit = screen.getAllByTestId("matched-limit")[0]!;
    expect(limit.textContent).toContain("Your permissions don't cover that");
    const add = screen.getByRole("button", { name: /Add Input/ }) as HTMLButtonElement;
    expect(add.disabled).toBe(true);
    expect(add.getAttribute("aria-describedby")).toBe(limit.id);
    expect(within(cardOf("Your email")).getByRole("button", { name: /Move Input: Your email up/ })).toHaveProperty("disabled", true);
    expect(within(cardOf("Your email")).getByRole("button", { name: /Move Input: Your email down/ })).toHaveProperty("disabled", true);
    expect(within(cardOf("Your email")).getByRole("button", { name: /Remove Input: Your email/ })).toHaveProperty("disabled", true);
    expect(within(cardOf("Your email")).getByRole("button", { name: /More for Input: Your email/ })).toHaveProperty("disabled", true);
    // The text of this language stays writable.
    expect(screen.getByDisplayValue("Your email")).toHaveProperty("readOnly", false);
    expect(writes(fake)).toEqual([]);
    expect(await axeViolations()).toEqual([]);
  });
});

describe("publishing some languages", () => {
  const languageBox = (dialog: HTMLElement, language: string) => within(dialog).getByTestId(`publish-language-${language}`).querySelector("input") as HTMLInputElement;
  const publishCalls = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ID}/publish` && isDry(c));
  const realPublish = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ID}/publish` && !isDry(c));

  it("ticks the ready language, names the one it leaves out, asks the core about each, and publishes only the chosen language", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["nb"] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    await waitFor(() => expect(languageBox(dialog, "en").checked).toBe(true));
    expect(languageBox(dialog, "nb").checked).toBe(false);
    expect(languageBox(dialog, "nb").disabled).toBe(true);
    expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toBe("Norwegian Bokmål is left out: it isn't ready to publish yet.");
    // Each language was asked by itself, and the publish dry run names only the ready one.
    await waitFor(() => expect(publishCalls(fake).map((c) => (c.body as { locales?: string[] }).locales).filter((l) => l !== undefined)).toEqual([["en"], ["nb"], ["en"]]));
    expect(publishCalls(fake).at(-1)!.body).toEqual({ with: [], locales: ["en"] });
    await axeViolations().then((v) => expect(v).toEqual([]));
    fireEvent.click(within(dialog).getByTestId("publish-confirm"));
    await waitFor(() => expect(realPublish(fake)).toHaveLength(1));
    expect(realPublish(fake)[0]!.body).toEqual({ with: [], locales: ["en"] });
    expect((await screen.findByTestId("toast")).textContent).toContain("The entry is published.");
  });

  it("with three languages, leaves out the incomplete one and sends the ones chosen", async () => {
    const world = matchedWorld({ locales: ["en", "nb", "sv"], missing: ["nb"] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    await waitFor(() => expect(languageBox(dialog, "en").checked).toBe(true));
    expect(languageBox(dialog, "nb").checked).toBe(false);
    expect(languageBox(dialog, "sv").checked).toBe(true);
    expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toContain("Norwegian Bokmål");
    expect(within(dialog).queryByTestId("publish-language-left-out-sv")).toBeNull();
    // Unticking Swedish leaves only English, and the next dry run and publish say so.
    fireEvent.click(languageBox(dialog, "sv"));
    await waitFor(() => expect(publishCalls(fake).at(-1)!.body).toEqual({ with: [], locales: ["en"] }));
    fireEvent.click(within(dialog).getByTestId("publish-confirm"));
    await waitFor(() => expect(realPublish(fake)).toHaveLength(1));
    expect(realPublish(fake)[0]!.body).toEqual({ with: [], locales: ["en"] });
  });

  it("with one language, keeps the publish as it is, without a language choice", async () => {
    const world = matchedWorld({ locales: ["en"] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await waitFor(() => expect(within(dialog).getByTestId("publish-confirm")).toBeTruthy());
    expect(within(dialog).queryByTestId("publish-languages")).toBeNull();
    await waitFor(() => expect(publishCalls(fake)).toHaveLength(1));
    expect(publishCalls(fake)[0]!.body).toEqual({ with: [] });
  });

  it("on a phone's width, the list and its removal question stay usable", async () => {
    sizeWindow(390, 844);
    const world = matchedWorld();
    await open(world);
    expect(screen.getAllByRole("textbox", { name: /Label/ })).toHaveLength(2);
    fireEvent.click(within(cardOf("Your email")).getByRole("button", { name: /Remove Input: Your email/ }));
    const dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByTestId("matched-remove-question")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("reading other languages again", () => {
  it("the page reads the other language again after a write that carried an item there", async () => {
    const world = matchedWorld();
    const fake = await open(world, "en");
    await waitFor(() => expect(entryReads(fake, "nb").length).toBeGreaterThan(0));
    const before = entryReads(fake, "nb").length;
    fireEvent.click(screen.getByRole("button", { name: /Add Input/ }));
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    await waitFor(() => expect(entryReads(fake, "nb").length).toBeGreaterThan(before));
  });

  it("a tab showing another language reads the entry again when told a write changed it", async () => {
    const world = matchedWorld();
    const fake = await open(world, "nb");
    expect((screen.getByDisplayValue("Ditt navn") as HTMLInputElement).value).toBe("Ditt navn");
    world.fields["nb"]!["title"] = "Endret i en annen fane";
    const inputs = world.fields["nb"]!["inputs"] as Json[];
    (inputs[0] as { fields: { label: string } }).fields.label = "Endret navn";
    world.revision += 1;
    act(() => announceLanguagesChanged({ entry: ID, changeset: null, locales: ["nb"] }));
    await waitFor(() => expect((screen.getByDisplayValue("Endret navn") as HTMLInputElement).value).toBe("Endret navn"));
  });

  it("reloads a preview that shows another language when a write changed it", async () => {
    const world = matchedWorld({ page: true });
    const fake = fakeHost(matchedHost(world));
    renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, fake, { previewUrl: "https://www.example.com/__aronia/preview?path=/#token={token}" });
    const frame = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    expect(frame).toBeTruthy();
    act(() => announceLanguagesChanged({ entry: ID, changeset: null, locales: ["en"] }));
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(frame));
  });

  it("shows the original's text in a new item after switching to the other language", async () => {
    const world = matchedWorld({ locales: ["en", "nb"] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByRole("button", { name: /Add Input/ }));
    const labels = screen.getAllByRole("textbox", { name: "Label" });
    fireEvent.change(labels[2]!, { target: { value: "Your phone" } });
    fireEvent.blur(labels[2]!);
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    expect((world.fields["nb"]!["inputs"] as Json[]).length).toBe(3);
    cleanup();
    sessionStorage.clear();
    // Open Norwegian: the new item has an empty label and English beside it as the hint.
    await open(world, "nb");
    await waitFor(() => expect(screen.getAllByTestId("matched-hint").some((h) => h.textContent === "In English: Your phone")).toBe(true));
  });
});

// A small host option check: the refusal a language's own dry run can carry is the core's.
describe("a language that is not ready", () => {
  it("marks the language left out when the dry run refuses it with requiredMissing", async () => {
    const world = matchedWorld({ locales: ["en", "nb"] });
    const handler = matchedHost(world, (call) => {
      if (pathOf(call) === `${BASE}/entries/${ID}/publish` && isDry(call) && JSON.stringify(call.body).includes('"nb"')) {
        return problem(422, "validation", "requiredMissing", "The entry can't be published", "Fill in the fields.", {
          errors: [{ pointer: "/fields/inputs/1/fields/label", code: "requiredMissing", message: "'label' is required to publish in 'nb'", entry: ID, locale: "nb" }],
        });
      }
      return undefined;
    });
    const fake = fakeHost(handler);
    renderAt(`/admin/entries/${ID}?locale=en`, fake);
    await screen.findByTestId("entry-editor");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    await waitFor(() => expect((within(dialog).getByTestId("publish-language-nb").querySelector("input") as HTMLInputElement).disabled).toBe(true));
    expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toContain("Norwegian Bokmål");
  });
});

