// The text editor's control: a one-line input, or a textarea for `[MultiLine]` and for any value that already holds a
// line break (an input would show the lines run together and drop the breaks on the next keystroke).
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { TextEditor } from "../src/editor/fields.js";
import type { FieldEditorProps } from "../src/editor/registry.js";
import { readField } from "../src/model/form.js";

function props(value: string, multiLine?: boolean): FieldEditorProps {
  return {
    field: readField({ key: "code", kind: "text", required: true, multiLine: multiLine ?? false, constraints: { maxLength: 8000 } }, 0)!,
    owner: { type: "codeSample" },
    path: "sections[k:a].code",
    value,
    id: "f-code",
    describedBy: undefined,
    label: "Code",
    readOnly: false,
    invalid: false,
    onChange: vi.fn(),
    onBlur: vi.fn(),
  };
}

afterEach(cleanup);

describe("the text editor", () => {
  it("is one line for a one-line value", () => {
    render(<TextEditor {...props("dotnet aronia dev")} />);
    expect(screen.getByRole("textbox").tagName).toBe("INPUT");
  });

  it("is a textarea for a value with line breaks, even without [MultiLine], and keeps them", () => {
    const p = props("public record Post\n{\n}");
    render(<TextEditor {...p} />);
    const box = screen.getByRole("textbox") as HTMLTextAreaElement;
    expect(box.tagName).toBe("TEXTAREA");
    expect(box.value).toBe("public record Post\n{\n}");
    fireEvent.change(box, { target: { value: "public record Post\n{\n  x\n}" } });
    expect(p.onChange).toHaveBeenCalledWith("public record Post\n{\n  x\n}");
  });

  it("is a textarea for [MultiLine]", () => {
    render(<TextEditor {...props("", true)} />);
    expect(screen.getByRole("textbox").tagName).toBe("TEXTAREA");
  });
});
