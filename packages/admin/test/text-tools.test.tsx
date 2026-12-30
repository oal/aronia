// A rich text's tools in a slot of the parent's (docs/spec/13-admin.md#rich-text): they are those of the text that has
// the focus, go when the focus leaves for something else on the page, and work on the text from there.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { composeStories, setProjectAnnotations } from "@storybook/react-vite";
import type { Editor } from "@tiptap/core";
import { afterEach, describe, expect, it } from "vitest";
import preview from "../.storybook/preview.js";
import * as stories from "../src/editor/richtext/RichText.stories.js";

setProjectAnnotations(preview);
const { ToolsInAStrip } = composeStories(stories);
afterEach(cleanup);

const textOf = (path: string) => document.querySelector<HTMLElement & { editor?: Editor }>(`.rt[data-path="${path}"] .ProseMirror`)!;

describe("the tools in a slot", () => {
  it("are those of the text with the focus, one toolbar at a time, and act on it", async () => {
    render(<ToolsInAStrip />);
    const strip = await screen.findByTestId("tools-strip");
    await waitFor(() => expect(textOf("body")).not.toBeNull());
    expect(screen.queryAllByRole("toolbar")).toEqual([]);

    act(() => textOf("intro").focus());
    expect(within(strip).getByRole("toolbar", { name: /Introduction/ })).toBeTruthy();
    const editor = textOf("intro").editor!;
    act(() => void editor.commands.setTextSelection({ from: 1, to: 5 }));
    const bold = within(strip).getByRole("button", { name: "Bold" });
    act(() => bold.focus());
    expect(within(strip).getByRole("toolbar", { name: /Introduction/ })).toBeTruthy();
    fireEvent.click(bold);
    expect(editor.getHTML()).toContain("<strong>Come</strong>");
    expect(bold.getAttribute("aria-pressed")).toBe("true");

    act(() => textOf("body").focus());
    expect(screen.getAllByRole("toolbar")).toHaveLength(1);
    expect(within(strip).getByRole("toolbar", { name: /Text/ })).toBeTruthy();

    const outside = document.body.appendChild(document.createElement("button"));
    act(() => outside.focus());
    expect(screen.queryAllByRole("toolbar")).toEqual([]);
    outside.remove();
  });
});
