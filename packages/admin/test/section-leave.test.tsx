// The section's leave question stays mounted and closes, instead of being unmounted, so the admin's dialog puts the
// focus back where it was.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtension } from "@aronia-cms/admin-extensions";
import type { AdminExtensionConfig } from "../src/config.js";
import type { LeaveQuestionProps } from "../src/components/LeaveQuestion.js";
import { extensionLoader, resetExtensionsForTests } from "../src/extensions/loader.js";
import { Drawer, SectionLink, useLeaveQuestion } from "../src/extensions/runtime.js";
import { fakeHost, renderAt, sizeWindow } from "./harness.js";

const seen = vi.hoisted(() => ({ mounts: 0, unmounts: 0, opens: [] as boolean[], titles: [] as string[] }));

vi.mock("../src/components/LeaveQuestion.js", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../src/components/LeaveQuestion.js")>();
  const { createElement, useEffect } = await import("react");
  function TrackingLeaveQuestion(props: LeaveQuestionProps) {
    useEffect(() => {
      seen.mounts++;
      return () => {
        seen.unmounts++;
      };
    }, []);
    seen.opens.push(props.isOpen);
    seen.titles.push(props.title);
    return createElement(actual.LeaveQuestion, props);
  }
  return { ...actual, LeaveQuestion: TrackingLeaveQuestion };
});

const HOURS: AdminExtensionConfig = {
  name: "hours",
  api: 1,
  base: "/admin/static/ext/hours/",
  script: "index-abc123.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Hours" }, icon: "clock", operations: ["entries.find"] },
};

const originalImportScript = extensionLoader.importScript;
const TEXTS = { title: "Leave hours?", text: "Your changes are not saved.", stay: "Keep editing", leave: "Leave without saving" };

function unsavedSection(): AdminExtension {
  return {
    section: {
      component: function Unsaved() {
        useLeaveQuestion(true, TEXTS);
        return (
          <div>
            <h1>Unsaved page</h1>
            <SectionLink path={["other"]}>Other page</SectionLink>
          </div>
        );
      },
    },
  };
}

beforeEach(() => {
  sizeWindow();
  resetExtensionsForTests();
  seen.mounts = 0;
  seen.unmounts = 0;
  seen.opens = [];
  seen.titles = [];
  extensionLoader.importScript = async () => ({ default: unsavedSection() });
});

afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  extensionLoader.importScript = originalImportScript;
});

describe("the section's leave question", () => {
  it("closes and keeps its last texts rather than unmounting, and returns the focus to the link", async () => {
    renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
    const link = await screen.findByRole("link", { name: "Other page" });
    link.focus();
    fireEvent.click(link);
    const dialog = await screen.findByTestId("section-leave-dialog");
    expect(within(dialog).getByText("Leave hours?")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("section-leave-stay"));
    await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(link));
    expect(seen.mounts).toBe(1);
    expect(seen.unmounts).toBe(0);
    expect(seen.opens.at(-1)).toBe(false);
    expect(seen.titles.at(-1)).toBe("Leave hours?");

    // Opening it again keeps the same question mounted, and closes it again with its texts still there.
    fireEvent.click(link);
    await screen.findByTestId("section-leave-dialog");
    fireEvent.click(screen.getByTestId("section-leave-stay"));
    await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
    expect(seen.mounts).toBe(1);
    expect(seen.unmounts).toBe(0);
    expect(seen.opens.at(-1)).toBe(false);
    expect(seen.titles.at(-1)).toBe("Leave hours?");
  });

  it("keeps focus in a drawer after staying in the leave question with Enter or Escape, and Escape then closes the drawer", async () => {
    let closed = 0;
    extensionLoader.importScript = async () => ({
      default: {
        section: {
          component: function UnsavedInDrawer() {
            useLeaveQuestion(true, TEXTS);
            return (
              <div>
                <h1>Unsaved page</h1>
                <Drawer title="One submission" testId="unsaved-drawer" onClose={() => (closed += 1)}>
                  <SectionLink path={["other"]}>Other page</SectionLink>
                </Drawer>
              </div>
            );
          },
        },
      },
    });
    for (const [index, key] of (["Enter", "Escape"] as const).entries()) {
      renderAt("/admin/hours", fakeHost(() => undefined), { extensions: [HOURS] });
      const drawer = await screen.findByRole("dialog", { name: "One submission" });
      const link = within(drawer).getByRole("link", { name: "Other page" });
      link.focus();
      fireEvent.click(link);
      const dialog = await screen.findByTestId("section-leave-dialog");
      const stay = within(dialog).getByTestId("section-leave-stay");
      await waitFor(() => expect(document.activeElement).toBe(stay));
      // The focus is lost while the leave question covers the drawer.
      (document.activeElement as HTMLElement | null)?.blur();
      if (key === "Enter") fireEvent.click(stay);
      else fireEvent.keyDown(stay, { key: "Escape" });
      await waitFor(() => expect(screen.queryByTestId("section-leave-dialog")).toBeNull());
      await waitFor(() => expect(drawer.contains(document.activeElement)).toBe(true));
      expect(document.activeElement).not.toBe(document.body);
      fireEvent.keyDown(document.activeElement ?? drawer, { key: "Escape" });
      await waitFor(() => expect(closed).toBe(index + 1));
      cleanup();
      resetExtensionsForTests();
    }
  });
});
