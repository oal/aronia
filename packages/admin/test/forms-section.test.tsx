// The Forms section as the admin hosts it: its own React Query client, made when it opens and emptied when it closes,
// no retry on a signed-out call, and one component drawing every page from the address without remounting the form
// between its tabs.
import { act, cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { formIds, formsHost, submissionIds } from "../testing/formsFixtures.js";
import { SignInRequired } from "../src/session.js";
import { activeFormsQueryClient, createFormsQueryClient } from "../src/pages/forms/queryClient.js";
import { fakeHost, renderAt, sizeWindow } from "./harness.js";

beforeEach(() => {
  sizeWindow();
  vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockImplementation(() => 1200);
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

describe("the Forms section's query client", () => {
  it("is made when the section opens, is not the admin's, and is emptied when it closes", async () => {
    const host = fakeHost(formsHost());
    const rendered = renderAt("/forms", host);
    await screen.findByTestId("forms-list");
    const client = activeFormsQueryClient();
    expect(client).not.toBeNull();
    expect(client).not.toBe(rendered.queries);
    expect(client!.getQueryCache().getAll().length).toBeGreaterThan(0);
    expect(rendered.queries.getQueryCache().find({ queryKey: ["forms", "list"] })).toBeUndefined();
    const made = client!;
    rendered.unmount();
    expect(activeFormsQueryClient()).toBeNull();
    expect(made.getQueryCache().getAll()).toEqual([]);
  });

  it("does not retry a call that failed because the person is signed out", async () => {
    const client = createFormsQueryClient();
    const retry = client.getDefaultOptions().queries?.retry as (failureCount: number, error: unknown) => boolean;
    expect(retry(0, new SignInRequired("Signed out."))).toBe(false);
    expect(retry(0, new Error("The request failed."))).toBe(true);
    expect(retry(1, new Error("The request failed."))).toBe(false);
    let calls = 0;
    await expect(
      client.fetchQuery({
        queryKey: ["forms", "signed-out"],
        queryFn: () => {
          calls++;
          throw new SignInRequired("Signed out.");
        },
      }),
    ).rejects.toBeInstanceOf(SignInRequired);
    expect(calls).toBe(1);
  });
});

describe("the Forms section's address", () => {
  it("draws the inbox, the spam folder and the recipients, keeping the form page mounted between tabs", async () => {
    const host = fakeHost(formsHost());
    renderAt(`/forms/${formIds.contact}`, host);
    await screen.findByTestId("forms-submission-list");
    const heading = screen.getByRole("heading", { level: 1, name: "Contact us" });
    expect(host.calls.filter((call) => call.method === "GET" && call.path.split("?")[0] === "/api/authoring/v1/forms").length).toBe(1);
    fireEvent.click(screen.getByTestId("forms-tab-spam"));
    await screen.findByTestId(`open-${submissionIds.spam}`);
    expect(screen.getByRole("heading", { level: 1, name: "Contact us" })).toBe(heading);
    expect(host.calls.filter((call) => call.method === "GET" && call.path.split("?")[0] === "/api/authoring/v1/forms").length).toBe(1);
    fireEvent.click(screen.getByTestId("forms-tab-recipients"));
    expect(await screen.findByRole("textbox", { name: "Email addresses" })).toBeTruthy();
    expect(screen.getByRole("heading", { level: 1, name: "Contact us" })).toBe(heading);
  });

  it("reads the submission filter from the address's search", async () => {
    const host = fakeHost(formsHost());
    renderAt(`/forms/${formIds.contact}?show=handled`, host);
    await screen.findByTestId(`open-${submissionIds.handled}`);
    expect(screen.getAllByTestId("submission-row")).toHaveLength(1);
    expect(screen.getByTestId("forms-filter-handled").getAttribute("aria-pressed")).toBe("true");
  });

  it("shows the admin's not found page for an address that is not a Forms page, without reading the forms", async () => {
    const host = fakeHost(formsHost());
    renderAt(`/forms/${formIds.contact}/unknown`, host);
    expect(await screen.findByRole("heading", { name: "Page not found" })).toBeTruthy();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(host.calls.filter((call) => call.path.startsWith("/api/authoring/v1/forms"))).toEqual([]);
  });

  it("keeps the form page mounted while the inbox's filter changes", async () => {
    const host = fakeHost(formsHost());
    renderAt(`/forms/${formIds.contact}`, host);
    await screen.findByTestId("forms-submission-list");
    const heading = screen.getByRole("heading", { level: 1, name: "Contact us" });
    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(screen.getAllByTestId("submission-row")).toHaveLength(7));
    expect(screen.getByRole("heading", { level: 1, name: "Contact us" })).toBe(heading);
  });
});
