// A request with a page on a site the person can't read: said as it is, without a tick, and without a decision that isn't theirs.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { changesets, compareHost, ids } from "../testing/fixtures.js";
import { axeViolations, fakeHost, renderAt, sizeWindow } from "./harness.js";

beforeEach(() => sizeWindow(1440, 900));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const PREVIEW = "https://library.example.com/__aronia/preview?path=/#token={token}";
const path = `/admin/changesets/${changesets.newsletter}`;
const row = (id: string) => screen.getAllByTestId("compare-entry").find((e) => e.getAttribute("data-entry") === id)!;

describe("a request with a page the person can't read", () => {
  it("names it so, last and without a tick, and says who can approve in place of Approve", async () => {
    const fake = fakeHost(compareHost(changesets.newsletter, { unreadable: true }));
    renderAt(path, fake, { previewUrl: PREVIEW });
    await waitFor(() => expect(screen.getAllByTestId("compare-entry")).toHaveLength(3));
    await waitFor(() => expect(screen.getAllByTestId("compare-entry").at(-1)).toBe(row(ids.board)));
    expect(within(row(ids.board)).getByTestId("compare-entry-pick").textContent).toContain("A page you can't see");
    expect(within(row(ids.board)).queryByRole("checkbox")).toBeNull();
    expect(within(row(ids.gardenTalk)).getByRole("checkbox")).toBeTruthy();
    // Two to look through, not three.
    expect(screen.getByTestId("compare-progress").textContent).toContain("0 of 2");
    expect(screen.queryByText("Untitled")).toBeNull();
    // In the bar and, with why, in the panel.
    expect(screen.getByTestId("review-says").textContent).toBe("Kari Nilsen or Nora Berg can approve this.");
    expect(screen.getByTestId("review-panel").textContent).toContain("You can't see everything in this request, so you can't approve it or send it back.");
    for (const id of ["compare-approve", "compare-reject", "manage-publish"]) expect(screen.queryByTestId(id)).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("says why nothing of it shows, asks for nothing about it, and offers no way into it", async () => {
    const fake = fakeHost(compareHost(changesets.newsletter, { unreadable: true }));
    renderAt(`${path}?entry=${ids.board}`, fake, { previewUrl: PREVIEW });
    expect((await screen.findAllByTestId("review-unreadable"))[0]!.textContent).toBe("This is on a site you don't have access to, so you can't see what changes here.");
    expect(screen.queryByText(/No field changes/)).toBeNull();
    expect(screen.queryByTestId("review-edit")).toBeNull();
    expect(screen.queryByTestId("review-remove")).toBeNull();
    expect(screen.queryByTestId("compare-next-reviewed")).toBeNull();
    expect(screen.getByTestId("compare-change-progress").textContent).toBe("");
    // Nor once everything that shows is read.
    await act(() => new Promise((resolve) => setTimeout(resolve, 300)));
    expect(fake.calls.filter((c) => c.path.includes(ids.board)).map((c) => c.path)).toEqual([]);
  });

  it("ticks the rest and stops there", async () => {
    renderAt(path, fakeHost(compareHost(changesets.newsletter, { unreadable: true })), { previewUrl: PREVIEW });
    await waitFor(() => expect(within(row(ids.gardenTalk)).getByRole<HTMLInputElement>("checkbox").disabled).toBe(false));
    fireEvent.click(screen.getByTestId("compare-next-reviewed"));
    await waitFor(() => expect(row(ids.springHours).getAttribute("data-selected")).toBe("true"));
    fireEvent.click(screen.getByTestId("compare-next-reviewed"));
    await waitFor(() => expect(screen.getByTestId("compare-progress").textContent).toContain("2 of 2"));
    expect(row(ids.board).getAttribute("data-selected")).toBeNull();
  });

  it.each([
    ["en-GB", "Somebody who sees all of it must ask for approval", "You can't see everything in this request, so you can't ask for approval of it. Somebody who sees all of it must ask."],
    ["nb-NO", "Noen som ser alt, må be om godkjenning", "Du kan ikke se alt i denne forespørselen, så du kan ikke be om godkjenning av den. Noen som ser alt, må be om det."],
  ])("says who must ask for approval, and offers nothing that is done with all of it (%s)", async (language, short, long) => {
    renderAt(path, fakeHost(compareHost(changesets.newsletter, { unreadable: true, state: "open" })), { previewUrl: PREVIEW, browserLanguages: [language] });
    await waitFor(() => expect(screen.getByTestId("review-says").textContent).toBe(short));
    expect(screen.getByTestId("review-panel").textContent).toContain(long);
    expect(screen.queryByTestId("manage-request-review")).toBeNull();
    fireEvent.click(screen.getByTestId("review-more"));
    await screen.findByTestId("manage-work-in");
    for (const id of ["manage-request-review", "manage-publish", "manage-schedule", "manage-abandon"]) expect(screen.queryByTestId(id), id).toBeNull();
  });

  it("is said in Norwegian", async () => {
    renderAt(path, fakeHost(compareHost(changesets.newsletter, { unreadable: true })), { previewUrl: PREVIEW, browserLanguages: ["nb-NO"] });
    await waitFor(() => expect(within(row(ids.board)).getByTestId("compare-entry-pick").textContent).toContain("En side du ikke kan se"));
    expect(screen.getByTestId("review-says").textContent).toBe("Kari Nilsen eller Nora Berg kan godkjenne dette.");
  });
});
