// The Forms section as the admin hosts it: its own React Query client, made when it opens and emptied after the
// children have unsubscribed when it closes, no retry on a signed-out call, and one component drawing every page from
// the address without remounting the form between its tabs.
import { StrictMode } from "react";
import { RouterProvider } from "@tanstack/react-router";
import { QueryClient } from "@tanstack/react-query";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { formIds, formsHost, submissionIds } from "../testing/formsFixtures.js";
import { FORMS_EXTENSION, restoreExtensionLoader, serveFormsExtension } from "../testing/formsExtension.js";
import { SignInRequired } from "../src/session.js";
import { memoryRouter } from "../src/router.js";
import { resetExtensionsForTests } from "../src/extensions/loader.js";
import { createFormsQueryClient } from "@aronia-cms/forms-admin/queryClient";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient, type FakeHost } from "../testing/fakeHost.js";
import { renderAt, sizeWindow } from "./harness.js";

const created = vi.hoisted(() => ({ clients: [] as QueryClient[] }));

vi.mock("@aronia-cms/forms-admin/queryClient", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@aronia-cms/forms-admin/queryClient")>();
  return {
    ...actual,
    createFormsQueryClient: () => {
      const client = actual.createFormsQueryClient();
      created.clients.push(client);
      return client;
    },
  };
});

const latestClient = (): QueryClient => {
  const client = created.clients.at(-1);
  if (client === undefined) throw new Error("Forms is not open.");
  return client;
};

/** Counts the timeouts that are still pending: React Query schedules garbage collection on them. */
function watchTimeouts() {
  const active = new Map<unknown, number>();
  const realSetTimeout = globalThis.setTimeout;
  const realClearTimeout = globalThis.clearTimeout;
  vi.spyOn(globalThis, "setTimeout").mockImplementation(((handler: (...args: unknown[]) => void, delay?: number, ...args: unknown[]) => {
    const id = (realSetTimeout as unknown as (handler: (...args: unknown[]) => void, delay?: number, ...args: unknown[]) => unknown)(handler, delay, ...args);
    active.set(id, Number(delay ?? 0));
    return id;
  }) as unknown as typeof setTimeout);
  vi.spyOn(globalThis, "clearTimeout").mockImplementation(((id?: unknown) => {
    active.delete(id);
    (realClearTimeout as unknown as (id?: unknown) => void)(id);
  }) as unknown as typeof clearTimeout);
  return () => [...active.values()];
}

function renderFormsOnly(host: FakeHost) {
  const adminClient = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 0, gcTime: Infinity } } });
  return render(
    <FakeAdmin services={servicesFor(host, { extensions: [FORMS_EXTENSION] })} queries={adminClient}>
      <RouterProvider router={memoryRouter("/forms")} />
    </FakeAdmin>,
  );
}

function renderStrict(path: string, host: FakeHost) {
  const services = servicesFor(host, { extensions: [FORMS_EXTENSION] });
  const router = memoryRouter(path);
  const queries = testQueryClient();
  return render(
    <StrictMode>
      <FakeAdmin services={services} queries={queries}>
        <RouterProvider router={router} />
      </FakeAdmin>
    </StrictMode>,
  );
}

beforeEach(() => {
  created.clients.length = 0;
  sizeWindow();
  resetExtensionsForTests();
  serveFormsExtension();
  vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockImplementation(() => 1200);
});
afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  restoreExtensionLoader();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

describe("the Forms section's query client", () => {
  it("is made when the section opens, is not the admin's, and is emptied after its queries have unsubscribed, leaving no garbage collection timers", async () => {
    const host = fakeHost(formsHost());
    const rendered = renderFormsOnly(host);
    await screen.findByTestId("forms-list");
    const client = latestClient();
    expect(client.getQueryCache().getAll().length).toBeGreaterThan(0);
    const pending = watchTimeouts();
    rendered.unmount();
    await act(async () => {
      await Promise.resolve();
    });
    expect(client.getQueryCache().getAll()).toEqual([]);
    expect(pending().filter((delay) => delay >= 60_000)).toEqual([]);
  });

  it("leaves nothing either when it closes while it reads again, or when an answer is kept after that", async () => {
    const host = fakeHost(formsHost());
    const rendered = renderFormsOnly(host);
    await screen.findByTestId("forms-list");
    const client = latestClient();
    const pending = watchTimeouts();
    void client.invalidateQueries();
    expect(client.isFetching()).toBeGreaterThan(0);
    rendered.unmount();
    const settle = () => act(() => new Promise<void>((resolve) => setTimeout(resolve, 50)));
    await settle();
    expect(client.getQueryCache().getAll()).toEqual([]);
    expect(pending().filter((delay) => delay >= 60_000)).toEqual([]);
    // A save that was on its way puts its answer in the cache.
    client.setQueryData(["forms", "recipients", "late"], { recipients: ["ada@example.com"] });
    await settle();
    expect(client.getQueryCache().getAll()).toEqual([]);
    expect(pending().filter((delay) => delay >= 60_000)).toEqual([]);
  });

  it("keeps its data when StrictMode runs its effects twice, and leaves a reopened section its own client", async () => {
    const host = fakeHost(formsHost());
    renderStrict("/forms", host);
    await screen.findByTestId("forms-list");
    const strictClient = created.clients.find((client) => client.getQueryCache().find({ queryKey: ["forms", "list"] }) !== undefined);
    expect(strictClient).toBeDefined();
    await act(async () => {
      await Promise.resolve();
    });
    expect(strictClient!.getQueryCache().find({ queryKey: ["forms", "list"] })).toBeDefined();
    expect(host.calls.filter((call) => call.method === "GET" && call.path.split("?")[0] === "/api/authoring/v1/forms")).toHaveLength(1);
    cleanup();

    const first = renderAt("/forms", host, { extensions: [FORMS_EXTENSION] });
    await screen.findByTestId("forms-list");
    const firstClient = latestClient();
    first.unmount();
    renderAt("/forms", host, { extensions: [FORMS_EXTENSION] });
    await screen.findByTestId("forms-list");
    const secondClient = latestClient();
    expect(secondClient).not.toBe(firstClient);
    await act(async () => {
      await Promise.resolve();
    });
    expect(firstClient.getQueryCache().getAll()).toEqual([]);
    expect(secondClient.getQueryCache().find({ queryKey: ["forms", "list"] })).toBeDefined();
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
    renderAt(`/forms/${formIds.contact}`, host, { extensions: [FORMS_EXTENSION] });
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
    renderAt(`/forms/${formIds.contact}?show=handled`, host, { extensions: [FORMS_EXTENSION] });
    await screen.findByTestId(`open-${submissionIds.handled}`);
    expect(screen.getAllByTestId("submission-row")).toHaveLength(1);
    expect(screen.getByTestId("forms-filter-handled").getAttribute("aria-pressed")).toBe("true");
  });

  it("shows the admin's not found page for an address that is not a Forms page, without reading the forms", async () => {
    const host = fakeHost(formsHost());
    renderAt(`/forms/${formIds.contact}/unknown`, host, { extensions: [FORMS_EXTENSION] });
    expect(await screen.findByRole("heading", { name: "Page not found" })).toBeTruthy();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(host.calls.filter((call) => call.path.startsWith("/api/authoring/v1/forms"))).toEqual([]);
  });

  it("keeps the form page mounted while the inbox's filter changes", async () => {
    const host = fakeHost(formsHost());
    renderAt(`/forms/${formIds.contact}`, host, { extensions: [FORMS_EXTENSION] });
    await screen.findByTestId("forms-submission-list");
    const heading = screen.getByRole("heading", { level: 1, name: "Contact us" });
    fireEvent.click(screen.getByTestId("forms-filter-all"));
    await waitFor(() => expect(screen.getAllByTestId("submission-row")).toHaveLength(7));
    expect(screen.getByRole("heading", { level: 1, name: "Contact us" })).toBe(heading);
  });
});
