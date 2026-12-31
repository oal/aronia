// What an open form does as the live stream says that something happened to its entry (docs/spec/13-admin.md#live-updates).
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import { afterEach, describe, expect, it, vi } from "vitest";
import { axeViolations, problem, servicesFor, type Answer, type Call, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { BASE, ingrid, PAGE, pathOf, Shared, type Person } from "./sharedHost.js";
import { memoryRouter } from "../src/router.js";

const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

const isRead = (call: Call) => call.method === "GET" && pathOf(call) === `${BASE}/entries/${PAGE}`;

async function start(site: Shared) {
  const fake = site.host(ingrid);
  render(
    <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
      <RouterProvider router={memoryRouter(`/admin/entries/${PAGE}`)} />
    </FakeAdmin>,
  );
  await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/live`)).toBe(true));
  return fake;
}

async function open(site = new Shared()) {
  const fake = await start(site);
  const summary = await screen.findByRole<HTMLTextAreaElement>("textbox", { name: "Summary" });
  await act(() => new Promise((r) => setTimeout(r, 50)));
  return { site, fake, summary, reads: () => fake.calls.filter(isRead).length };
}

const say = (site: Shared, type: string, at: { [key: string]: Json } = {}) => act(() => site.tell("change", { id: "e1", type, entry: PAGE, locale: null, fields: [], changeset: null, at: "2026-12-31T10:00:00Z", ...at }));

describe("an open form", () => {
  it("shows what a changeset published, though the form is in the shared draft", async () => {
    const { site, summary } = await open();
    const entry = site.entries[PAGE]!;
    entry.fields["summary"] = "Live from the changeset.";
    entry.revision = 9;
    say(site, "entry.published", { changeset: CS });
    await waitFor(() => expect(summary.value).toBe("Live from the changeset."), { timeout: 3000 });
    expect(summary.isConnected).toBe(true);
  });

  it("reads its entry again when a language is added", async () => {
    const { site, reads } = await open();
    const before = reads();
    say(site, "entry.variantCreated", { locale: "nb" });
    await waitFor(() => expect(reads()).toBeGreaterThan(before), { timeout: 3000 });
  });

  it.each([["reset", {}], ["ready", { changed: true }]])("stays in sight, with what is typed, while everything is read again after %s", async (name, data) => {
    const { site, summary, reads } = await open();
    const before = reads();
    let answer = () => {};
    site.slow = new Promise<void>((resolve) => (answer = resolve));
    act(() => site.tell(name, data));
    await waitFor(() => expect(reads()).toBeGreaterThan(before), { timeout: 3000 });
    expect(summary.closest("[hidden]")).toBeNull();
    expect(screen.getByTestId("editor-stage").getAttribute("aria-busy")).toBeNull();
    act(() => summary.focus());
    fireEvent.change(summary, { target: { value: "Typed meanwhile." } });
    answer();
    site.slow = null;
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("Typed meanwhile."), { timeout: 5000 });
    expect(summary.value).toBe("Typed meanwhile.");
  });
});

/** The entry can't be read until `back`. */
class Gone extends Shared {
  back = false;
  override answer(call: Call, who: Person): Answer {
    return isRead(call) && !this.back ? problem(403, "refused", "missingPermission", "You may not read this.", "Ask for the permission.") : super.answer(call, who);
  }
}

describe("a page whose entry couldn't be read", () => {
  it("opens it once something happened to it", async () => {
    const site = new Gone();
    await start(site);
    await screen.findByText("You may not read this.");
    site.back = true;
    say(site, "entry.restored");
    expect(await screen.findByRole("textbox", { name: "Summary" }, { timeout: 3000 })).toBeTruthy();
  });
});

describe("the notices over the bar", () => {
  it("are a named place the keyboard reaches where they scroll, and none where they don't", async () => {
    let height = 200;
    vi.spyOn(HTMLElement.prototype, "scrollHeight", "get").mockImplementation(function (this: HTMLElement) {
      return this.dataset["testid"] === "editor-strip" ? height : 0;
    });
    vi.spyOn(HTMLElement.prototype, "clientHeight", "get").mockReturnValue(100);
    await open();
    const strip = screen.getByRole("region", { name: "Notices" });
    expect(strip.tabIndex).toBe(0);
    expect(await axeViolations()).toEqual([]);
    height = 100;
    act(() => void strip.append(document.createElement("i")));
    await waitFor(() => expect(strip.hasAttribute("tabindex")).toBe(false));
    expect(strip.hasAttribute("role")).toBe(false);
  });
});
