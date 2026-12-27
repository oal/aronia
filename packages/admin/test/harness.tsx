// The tests' harness: the shared fake host (testing/fakeHost.tsx, which the stories use too), rendering the admin at a
// path with Testing Library, and axe.
import { RouterProvider } from "@tanstack/react-router";
import { render, type RenderResult } from "@testing-library/react";
import axe from "axe-core";
import type { AppServices } from "../src/app.js";
import { memoryRouter } from "../src/router.js";
import { FakeAdmin, servicesFor, testQueryClient, type FakeHost, type RenderOptions } from "../testing/fakeHost.js";

export { accessOf, fakeHost, problem, servicesFor, type Answer, type Call, type FakeHost, type Handler, type Json, type RenderOptions } from "../testing/fakeHost.js";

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

/**
 * Runs axe-core on the rendered document and returns its violations, described. Colour contrast needs layout and
 * computed colours, which happy-dom doesn't do, so it is left to the browser run (scripts/admin-e2e.mjs).
 */
export async function axeViolations(): Promise<string[]> {
  // A preview iframe's site is checked in its own browser run (it loads no page here).
  const results = await axe.run(document.body, {
    iframes: false,
    rules: { "color-contrast": { enabled: false } },
    resultTypes: ["violations"],
  });
  return results.violations.map((v) => `${v.id} (${v.impact ?? "?"}): ${v.help} — ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`);
}
