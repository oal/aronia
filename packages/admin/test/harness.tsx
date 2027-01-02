// The tests' harness: the shared fake host (testing/fakeHost.tsx, which the stories use too), rendering the admin at a
// path with Testing Library, and axe.
import { RouterProvider } from "@tanstack/react-router";
import { act, fireEvent, render, screen, within, type RenderResult } from "@testing-library/react";
import axe from "axe-core";
import type { AppServices } from "../src/app.js";
import { writeDrawer, type DrawerTab } from "../src/model/drawer.js";
import { memoryRouter } from "../src/router.js";
import { FakeAdmin, servicesFor, testQueryClient, type FakeHost, type Json, type RenderOptions } from "../testing/fakeHost.js";

export { ADMIN_CLIENT, accessOf, fakeHost, problem, servicesFor, type Answer, type Call, type FakeHost, type Handler, type Json, type RenderOptions } from "../testing/fakeHost.js";

/** Renders the admin at `path` against the fake host. */
export function renderAt(path: string, host: FakeHost, options: RenderOptions = {}): RenderResult & { services: AppServices; queries: ReturnType<typeof testQueryClient>; router: ReturnType<typeof memoryRouter> } {
  const services = servicesFor(host, options);
  const router = memoryRouter(path);
  const queries = testQueryClient();
  const result = render(
    <FakeAdmin services={services} queries={queries}>
      <RouterProvider router={router} />
    </FakeAdmin>,
  );
  return Object.assign(result, { services, queries, router });
}

/**
 * Sizes the window, and forgets what the panel remembers: from 1180 px wide it stands open beside the page, as it does the
 * first time. A window is 1024 px wide without it, where the panel starts closed.
 */
export function sizeWindow(width = 1440, height = 900): void {
  localStorage.clear();
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height });
}

/** Leaves an entry's drawer open at a tab, as the person last had it: its form is beside the page from the start. */
export function keepDrawer(tab: DrawerTab = "fields"): void {
  for (const user of [null, "ola@example.com"]) writeDrawer(user, { open: true, tab });
}

/** Opens an entry's drawer at a tab (its id), as a person does: All fields, then the tab. */
export async function openDrawer(tab: DrawerTab): Promise<void> {
  if (screen.getByTestId("editor-drawer").hidden) fireEvent.click(await screen.findByTestId("editor-drawer-toggle"));
  fireEvent.click(await screen.findByTestId(`editor-inspector-tab-${tab}`));
}

/** Presses an entry of a menu a button opens (its test id, or the menu item's name). */
export async function fromMenu(button: string, item: string | RegExp): Promise<void> {
  fireEvent.click(await screen.findByTestId(button));
  const menu = await screen.findByRole("menu");
  const found = typeof item === "string" ? within(menu).getByTestId(item) : within(menu).getByRole("menuitem", { name: item });
  await act(async () => fireEvent.click(found));
}

/**
 * Runs axe-core on the rendered document and returns its violations, described. Colour contrast needs layout and
 * computed colours, which happy-dom doesn't do, so it is left to the browser run (scripts/admin-e2e.mjs).
 */
export async function axeViolations(): Promise<string[]> {
  // A preview iframe's site is checked in its own browser run (it loads no page here). React Aria's visually hidden live
  // announcer stays on document.body between tests, holding a label of a button that cleanup removed: leave it out.
  const announcer = document.querySelector("[data-live-announcer]");
  const parent = announcer?.parentNode ?? null;
  const next = announcer?.nextSibling ?? null;
  announcer?.remove();
  try {
    const results = await axe.run(document.body, {
      iframes: false,
      rules: { "color-contrast": { enabled: false } },
      resultTypes: ["violations"],
    });
    return results.violations.map((v) => `${v.id} (${v.impact ?? "?"}): ${v.help} — ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`);
  } finally {
    if (announcer !== null && parent !== null) parent.insertBefore(announcer, next);
  }
}

/** What `entries.validate` answers for an entry with this problem. */
export function invalidEntry(entry: string, problem: { [key: string]: Json }): { status: number; body: Json } {
  return { status: 200, body: { valid: false, problem, problems: [{ entry, problem }], problemCount: 1 } };
}
