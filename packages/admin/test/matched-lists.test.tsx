// The admin's side of matched lists (#827): one list in every language, its item controls, the hint from another
// language, the language switcher's missing-text marks, publishing ready languages, grant limits, request counts and
// reading other languages again after a carried write. The core decides; these check what the admin reads and sends.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { onlineManager } from "@tanstack/react-query";
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { matchedHost, matchedIds, matchedWorld, type MatchedWorld } from "../testing/matchedFixtures.js";
import { ids as libraryIds, editorHost } from "../testing/fixtures.js";
import { receiveLanguagesChanged } from "../src/editor/matchedChanges.js";
import { axeViolations, fakeHost, keepDrawer, problem, renderAt, sizeWindow, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const ID = matchedIds.checklist;
const OTHER = "0195f3b0-0000-7000-8000-0000000f0002";
const pathOf = (call: { path: string }) => new URL(call.path, "https://cms.example.com").pathname;
const queryOf = (call: { path: string }) => new URL(call.path, "https://cms.example.com").searchParams;
const isDry = (call: { path: string }) => queryOf(call).get("dryRun") === "true";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const writes = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);
const entryReads = (fake: ReturnType<typeof fakeHost>, locale: string) =>
  fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/${ID}` && queryOf(c).get("locale") === locale);
const validates = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ID}/validate`);
const publishCalls = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => pathOf(c).startsWith(`${BASE}/entries/`) && pathOf(c).endsWith("/publish") && isDry(c));
const realPublish = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ID}/publish` && !isDry(c));

async function open(world: MatchedWorld, locale = "en", more?: Parameters<typeof matchedHost>[1], options: Parameters<typeof renderAt>[2] = {}) {
  const handler = matchedHost(world, more);
  const fake = fakeHost(handler);
  renderAt(`/admin/entries/${ID}?locale=${locale}`, fake, options);
  await screen.findByTestId("entry-editor");
  await waitFor(() => expect(screen.getAllByRole("textbox", { name: /Text|Tekst/ }).length).toBeGreaterThan(0));
  return fake;
}

/** The item card holding a text field with this value. */
function cardOf(value: string): HTMLElement {
  const input = screen.getByDisplayValue(value);
  const card = input.closest(".item-card");
  if (!(card instanceof HTMLElement)) throw new Error(`no item card around ${value}`);
  return card;
}
const cards = () => [...document.querySelectorAll<HTMLElement>('[data-path="items"] .item-card')];

describe("the list in every language", () => {
  it.each([
    { locales: ["en"], name: "one language" },
    { locales: ["en", "nb"], name: "two languages" },
    { locales: ["en", "nb", "sv"], name: "three languages" },
  ])("adds and moves an item without asking, in $name", async ({ locales }) => {
    const world = matchedWorld({ locales });
    const fake = await open(world);
    fireEvent.click(screen.getByRole("button", { name: /Add Item/ }));
    await waitFor(() => expect(screen.getAllByRole("textbox", { name: /Text|Tekst/ })).toHaveLength(3));
    expect(screen.queryByRole("alertdialog")).toBeNull();
    fireEvent.blur(screen.getAllByRole("textbox", { name: /Text|Tekst/ })[2]!);
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    const add = writes(fake).flatMap((call) => ((call.body as { ops?: { op: string; path: string }[] }).ops ?? []));
    expect(add).toContainEqual(expect.objectContaining({ op: "insert", path: "items" }));
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("saved"));
    const before = writes(fake).length;
    fireEvent.click(within(cards()[2]!).getByRole("button", { name: /up$/ }));
    expect(screen.queryByRole("alertdialog")).toBeNull();
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(before));
    const move = writes(fake).slice(before).flatMap((call) => ((call.body as { ops?: { op: string; path: string }[] }).ops ?? []));
    expect(move).toContainEqual(expect.objectContaining({ op: "move", path: "items" }));
  });

  it("asks before removing an item only when another language has its own text in it, naming that language and History", async () => {
    const world = matchedWorld();
    const fake = await open(world);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    const dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByTestId("matched-remove-question").textContent).toBe(
      "The item goes from every language, with any text it has in Norwegian Bokmål. That text is in History or in the published version, so it can be brought back.",
    );
    expect(writes(fake)).toEqual([]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect(screen.getAllByRole("textbox", { name: /Text|Tekst/ })).toHaveLength(1));
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    const remove = writes(fake).flatMap((call) => ((call.body as { ops?: { op: string; key: string }[] }).ops ?? []));
    expect(remove).toContainEqual(expect.objectContaining({ op: "remove", path: "items", key: "a2" }));
    expect((world.fields["nb"]!["items"] as Json[]).map((item) => (item as { key: string }).key)).toEqual(["a1"]);
  });

  it("offers Undo after a removal, which brings the item back with every language's text in one write", async () => {
    const world = matchedWorld();
    const fake = await open(world);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    const dialog = await screen.findByRole("alertdialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect((world.fields["nb"]!["items"] as unknown[]).length).toBe(1));
    const toast = await screen.findByTestId("toast");
    expect(toast.textContent).toContain("Tickets removed.");
    const before = writes(fake).length;
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => {
      const nb = world.fields["nb"]!["items"] as { key: string; fields: { text?: string } }[];
      expect(nb.find((item) => item.key === "a2")?.fields.text).toBe("Billetter");
    });
    expect(await screen.findByDisplayValue("Tickets")).toBeTruthy();
    const patch = writes(fake).slice(before).at(-1)!.body as { ops?: { op: string; path: string }[]; otherLocales?: unknown; restoreTexts?: { nb?: string | null } };
    expect(patch.ops).toContainEqual(expect.objectContaining({ op: "insert", path: "items" }));
    expect(patch.otherLocales).toBeUndefined();
    expect(typeof patch.restoreTexts?.nb).toBe("string");
  });

  it("keeps text typed in another item after a removal when the toast's Undo puts the item back", async () => {
    const world = matchedWorld();
    const fake = await open(world);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect((world.fields["nb"]!["items"] as unknown[]).length).toBe(1));
    const first = screen.getByDisplayValue("Passport");
    fireEvent.change(first, { target: { value: "Passport later" } });
    fireEvent.blur(first);
    await waitFor(() => {
      const en = world.fields["en"]!["items"] as { key: string; fields: { text?: string } }[];
      expect(en.find((item) => item.key === "a1")?.fields.text).toBe("Passport later");
    });
    fireEvent.click(within(screen.getByTestId("toast")).getByRole("button", { name: "Undo" }));
    await waitFor(() => {
      const en = world.fields["en"]!["items"] as { key: string; fields: { text?: string } }[];
      expect(en.find((item) => item.key === "a2")?.fields.text).toBe("Tickets");
      expect(en.find((item) => item.key === "a1")?.fields.text).toBe("Passport later");
    });
    const nb = world.fields["nb"]!["items"] as { key: string; fields: { text?: string } }[];
    expect(nb.find((item) => item.key === "a2")?.fields.text).toBe("Billetter");
    expect(nb.find((item) => item.key === "a1")?.fields.text).toBe("Pass");
    expect(writes(fake).some((call) => ((call.body as { ops?: { op: string }[] }).ops ?? []).some((op) => op.op === "remove"))).toBe(true);
  });

  it("takes an unsent removal back locally when the toast's Undo is clicked", async () => {
    const world = matchedWorld();
    const fake = await open(world);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    const toast = await screen.findByTestId("toast");
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(screen.getByDisplayValue("Tickets")).toBeTruthy());
    expect((world.fields["nb"]!["items"] as unknown[]).length).toBe(2);
    expect(writes(fake).some((call) => ((call.body as { ops?: { op: string }[] }).ops ?? []).some((op) => op.op === "remove"))).toBe(false);
  });

  it("ends the toast's Undo tracking when the toast is closed", async () => {
    const world = matchedWorld();
    const fake = await open(world);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect((world.fields["nb"]!["items"] as unknown[]).length).toBe(1));
    const toast = await screen.findByTestId("toast");
    fireEvent.click(within(toast).getByRole("button", { name: "Close" }));
    await waitFor(() => expect(screen.queryByTestId("toast")).toBeNull());
    const before = writes(fake).length;
    const first = screen.getByDisplayValue("Passport");
    fireEvent.change(first, { target: { value: "Passport later" } });
    fireEvent.blur(first);
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(before));
    expect((writes(fake).at(-1)!.body as { restoreTexts?: unknown }).restoreTexts).toBeUndefined();
  });

  it("says which language came back without its text when its version is gone", async () => {
    const world = matchedWorld({
      undoWarnings: [{ code: "textsNotRestored", path: "/fields/items", message: "The version is gone.", locales: ["nb"] }],
    });
    await open(world);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect((world.fields["nb"]!["items"] as unknown[]).length).toBe(1));
    fireEvent.click(within(await screen.findByTestId("toast")).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(screen.getByTestId("toast").textContent).toContain("The item is back without its text in Norwegian Bokmål."));
    expect(screen.getByTestId("toast").textContent).not.toContain("Undo");
  });

  it("restores the other language's text from the result even when it couldn't be read before the removal", async () => {
    const world = matchedWorld();
    const fake = await open(world, "en", (call) =>
      call.method === "GET" && pathOf(call) === `${BASE}/entries/${ID}` && queryOf(call).get("locale") === "nb"
        ? problem(500, "internal", "internal", "It broke.", "Try again.")
        : undefined);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect((world.fields["nb"]!["items"] as unknown[]).length).toBe(1));
    fireEvent.click(within(await screen.findByTestId("toast")).getByRole("button", { name: "Undo" }));
    await waitFor(() => {
      const nb = world.fields["nb"]!["items"] as { key: string; fields: { text?: string } }[];
      expect(nb.find((item) => item.key === "a2")?.fields.text).toBe("Billetter");
    });
    const patch = writes(fake).at(-1)!.body as { restoreTexts?: { nb?: string | null } };
    expect(typeof patch.restoreTexts?.nb).toBe("string");
  });

  it("takes a removal whose write answered 503 back when the toast's Undo is clicked", async () => {
    const world = matchedWorld();
    let failed = false;
    const fake = await open(world, "en", (call) => {
      const body = (call.body ?? {}) as { ops?: { op: string }[] };
      if (call.method === "PATCH" && body.ops?.some((op) => op.op === "remove") && !failed) {
        failed = true;
        return problem(503, "unavailable", "unavailable", "Try again.", "Try again.");
      }
      return undefined;
    });
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect(failed).toBe(true));
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("unsaved"));
    const toast = await screen.findByTestId("toast");
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(screen.getByDisplayValue("Tickets")).toBeTruthy());
    expect((world.fields["en"]!["items"] as unknown[]).length).toBe(2);
    expect(writes(fake).filter((call) => ((call.body as { ops?: { op: string }[] }).ops ?? []).some((op) => op.op === "remove"))).toHaveLength(1);
    expect(screen.queryByTestId("toast")).toBeNull();
  });

  it("says Undo failed and keeps the toast open when the write cannot be reached", async () => {
    const world = matchedWorld();
    let attempts = 0;
    await open(world, "en", (call) => {
      const body = (call.body ?? {}) as { ops?: { op: string }[] };
      if (call.method === "PATCH" && body.ops?.some((op) => op.op === "remove")) {
        attempts++;
        throw new TypeError("Failed to fetch");
      }
      return undefined;
    });
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect(attempts).toBe(1));
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("unsaved"));
    fireEvent.click(within(await screen.findByTestId("toast")).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(attempts).toBe(2));
    await waitFor(() => expect(screen.getByTestId("toast").textContent).toContain("The removal couldn't be undone. Try again."));
    expect(within(screen.getByTestId("toast")).getByRole("button", { name: "Undo" })).toBeTruthy();
  });

  it("retries an unanswered removal write idempotently and then undoes it", async () => {
    const world = matchedWorld();
    const core = matchedHost(world);
    let lost: { key: string; answer: Awaited<ReturnType<typeof core>> } | null = null;
    const handler = async (call: Parameters<typeof core>[0]) => {
      if (lost !== null && call.method === "PATCH" && call.idempotencyKey === lost.key) {
        const answer = lost.answer;
        lost = null;
        return answer;
      }
      const answer = await core(call);
      const body = (call.body ?? {}) as { ops?: { op: string }[] };
      if (call.method === "PATCH" && body.ops?.some((op) => op.op === "remove") && lost === null) {
        lost = { key: call.idempotencyKey ?? "", answer };
        throw new TypeError("Failed to fetch");
      }
      return answer;
    };
    const fake = fakeHost(handler);
    renderAt(`/admin/entries/${ID}?locale=en`, fake);
    await screen.findByTestId("entry-editor");
    await waitFor(() => expect(screen.getAllByRole("textbox", { name: /Text|Tekst/ }).length).toBeGreaterThan(0));
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    await waitFor(() => expect(lost).not.toBeNull());
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("unsaved"));
    fireEvent.click(within(await screen.findByTestId("toast")).getByRole("button", { name: "Undo" }));
    await waitFor(() => {
      const nb = world.fields["nb"]!["items"] as { key: string; fields: { text?: string } }[];
      expect(nb.find((item) => item.key === "a2")?.fields.text).toBe("Billetter");
    });
    expect(await screen.findByDisplayValue("Tickets")).toBeTruthy();
    expect(lost).toBeNull();
  });

  it("hides textsLost from its own removal but shows textsLost from another field in the same write", async () => {
    const world = matchedWorld({
      locales: ["en", "nb"],
      writeWarnings: [
        { code: "textsLost", path: "/fields/items", message: "items lost", locales: ["en"] },
        { code: "textsLost", path: "/fields/items", message: "items lost", locales: ["nb"] },
        { code: "textsLost", path: "/fields/title", message: "title lost", locales: ["sv"] },
      ],
    });
    await open(world);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    fireEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", { name: "Remove from every language" }));
    const notice = await screen.findByTestId("matched-warnings");
    expect(notice.textContent).toContain("Some of the content in Swedish is replaced or removed");
    expect(notice.textContent).not.toContain("English");
    expect(notice.textContent).not.toContain("Norwegian Bokmål");
  });

  it("removes without asking when the item has no text of its own in another language", async () => {
    const world = matchedWorld();
    const en = world.fields["en"]!;
    const nb = world.fields["nb"]!;
    en["items"] = [...(en["items"] as Json[]), { key: "a3", type: "checklistItem", sys: { ref: null }, fields: { text: "Insurance", shortName: "insurance" } }];
    nb["items"] = [...(nb["items"] as Json[]), { key: "a3", type: "checklistItem", sys: { ref: null }, fields: { text: null, shortName: "insurance" } }];
    const fake = await open(world);
    fireEvent.click(within(cardOf("Insurance")).getByRole("button", { name: /^Remove / }));
    expect(screen.queryByRole("alertdialog")).toBeNull();
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    expect((writes(fake)[0]!.body as { ops?: { op: string }[] }).ops).toContainEqual(expect.objectContaining({ op: "remove" }));
  });

  it("asks before a removal while the browser is offline, from what was read", async () => {
    await open(matchedWorld());
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("saved"));
    onlineManager.setOnline(false);
    try {
      fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
      expect(await screen.findByRole("alertdialog")).toBeTruthy();
    } finally {
      onlineManager.setOnline(true);
    }
  });

  it("asks before a removal when another language can't be read", async () => {
    await open(matchedWorld(), "en", (call) => (call.method === "GET" && pathOf(call) === `${BASE}/entries/${ID}` && queryOf(call).get("locale") === "nb" ? problem(500, "internal", "internal", "It broke.", "Try again.") : undefined));
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    expect((await screen.findByRole("alertdialog")).textContent).toContain("Norwegian Bokmål");
  });

  it("names every other language that has text in the item when there are three", async () => {
    const world = matchedWorld({ locales: ["en", "nb", "sv"] });
    await open(world);
    fireEvent.click(within(cardOf("Passport")).getByRole("button", { name: /^Remove / }));
    const dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByTestId("matched-remove-question").textContent).toContain("Norwegian Bokmål and Swedish");
  });

  it("asks in a dialog the keyboard can leave with Escape, keeping the item", async () => {
    const world = matchedWorld();
    const fake = await open(world);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    const dialog = await screen.findByRole("alertdialog");
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("alertdialog")).toBeNull());
    expect(writes(fake)).toEqual([]);
    expect(cardOf("Tickets")).toBeTruthy();
  });
});

describe("warnings about other languages", () => {
  it("shows the core's languagesEntered and textsLost warnings in plain words with the languages' names", async () => {
    const world = matchedWorld({
      locales: ["en", "nb"],
      writeWarnings: [
        { code: "languagesEntered", path: null, message: "The shared drafts of 'nb' entered the changeset", locales: ["nb"] },
        { code: "textsLost", path: "/fields/items", message: "Carrying the changeset's matched list replaced the shared value", locales: ["sv"] },
      ],
    });
    await open(world, "en");
    fireEvent.click(await screen.findByRole("button", { name: /Add Item/ }));
    const notice = await screen.findByTestId("matched-warnings");
    expect(notice.textContent).toContain("The request also gets the drafts in Norwegian Bokmål.");
    expect(notice.textContent).toContain("Some of the content in Swedish is replaced or removed");
  });

  it("shows the textsKept warning in Norwegian with the language's name", async () => {
    const world = matchedWorld({
      locales: ["en", "nb"],
      writeWarnings: [{ code: "textsKept", path: "/fields/items", message: "Later changes in 'nb' were kept.", locales: ["nb"] }],
    });
    await open(world, "en", undefined, { browserLanguages: ["nb-NO"] });
    const first = screen.getByDisplayValue("Passport");
    fireEvent.change(first, { target: { value: "Passport endret" } });
    fireEvent.blur(first);
    const notice = await screen.findByTestId("matched-warnings");
    expect(notice.textContent).toContain("Endringer gjort senere på Norsk bokmål ble beholdt.");
    expect(notice.textContent).not.toContain("Later changes");
  });
});

describe("texts that need translating", () => {
  it("shows the original language's text as a hint beside an empty field of a new item, tied to it for screen readers", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["nb"] });
    await open(world, "nb");
    const hints = await screen.findAllByTestId("matched-hint");
    expect(hints.map((h) => h.textContent)).toContain("In English: Tickets");
    const input = screen.getAllByRole("textbox", { name: "Text" }).find((el) => (el as HTMLInputElement).value === "")!;
    expect(input.getAttribute("aria-describedby")?.split(" ").some((id) => document.getElementById(id)?.textContent === "In English: Tickets")).toBe(true);
    expect(screen.getByDisplayValue("Pass")).toBeTruthy();
  });

  it("marks the language that lacks texts in the language switcher, in words a screen reader hears, and marks no language when it has only one", async () => {
    const world = matchedWorld({ locales: ["en", "nb", "sv"], missing: ["nb", "sv"] });
    const fake = await open(world, "en");
    await waitFor(() => expect(validates(fake).length).toBeGreaterThan(0));
    fireEvent.click(await screen.findByTestId("locale-switcher"));
    const menu = await screen.findByRole("menu");
    expect(within(menu).getByTestId("locale-missing-nb").textContent).toBe("1 missing text");
    expect(within(menu).getByTestId("locale-missing-sv").textContent).toBe("1 missing text");
    expect(within(menu).queryByTestId("locale-missing-en")).toBeNull();
    expect(within(menu).getByRole("menuitem", { name: /Norwegian Bokmål.*1 missing text/ })).toBeTruthy();
    expect(within(menu).getByRole("menuitem", { name: /Swedish.*1 missing text/ })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    cleanup();
    sessionStorage.clear();
    const single = matchedWorld({ locales: ["en"], missing: ["en"] });
    const one = await open(single, "en");
    await waitFor(() => expect(screen.getByTestId("locale-switcher")).toBeTruthy());
    expect(validates(one)).toHaveLength(0);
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
  it("can edit the texts, but add, move and remove are disabled with the reason, and invariant item fields are read-only", async () => {
    const world = matchedWorld({ rights: { variant: ["content.write", "content.publish"], invariant: [] } });
    const fake = await open(world);
    await waitFor(() => expect(screen.getByTestId("matched-limit")).toBeTruthy());
    const limit = screen.getByTestId("matched-limit");
    expect(limit.textContent).toContain("Your permissions don't cover that");
    const add = screen.getByRole("button", { name: /Add Item/ }) as HTMLButtonElement;
    expect(add.disabled).toBe(true);
    expect(add.getAttribute("aria-describedby")).toBe(limit.id);
    expect(within(cardOf("Tickets")).getByRole("button", { name: /up$/ })).toHaveProperty("disabled", true);
    expect(within(cardOf("Tickets")).getByRole("button", { name: /down$/ })).toHaveProperty("disabled", true);
    expect(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / })).toHaveProperty("disabled", true);
    expect(within(cardOf("Tickets")).getByRole("button", { name: /^More for / })).toHaveProperty("disabled", true);
    expect(screen.getByDisplayValue("Tickets")).toHaveProperty("readOnly", false);
    // The invariant short name is read-only with the reason, and says so on its row.
    const invariant = screen.getByDisplayValue("second");
    expect(invariant).toHaveProperty("readOnly", true);
    expect(invariant.closest("[data-path]")?.textContent).toContain("your permissions cover only some of them");
    expect(writes(fake)).toEqual([]);
    expect(await axeViolations()).toEqual([]);
  });
});

describe("publishing some languages", () => {
  const languageBox = (dialog: HTMLElement, language: string) => within(dialog).getByTestId(`publish-language-${language}`).querySelector("input") as HTMLInputElement;

  it("ticks the ready language, names and explains the one left out with a link to its field, and publishes only the chosen one", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["nb"] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    await waitFor(() => expect(languageBox(dialog, "en").checked).toBe(true));
    const nb = languageBox(dialog, "nb");
    expect(nb.checked).toBe(false);
    expect(nb.disabled).toBe(true);
    const why = within(dialog).getByTestId("publish-language-left-out-nb");
    expect(why.textContent).toBe("1 text is missing");
    expect(nb.getAttribute("aria-describedby")!.split(" ")).toContain(why.id);
    expect(within(why).getByRole("link").getAttribute("href")).toBe(`/admin/entries/${ID}?locale=nb&field=items`);
    // The languages are shown once: the list's heading, not the facts box above it.
    expect(within(dialog).getAllByText("Languages")).toHaveLength(1);
    // Each language was asked by itself, and the publish dry run names only the ready one.
    await waitFor(() => expect(publishCalls(fake).filter((c) => c.body !== null && (c.body as { with?: string[] }).with !== undefined).at(-1)!.body).toEqual({ with: [], locales: ["en"] }));
    expect(publishCalls(fake).map((c) => (c.body as { locales?: string[] }).locales).filter((l) => l !== undefined)).toEqual(expect.arrayContaining([["en"], ["nb"]]));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("publish-confirm"));
    await waitFor(() => expect(realPublish(fake)).toHaveLength(1));
    expect(realPublish(fake)[0]!.body).toEqual({ with: [], locales: ["en"] });
    expect((await screen.findByTestId("toast")).textContent).toContain("English is published. Norwegian Bokmål is still a draft.");
  });

  it("with three languages, ticks only the open one, leaves out the incomplete one and sends the ones chosen", async () => {
    const world = matchedWorld({ locales: ["en", "nb", "sv"], missing: ["nb"] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    await waitFor(() => expect(languageBox(dialog, "en").checked).toBe(true));
    expect(languageBox(dialog, "nb").checked).toBe(false);
    expect(languageBox(dialog, "sv").checked).toBe(false);
    expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toBe("1 text is missing");
    expect(within(dialog).queryByTestId("publish-language-left-out-sv")).toBeNull();
    fireEvent.click(languageBox(dialog, "sv"));
    await waitFor(() => expect(publishCalls(fake).filter((c) => (c.body as { with?: string[] }).with !== undefined).at(-1)!.body).toEqual({ with: [], locales: ["en", "sv"] }));
    await waitFor(() => expect(within(dialog).getByTestId("publish-confirm").textContent).toBe("Publish 2 languages"));
    fireEvent.click(within(dialog).getByTestId("publish-confirm"));
    await waitFor(() => expect(realPublish(fake)).toHaveLength(1));
    expect(realPublish(fake)[0]!.body).toEqual({ with: [], locales: ["en", "sv"] });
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

  it("keeps the opened entry first when it is ticked again, so its language choice stays and it leads the call", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["nb"], others: [{ id: OTHER, title: "Second checklist" }] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    // Tick another entry, untick the opened one, then tick it again: it is now last in the Set.
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: "Second checklist" }));
    await waitFor(() => expect(within(dialog).getByRole("checkbox", { name: "Packing list" })).toBeTruthy());
    fireEvent.click(within(dialog).getByRole("checkbox", { name: "Packing list" }));
    fireEvent.click(within(dialog).getByRole("checkbox", { name: "Packing list" }));
    await waitFor(() => expect(languageBox(dialog, "en").checked).toBe(true));
    await waitFor(() => expect(publishCalls(fake).filter((c) => pathOf(c) === `${BASE}/entries/${ID}/publish`).at(-1)!.body).toEqual({ with: [OTHER], locales: ["en"] }));
  });

  it("sends the other ticked entries with each language's check", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["nb"], others: [{ id: OTHER, title: "Second checklist" }] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: "Second checklist" }));
    await waitFor(() => {
      const probes = publishCalls(fake).filter((c) => (c.body as { with?: string[] }).with?.includes(OTHER));
      expect(probes.length).toBeGreaterThanOrEqual(2);
      expect(probes.some((c) => (c.body as { locales?: string[] }).locales?.includes("en"))).toBe(true);
      expect(probes.some((c) => (c.body as { locales?: string[] }).locales?.includes("nb"))).toBe(true);
    });
  });

  it("names the core's reason when a language is left out for permission or a reference that isn't live", async () => {
    const world = matchedWorld({ locales: ["en", "nb"] });
    await open(world, "en", (call) => {
      if (pathOf(call) === `${BASE}/entries/${ID}/publish` && isDry(call) && JSON.stringify(call.body).includes('"nb"')) {
        return problem(403, "refused", "missingPermission", "You may not publish this.", "Ask for the right.");
      }
      return undefined;
    });
    fireEvent.click(await screen.findByTestId("editor-publish"));
    let dialog = await screen.findByTestId("publish-entry");
    await waitFor(() => expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toBe("You don't have permission to publish it."));
    cleanup();
    sessionStorage.clear();
    await open(world, "en", (call) => {
      if (pathOf(call) === `${BASE}/entries/${ID}/publish` && isDry(call) && JSON.stringify(call.body).includes('"nb"')) {
        return problem(422, "validation", "requiredRefNotLive", "The entry can't be published", "Publish the entry it refers to first.", {
          errors: [{ pointer: "/fields/items/0/fields/shortName", code: "requiredRefNotLive", message: "It isn't live.", entry: ID, locale: "nb" }],
        });
      }
      return undefined;
    });
    fireEvent.click(await screen.findByTestId("editor-publish"));
    dialog = await screen.findByTestId("publish-entry");
    const why = await within(dialog).findByTestId("publish-language-left-out-nb");
    expect(why.textContent).toBe("It refers to an entry that isn't live yet.");
    expect(within(why).getByRole("link").getAttribute("href")).toBe(`/admin/entries/${ID}?locale=nb&field=items`);
  });

  it("says when no language is ready, and still offers asking for approval or scheduling the whole entry", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["en", "nb"] });
    await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await waitFor(() => expect(within(dialog).getByTestId("publish-languages-none").textContent).toBe("No language is ready to publish yet."));
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(true);
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-ask").disabled).toBe(false);
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-schedule").disabled).toBe(false);
  });

  it("shows no language ticks when asking for approval or scheduling, and says every language goes along", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], missing: ["nb"] });
    await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    fireEvent.click(await within(dialog).findByTestId("publish-ask"));
    await waitFor(() => expect(within(dialog).getByTestId("publish-languages-all").textContent).toContain("Every language with a draft goes along"));
    expect(within(dialog).queryByTestId("publish-languages")).toBeNull();
    fireEvent.click(within(dialog).getByTestId("publish-back"));
    await within(dialog).findByTestId("publish-languages");
    fireEvent.click(await within(dialog).findByTestId("publish-schedule"));
    await waitFor(() => expect(within(dialog).getByTestId("publish-languages-all").textContent).toContain("Every language with a draft goes along"));
    expect(within(dialog).queryByTestId("publish-languages")).toBeNull();
  });

  it("asks for approval and schedules the whole entry when no language is ready, never with an empty locales", async () => {
    for (const goal of ["ask", "schedule"] as const) {
      cleanup();
      sessionStorage.clear();
      const world = matchedWorld({ locales: ["en", "nb"], missing: ["en", "nb"] });
      const fake = await open(world, "en");
      fireEvent.click(await screen.findByTestId("editor-publish"));
      const dialog = await screen.findByTestId("publish-entry");
      await waitFor(() => expect(within(dialog).getByTestId("publish-languages-none")).toBeTruthy());
      expect(fake.calls.some((c) => pathOf(c).endsWith("/publish") && isDry(c) && Array.isArray((c.body as { locales?: unknown }).locales) && (c.body as { locales: unknown[] }).locales.length === 0)).toBe(false);
      if (goal === "ask") {
        fireEvent.click(await within(dialog).findByTestId("publish-ask"));
        await waitFor(() => expect(within(dialog).getByTestId("publish-languages-all")).toBeTruthy());
        expect(within(dialog).queryByTestId("publish-languages")).toBeNull();
        fireEvent.click(within(dialog).getByTestId("publish-request-confirm"));
      } else {
        fireEvent.click(await within(dialog).findByTestId("publish-schedule"));
        await waitFor(() => expect(within(dialog).getByTestId("publish-languages-all")).toBeTruthy());
        expect(within(dialog).queryByTestId("publish-languages")).toBeNull();
        fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2027-03-01" } });
        fireEvent.change(within(dialog).getByTestId("schedule-time"), { target: { value: "09:30" } });
        await waitFor(() => expect(within(dialog).getByTestId<HTMLButtonElement>("publish-schedule-confirm").disabled).toBe(false));
        fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
      }
      await waitFor(() => expect(fake.calls.some((c) => c.method === "POST" && pathOf(c) === `${BASE}/changesets/cs1/entries` && (c.body as { entry?: string }).entry === ID)).toBe(true));
      expect(fake.calls.some((c) => c.method === "POST" && pathOf(c) === `${BASE}/changesets/cs1/entries` && (c.body as { move?: boolean }).move === true)).toBe(true);
    }
  });

  it("shows the languages that came along before moving the entry into a request", async () => {
    const world = matchedWorld({
      locales: ["en", "nb"],
      addEntryWarnings: [{ code: "languagesEntered", path: null, message: "The shared drafts of 'nb' entered the changeset", locales: ["nb"] }],
    });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    fireEvent.click(await within(dialog).findByTestId("publish-ask"));
    fireEvent.click(await within(dialog).findByTestId("publish-request-confirm"));
    const notice = await within(dialog).findByTestId("publish-request-languages");
    expect(notice.textContent).toContain("The request also gets the drafts in Norwegian Bokmål.");
    expect(within(dialog).getByTestId("publish-request-anyway").textContent).toBe("Move it and ask for approval");
    fireEvent.click(within(dialog).getByTestId("publish-request-anyway"));
    await waitFor(() => expect(fake.calls.some((c) => c.method === "POST" && pathOf(c) === `${BASE}/changesets/cs1/entries` && (c.body as { move?: boolean }).move === true && c.confirmToken === "ct_add")).toBe(true));
  });

  it("keeps a language refused only for a required reference in the final dry run, and offers to tick it", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], others: [{ id: OTHER, title: "Second checklist" }] });
    const fake = await open(world, "en", (call) => {
      if (pathOf(call) !== `${BASE}/entries/${ID}/publish` || !isDry(call)) return undefined;
      const body = call.body as { locales?: string[]; with?: string[] };
      if (Array.isArray(body.with) && body.with.includes(OTHER)) return undefined;
      const locale = body.locales?.[0] ?? "en";
      return problem(422, "validation", "requiredRefNotLive", "The entry can't be published", "Publish the one it refers to.", {
        errors: [{ pointer: "/fields/items/0/fields/shortName", code: "requiredRefNotLive", message: "It isn't live.", entry: ID, locale, target: OTHER }],
      });
    });
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    expect(await within(dialog).findByTestId("publish-tick-with")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("publish-languages-ready"));
    await waitFor(() => expect(publishCalls(fake).some((c) => ((c.body as { locales?: string[] }).locales ?? []).length === 2)).toBe(true));
    const mainDry = publishCalls(fake).filter((c) => ((c.body as { locales?: string[] }).locales ?? []).length === 2);
    expect(mainDry.length).toBeGreaterThan(0);
    expect((mainDry[0]!.body as { locales: string[] }).locales).toEqual(["en", "nb"]);
    const withOther = publishCalls(fake).filter((c) => ((c.body as { with?: string[] }).with ?? []).includes(OTHER));
    expect(withOther.length).toBeGreaterThan(0);
    await waitFor(() => expect((publishCalls(fake).filter((c) => ((c.body as { with?: string[] }).with ?? []).includes(OTHER)).at(-1)!.body as { locales?: string[] }).locales).toEqual(["en", "nb"]));
  });

  it("doesn't make this entry's languages unready for another entry's error", async () => {
    const world = matchedWorld({ locales: ["en", "nb"], others: [{ id: OTHER, title: "Second checklist" }] });
    const fake = await open(world, "en", (call) => {
      if (pathOf(call) === `${BASE}/entries/${ID}/publish` && isDry(call) && ((call.body as { with?: string[] }).with ?? []).includes(OTHER)) {
        return problem(422, "validation", "requiredMissing", "The entry can't be published", "Fill it in.", {
          errors: [{ pointer: "/fields/title", code: "requiredMissing", message: "Title is required to publish.", entry: OTHER, locale: "nb" }],
        });
      }
      return undefined;
    });
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await within(dialog).findByTestId("publish-languages");
    fireEvent.click(await within(dialog).findByRole("checkbox", { name: "Second checklist" }));
    await waitFor(() => {
      expect(languageBox(dialog, "en").disabled).toBe(false);
      expect(languageBox(dialog, "en").checked).toBe(true);
      expect(languageBox(dialog, "nb").disabled).toBe(false);
    });
    void fake;
  });

  it("says No changes beside a language that is ready but has nothing to publish, and doesn't tick it", async () => {
    const world = matchedWorld({ locales: ["en", "nb"] });
    await open(world, "en", (call) => {
      if (pathOf(call) === `${BASE}/entries/${ID}/publish` && isDry(call) && JSON.stringify(call.body).includes('"nb"') && ((call.body as { locales?: string[] }).locales ?? []).join() === "nb") {
        return {
          status: 200,
          body: {
            entry: null,
            draft: null,
            changes: [],
            sideEffects: [],
            warnings: [{ code: "nothingToPublish", path: null, message: "Nothing to publish.", count: null, entries: null }],
            links: { preview: null, admin: null, live: null },
            undo: null,
            unchanged: true,
            dryRun: true,
          },
        };
      }
      return undefined;
    });
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await waitFor(() => expect(within(dialog).getByTestId("publish-language-left-out-nb").textContent).toBe("No changes"));
    expect(languageBox(dialog, "nb").disabled).toBe(true);
    expect(languageBox(dialog, "nb").checked).toBe(false);
    expect(languageBox(dialog, "en").checked).toBe(true);
  });

  it("lets someone limited to a language change items when the core's rights say so", async () => {
    const world = matchedWorld({ locales: ["en"], rights: { variant: ["content.write", "content.publish"], invariant: [], matchedItems: true } });
    await open(world, "en");
    await waitFor(() => expect(screen.getByRole("button", { name: /Add Item/ })).toHaveProperty("disabled", false));
    expect(screen.queryByTestId("matched-limit")).toBeNull();
    expect(screen.getByDisplayValue("Passport")).toHaveProperty("readOnly", false);
  });

  it("on a phone's width, the list and its removal question stay usable", async () => {
    sizeWindow(390, 844);
    const world = matchedWorld();
    await open(world);
    expect(screen.getAllByRole("textbox", { name: /Text/ })).toHaveLength(2);
    fireEvent.click(within(cardOf("Tickets")).getByRole("button", { name: /^Remove / }));
    const dialog = await screen.findByRole("alertdialog");
    expect(within(dialog).getByTestId("matched-remove-question")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("reading other languages again and request counts", () => {
  it("reads each other language once and validates once on opening, and once more each after a save, waiting for typing to pause", async () => {
    const world = matchedWorld({ locales: ["en", "nb", "sv"] });
    const fake = await open(world, "en");
    await waitFor(() => expect(validates(fake)).toHaveLength(1), { timeout: 5000 });
    expect([entryReads(fake, "nb").length, entryReads(fake, "sv").length]).toEqual([1, 1]);
    // Typing waits: no validation before the save and its pause.
    const first = screen.getAllByRole("textbox", { name: "Text" })[0]!;
    fireEvent.change(first, { target: { value: "Changed" } });
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(validates(fake)).toHaveLength(1);
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    await waitFor(() => expect(validates(fake)).toHaveLength(2), { timeout: 5000 });
    expect([entryReads(fake, "nb").length, entryReads(fake, "sv").length]).toEqual([2, 2]);
  });

  it("sends no validation for a type without matched lists, and at most one read per other language", async () => {
    const base = editorHost();
    const fake = fakeHost((call) => {
      if (call.method === "PATCH" && pathOf(call) === `${BASE}/entries/${libraryIds.gardenTalk}`) {
        const read = base({ ...call, method: "GET", body: null });
        if (read !== undefined && "body" in read && read.body !== undefined) return { status: 200, body: { entry: read.body, warnings: [] } };
      }
      return base(call);
    });
    renderAt(`/admin/entries/${libraryIds.gardenTalk}?locale=en&mode=edit`, fake);
    await screen.findByRole("textbox", { name: "Title" });
    await new Promise((resolve) => setTimeout(resolve, 1200));
    expect(fake.calls.filter((c) => pathOf(c).endsWith("/validate"))).toHaveLength(0);
    expect(fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/${libraryIds.gardenTalk}` && queryOf(c).get("locale") === "nb")).toHaveLength(1);
    const heading = screen.getByRole("textbox", { name: "Title" });
    fireEvent.change(heading, { target: { value: "Changed" } });
    fireEvent.blur(heading);
    await waitFor(() => expect(fake.calls.some((c) => c.method === "PATCH")).toBe(true));
    await new Promise((resolve) => setTimeout(resolve, 1200));
    expect(fake.calls.filter((c) => pathOf(c).endsWith("/validate"))).toHaveLength(0);
    expect(fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/${libraryIds.gardenTalk}` && queryOf(c).get("locale") === "nb")).toHaveLength(2);
  });

  it("reloads a preview that shows another language when a write changed it", async () => {
    const world = matchedWorld({ page: true });
    const fake = fakeHost(matchedHost(world));
    renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, fake, { previewUrl: "https://www.example.com/__aronia/preview?path=/#token={token}" });
    const frame = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    act(() => receiveLanguagesChanged({ entry: ID, changeset: null, locales: ["en"] }));
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(frame));
  });

  it("waits for an edit open on the page to end and save before reloading the preview", async () => {
    keepDrawer("fields");
    const world = matchedWorld({ page: true });
    const fake = fakeHost(matchedHost(world));
    renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, fake, { previewUrl: "https://www.example.com/__aronia/preview?path=/#token={token}" });
    const frame = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    const siteWindow = { postMessage: vi.fn() };
    Object.defineProperty(frame, "contentWindow", { configurable: true, get: () => siteWindow });
    const fromSite = (data: { [key: string]: unknown }) => {
      if (data.type === "aronia:edit") frame.focus();
      window.dispatchEvent(
        new MessageEvent("message", {
          data: { version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", ...data },
          origin: "https://www.example.com",
          source: siteWindow as unknown as Window,
        }),
      );
    };
    fromSite({ type: "aronia:ready", path: "/checklists/checklist-en", features: ["stega", "patch", "edit", "point"] });
    await waitFor(() => expect(siteWindow.postMessage).toHaveBeenCalled());
    fromSite({ type: "aronia:edit", path: "title", value: "Packing list", phase: "start" });
    await waitFor(() => expect(document.querySelector('[data-path="title"][data-on-page]')).toBeTruthy());
    act(() => receiveLanguagesChanged({ entry: ID, changeset: null, locales: ["en"] }));
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(screen.getByTestId("preview-frame")).toBe(frame);
    fromSite({ type: "aronia:edit", path: "title", value: "Packing list typed", phase: "commit" });
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(frame), { timeout: 7000 });
  });

  it("a tab showing another language reads the entry again when told a write changed it", async () => {
    const world = matchedWorld();
    await open(world, "nb");
    expect((screen.getByDisplayValue("Pass") as HTMLInputElement).value).toBe("Pass");
    const items = world.fields["nb"]!["items"] as Json[];
    (items[0] as { fields: { text: string } }).fields.text = "Endret navn";
    world.revision += 1;
    act(() => receiveLanguagesChanged({ entry: ID, changeset: null, locales: ["nb"] }));
    await waitFor(() => expect((screen.getByDisplayValue("Endret navn") as HTMLInputElement).value).toBe("Endret navn"));
  });

  it("the page reads the other language again after a write that carried an item there", async () => {
    const world = matchedWorld();
    const fake = await open(world, "en");
    await waitFor(() => expect(entryReads(fake, "nb").length).toBeGreaterThan(0));
    const before = entryReads(fake, "nb").length;
    fireEvent.click(screen.getByRole("button", { name: /Add Item/ }));
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    await waitFor(() => expect(entryReads(fake, "nb").length).toBeGreaterThan(before));
  });

  it("waits for typing to be saved before reloading a preview when another tab's message arrives", async () => {
    keepDrawer("fields");
    const world = matchedWorld({ page: true });
    const fake = fakeHost(matchedHost(world));
    renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, fake, { previewUrl: "https://www.example.com/__aronia/preview?path=/#token={token}" });
    const frame = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    const first = screen.getAllByRole("textbox", { name: "Text" })[0]!;
    fireEvent.change(first, { target: { value: "Typing while the message comes" } });
    act(() => receiveLanguagesChanged({ entry: ID, changeset: null, locales: ["en"] }));
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(screen.getByTestId("preview-frame")).toBe(frame);
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(frame), { timeout: 6000 });
  });

  it("shows the original's text in a new item after switching to the other language", async () => {
    const world = matchedWorld({ locales: ["en", "nb"] });
    const fake = await open(world, "en");
    fireEvent.click(await screen.findByRole("button", { name: /Add Item/ }));
    const texts = screen.getAllByRole("textbox", { name: "Text" });
    fireEvent.change(texts[2]!, { target: { value: "Insurance" } });
    fireEvent.blur(texts[2]!);
    await waitFor(() => expect(writes(fake).length).toBeGreaterThan(0));
    expect((world.fields["nb"]!["items"] as Json[]).length).toBe(3);
    cleanup();
    sessionStorage.clear();
    await open(world, "nb");
    await waitFor(() => expect(screen.getAllByTestId("matched-hint").some((h) => h.textContent === "In English: Insurance")).toBe(true));
  });
});
