// A document's bar: a very long page title is cut with an ellipsis in the address, stays whole in the DOM and as its
// tooltip, and never pushes the main action out of sight (docs/spec/13-admin.md#structure, packages/admin/DESIGN.md).
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { cleanup, render, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { BarAction, DocumentPage } from "../src/components/DocumentPage.js";
import { Frame } from "../src/components/Shell.js";
import { FakeAdmin, fakeHost, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { libraryHost } from "../testing/fixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { sizeWindow } from "./harness.js";

const LONG_TITLE =
  "Spring opening hours at the main library, extended for the whole summer season and every holiday in between, with evening readings on Thursdays, a late night every last Friday of the month, and a family reading on the first Sunday.";

const read = (path: string) => readFileSync(fileURLToPath(new URL(path, import.meta.url)), "utf8");

beforeEach(() => sizeWindow());
afterEach(cleanup);

function renderDocument() {
  return render(
    <FakeAdmin services={servicesFor(fakeHost(libraryHost()))} queries={testQueryClient()}>
      <StoryRouter path="/settings/passkeys">
        <Frame>
          <DocumentPage
            title={LONG_TITLE}
            trail={[{ label: "Settings", to: "/settings" }]}
            action={<BarAction icon="plus" label="Add opening hours" short="Add" onPress={() => undefined} testId="add-opening-hours" />}
          >
            <p>Opening hours</p>
          </DocumentPage>
        </Frame>
      </StoryRouter>
    </FakeAdmin>,
  );
}

describe("a document's very long title", () => {
  it("stays whole in the DOM and as its tooltip, and sits apart from the bar's main action", async () => {
    renderDocument();
    await screen.findByRole("heading", { level: 1, name: LONG_TITLE });
    const bar = screen.getByTestId("bar");
    const crumbs = within(bar).getByTestId("breadcrumbs");
    const current = within(crumbs).getByText(LONG_TITLE);
    expect(current.className).toBe("crumb-current");
    expect(current.getAttribute("aria-current")).toBe("page");
    expect(current.getAttribute("title")).toBe(LONG_TITLE);
    expect(current.textContent).toBe(LONG_TITLE);

    const action = within(bar).getByTestId("add-opening-hours");
    expect(action.closest(".bar-action")).not.toBeNull();
    expect(action.closest(".bar-end")).not.toBeNull();
    expect(current.closest(".bar-end")).toBeNull();
    expect(action.querySelector(".bar-long")?.textContent).toBe("Add opening hours");
    expect(action.querySelector(".bar-short")?.textContent).toBe("Add");
    expect(action.querySelector(".bar-short")?.getAttribute("aria-hidden")).toBe("true");
  });

  it("gives way in CSS: the address truncates with an ellipsis and the bar-end never shrinks", () => {
    const css = read("../src/styles.css");
    const rule = (selector: string) => new RegExp(`^${selector.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")} \\{([^}]*)\\}$`, "m").exec(css)?.[1] ?? "";
    const barEnd = rule(".bar-end");
    expect(barEnd).toMatch(/flex:\s*0 0 auto/);
    expect(rule('.bar[data-size="rows"] > .bar-modes:has(button) ~ .bar-end')).toMatch(/flex:\s*0 0 auto/);
    const crumbs = rule(".crumbs");
    expect(crumbs).toContain("min-width: 0");
    expect(crumbs).toMatch(/flex:\s*0 1 auto/);
    const current = rule(".crumb-current");
    expect(current).toContain("min-width: 0");
    expect(current).toContain("overflow: hidden");
    expect(current).toContain("text-overflow: ellipsis");
    expect(current).toContain("white-space: nowrap");
  });
});
