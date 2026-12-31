// Two people in one form (docs/spec/13-admin.md#field-claims), on one simulated host: each has the fields they write in, and
// nobody else's words or fields are touched.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import { afterEach, describe, expect, it } from "vitest";
import { ADMIN_CLIENT, axeViolations, servicesFor, type Call } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { anna, BASE, ingrid, PAGE, pathOf, Shared } from "./sharedHost.js";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { ClaimKeeper } from "../src/editor/claims.js";
import { EditorSession } from "../src/editor/session.js";
import { pathOf as modelPathOf } from "../src/model/patch.js";
import { memoryRouter } from "../src/router.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

async function open(site: Shared, gone?: (call: Call) => boolean) {
  const fake = site.host(ingrid, gone);
  render(
    <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
      <RouterProvider router={memoryRouter(`/admin/entries/${PAGE}`)} />
    </FakeAdmin>,
  );
  const heading = await screen.findByRole<HTMLTextAreaElement>("textbox", { name: /^Heading/ });
  const summary = screen.getByRole<HTMLTextAreaElement>("textbox", { name: "Summary" });
  const asked = (end = "/leases") => fake.calls.filter((c) => pathOf(c).endsWith(end)).map((c) => (c.body as { field?: string }).field ?? null);
  // The stream is open, and the first reads are in.
  await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/live`)).toBe(true));
  await act(() => new Promise((r) => setTimeout(r, 50)));
  return { fake, heading, summary, asked };
}

const row = (field: string) => document.querySelector<HTMLElement>(`.form-field[data-path="${field}"]`)!;
const write = (field: HTMLElement, value: string) => {
  act(() => field.focus());
  fireEvent.change(field, { target: { value } });
};
const whose = (site: Shared, field: string) => site.claims[PAGE]?.[field]?.by.name ?? null;

describe("a field of the open form", () => {
  it("holds only the claimed field when one batch has changes in several fields", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    session.set("heading", "Ingrid's heading");
    session.set("summary", "Ingrid's summary");
    session.setClaimed(new Map([["heading", {
      actor: { kind: "user", id: anna.id, client: ADMIN_CLIENT },
      name: anna.name,
      locale: null,
      layer: null,
      field: "heading",
      since: "2026-11-29T09:00:00Z",
      expiresAt: "2099-12-01T10:00:00Z",
    }]]), null);
    await session.flush();
    expect(site.entries[PAGE]!.fields["summary"]).toBe("Ingrid's summary");
    expect(site.entries[PAGE]!.fields["heading"]).toBe("Hello");
    expect(session.heldAt().map((h) => modelPathOf(h.change))).toEqual(["heading"]);
    expect(session.heldAt().every((h) => h.refusal.reason === "draftLeased")).toBe(true);
    session.dispose();
  });

  it("is claimed at the first change, and given up once the person has left it and it is saved", async () => {
    const site = new Shared();
    const { heading, summary, asked } = await open(site);
    act(() => heading.focus());
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(asked()).toEqual([]);
    write(heading, "Hello there");
    await waitFor(() => expect(whose(site, "heading")).toBe("Ingrid Berg"));
    write(heading, "Hello there, all");
    await waitFor(() => expect(site.entries[PAGE]!.fields["heading"]).toBe("Hello there, all"), { timeout: 4000 });
    // Saved, but the person is still in it.
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(whose(site, "heading")).toBe("Ingrid Berg");
    act(() => summary.focus());
    await waitFor(() => expect(whose(site, "heading")).toBeNull());
    expect(asked().filter((f) => f === null)).toEqual([]);
    expect(asked("/leases/release")).toEqual(["heading"]);
  });

  it("is read-only while someone else has it, with who, and the others can be written", async () => {
    const site = new Shared();
    const { heading, summary } = await open(site);
    await site.takesField("heading");
    // The stream says so.
    const note = await within(row("heading")).findByTestId("claim-note", {}, { timeout: 4000 });
    expect(note.dataset["status"]).toBe("other");
    expect(note.textContent).toContain("Anna Dahl is editing this field");
    expect([heading.readOnly, summary.readOnly]).toEqual([true, false]);
    expect(heading.getAttribute("aria-describedby")).toContain(note.id);
    expect(screen.queryByTestId("lease-other")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    write(summary, "Two.");
    await waitFor(() => expect(site.writes).toEqual([{ entry: PAGE, by: "Ingrid Berg", set: { summary: "Two." } }]), { timeout: 4000 });
    await site.api(anna).call("drafts.releaseLease", { entry: PAGE, locale: null, target: "shared", field: "heading" });
    await waitFor(() => expect(screen.queryByTestId("claim-note")).toBeNull(), { timeout: 4000 });
    expect(heading.readOnly).toBe(false);
  });

  it("comes with the last words of whoever had it when it is taken over", { timeout: 15_000 }, async () => {
    const site = new Shared();
    const other = await site.session(anna);
    const { heading } = await open(site);
    await site.takesField("heading");
    const note = await screen.findByTestId("claim-note", {}, { timeout: 4000 });
    other.set("heading", "Anna's last words");
    fireEvent.click(within(note).getByRole("button", { name: "Take over" }));
    await waitFor(() => expect(screen.getByTestId("claim-note").dataset["status"]).toBe("arriving"));
    expect(heading.readOnly).toBe(true);
    await other.flush();
    await waitFor(() => expect(screen.queryByTestId("claim-note")).toBeNull(), { timeout: 10_000 });
    expect([heading.readOnly, heading.value]).toEqual([false, "Anna's last words"]);
    expect(whose(site, "heading")).toBe("Ingrid Berg");
    other.dispose();
  });

  it("takes text until the person leaves it when it is taken from them, keeps the words, and sends them once it is taken back", { timeout: 15_000 }, async () => {
    const site = new Shared();
    const { heading, summary } = await open(site);
    write(heading, "Hello there");
    await waitFor(() => expect(site.entries[PAGE]!.fields["heading"]).toBe("Hello there"), { timeout: 4000 });
    await site.takesField("heading");
    const note = await screen.findByTestId("claim-note", {}, { timeout: 4000 });
    expect(note.dataset["status"]).toBe("taken");
    expect(heading.readOnly).toBe(false);
    write(heading, "Hello there, and more");
    act(() => summary.focus());
    await waitFor(() => expect(heading.readOnly).toBe(true));
    await waitFor(() => expect(site.history.at(-1)?.set).toEqual({ heading: "Hello there, and more" }));
    // Her other fields are saved meanwhile, without the held one.
    write(summary, "Two.");
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("Two."), { timeout: 4000 });
    expect([heading.value, site.entries[PAGE]!.fields["heading"]]).toEqual(["Hello there, and more", "Hello there"]);
    expect(within(note).getByRole("button", { name: "Copy what isn't saved" })).toBeTruthy();
    fireEvent.click(within(note).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(site.entries[PAGE]!.fields["heading"]).toBe("Hello there, and more"), { timeout: 10_000 });
    await waitFor(() => expect(screen.queryByTestId("claim-note")).toBeNull());
  });

  it("is found to be taken at the next renewal where the host has no stream", async () => {
    const site = new Shared();
    site.live = false;
    site.renewAfter = 0.1;
    const fake = site.host(ingrid);
    const queries = testQueryClient();
    render(
      <FakeAdmin services={servicesFor(fake)} queries={queries}>
        <RouterProvider router={memoryRouter(`/admin/entries/${PAGE}`)} />
      </FakeAdmin>,
    );
    const heading = await screen.findByRole<HTMLTextAreaElement>("textbox", { name: /^Heading/ });
    write(heading, "Hello there");
    await waitFor(() => expect(whose(site, "heading")).toBe("Ingrid Berg"));
    await site.takesField("heading");
    // Her next renewal is told.
    expect((await screen.findByTestId("claim-note", {}, { timeout: 4000 })).dataset["status"]).toBe("taken");
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/live`)).toBe(false);
  });

  it("waits with its claim while the form has the whole part, as the claim would replace that lease", async () => {
    const calls: string[] = [];
    let slow: () => void = () => undefined;
    const api = { call: (operation: string, input: { field?: string }) => (calls.push(`${operation} ${input.field ?? "all"}`), new Promise((resolve) => (slow = () => resolve({ held: true, lease: { since: "2026-12-01T10:00:00Z" }, others: [], takenOver: false, renewAfter: 30 })))) } as unknown as AuthoringClient;
    const keeper = new ClaimKeeper(api, { entry: PAGE, locale: null, changeset: null }, () => undefined);
    keeper.claim(["heading"]);
    await waitFor(() => expect(calls).toEqual(["drafts.lease heading"]));
    slow();
    await waitFor(() => expect(keeper.isMine("heading")).toBe(true));
    keeper.pause();
    keeper.claim(["summary", "body"]);
    await keeper.renew();
    expect(calls).toHaveLength(1);
    keeper.resume((field) => field === "summary");
    await waitFor(() => expect(calls.slice(1).sort()).toEqual(["drafts.lease heading", "drafts.lease summary"]));
  });

  it("keeps the claim holder's value and saves the other field of a retried mixed batch", async () => {
    const site = new Shared();
    const real = site.api(ingrid);
    let lose = true;
    const api: AuthoringClient = {
      call: (async (...args: unknown[]) => {
        const result = await (real.call as (...a: unknown[]) => Promise<unknown>)(...args);
        if (args[0] === "entries.update" && lose) {
          lose = false;
          throw new TypeError("Failed to fetch");
        }
        return result;
      }) as AuthoringClient["call"],
      stream: real.stream,
    };
    const entry = await real.call("entries.get", { entry: PAGE });
    const session = new EditorSession(api, { entry: PAGE, locale: null, changeset: null }, entry, { delay: 1e9, me: ingrid.id, takenNote: "Typed after" });
    session.set("heading", "MINE");
    session.set("summary", "MINE SUMMARY");
    await session.flush();
    expect([site.entries[PAGE]!.fields["heading"], site.entries[PAGE]!.fields["summary"]]).toEqual(["MINE", "MINE SUMMARY"]);

    // Anna claims heading and saves her own words there.
    const annaApi = site.api(anna);
    await annaApi.call("drafts.lease", { entry: PAGE, locale: null, target: "shared", field: "heading" });
    const annaEntry = await annaApi.call("entries.get", { entry: PAGE });
    await annaApi.call("entries.update", { entry: PAGE, locale: null, target: "shared", set: { heading: "ANNA" }, baseRevision: annaEntry.sys.revision });
    expect(site.entries[PAGE]!.fields["heading"]).toBe("ANNA");

    session.setClaimed(new Map([["heading", {
      actor: { kind: "user", id: anna.id, client: ADMIN_CLIENT },
      name: anna.name,
      locale: null,
      layer: null,
      field: "heading",
      since: "2026-11-29T09:00:00Z",
      expiresAt: "2099-12-01T10:00:00Z",
    }]]), null);
    await session.flush();
    await session.flush();
    // The summary saved, Anna's heading was not overwritten, and Ingrid's words there are held.
    expect(site.entries[PAGE]!.fields["summary"]).toBe("MINE SUMMARY");
    expect(site.entries[PAGE]!.fields["heading"]).toBe("ANNA");
    expect(session.valueAt("heading")).toBe("MINE");
    expect(session.conflictList().map((c) => c.path)).not.toContain("heading");

    // When the claim is gone the form sees Anna's value as theirs instead of writing over it.
    session.setClaimed(new Map());
    await session.reread();
    await session.flush();
    expect(site.entries[PAGE]!.fields["heading"]).toBe("ANNA");
    expect(session.conflictList().map((c) => c.path)).toContain("heading");
    session.dispose();
  });

  it("stays editable while its claim isn't answered, or can't be", async () => {
    const site = new Shared();
    const { heading } = await open(site, (call) => pathOf(call).endsWith("/leases"));
    write(heading, "Hello there");
    await waitFor(() => expect(site.entries[PAGE]!.fields["heading"]).toBe("Hello there"), { timeout: 6000 });
    expect(heading.readOnly).toBe(false);
    expect(screen.queryByTestId("claim-note")).toBeNull();
  });
});
