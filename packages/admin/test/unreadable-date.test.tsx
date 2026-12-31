// A date or time the browser can't read (31 April, half a date): the field gives the page an empty value, so the field
// itself says what to enter once it is left, and marks itself invalid.
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { InputError } from "../src/components/ui.js";
import { useUnreadable } from "../src/components/unreadable.js";
import { DateEditor, InstantEditor, TimeEditor } from "../src/editor/fields.js";
import type { FieldEditorProps } from "../src/editor/registry.js";
import { I18nProvider, type UiLanguage } from "../src/i18n/i18n.js";
import { axeViolations } from "./harness.js";

afterEach(cleanup);

function withValidity(input: HTMLElement, badInput: boolean): void {
  Object.defineProperty(input, "validity", { configurable: true, value: { badInput } });
}

function Probe({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const unreadable = useUnreadable(value);
  return (
    <>
      <input data-testid="probe" value={value} onChange={(e) => onChange(e.target.value)} {...unreadable.on} />
      {unreadable.bad ? (
        <InputError testId="probe-error">Enter a date that exists.</InputError>
      ) : unreadable.held ? (
        <InputError held testId="probe-held">
          Enter a date that exists.
        </InputError>
      ) : null}
    </>
  );
}

function ProbeHost({ initial = "" }: { initial?: string }) {
  const [value, setValue] = useState(initial);
  return (
    <main>
      <h1>Date</h1>
      <Probe value={value} onChange={setValue} />
      <button type="button" onClick={() => setValue("2031-04-14")}>
        Set a date
      </button>
      <button type="button" onClick={() => setValue("")}>
        Clear the date
      </button>
    </main>
  );
}

describe("what an input can't read", () => {
  it("waits until the field is left, keeps its room, and goes when the value is fixed or emptied on purpose", () => {
    render(<ProbeHost />);
    const input = screen.getByTestId("probe");
    withValidity(input, true);
    fireEvent.input(input);
    fireEvent.keyUp(input);
    expect(screen.queryByTestId("probe-error")).toBeNull();
    expect(screen.getByTestId("probe-held").className).toContain("field-local-error-held");
    expect(screen.getByTestId("probe-held").getAttribute("role")).toBeNull();
    fireEvent.blur(input);
    expect(screen.getByTestId("probe-error").textContent).toBe("Enter a date that exists.");
    expect(screen.getByTestId("probe-error").getAttribute("role")).toBe("alert");

    // A value given from outside clears it.
    fireEvent.click(screen.getByRole("button", { name: "Set a date" }));
    expect(screen.queryByTestId("probe-error")).toBeNull();

    // Deliberately emptying the field, with a readable state, says nothing.
    fireEvent.change(input, { target: { value: "2031-04-14" } });
    fireEvent.change(input, { target: { value: "" } });
    withValidity(input, false);
    fireEvent.input(input);
    fireEvent.keyUp(input);
    fireEvent.blur(input);
    expect(screen.queryByTestId("probe-error")).toBeNull();
  });

  it("still says so when Firefox empties the text as the field is left and reports no bad input then", () => {
    render(<ProbeHost />);
    const input = screen.getByTestId("probe");
    withValidity(input, true);
    fireEvent.keyUp(input);
    expect(screen.queryByTestId("probe-error")).toBeNull();
    withValidity(input, false);
    fireEvent.blur(input);
    expect(screen.getByTestId("probe-error").textContent).toBe("Enter a date that exists.");
  });

  it("says it on leaving when no input event came at all", () => {
    render(<ProbeHost />);
    const input = screen.getByTestId("probe");
    withValidity(input, true);
    fireEvent.blur(input);
    expect(screen.getByTestId("probe-error").textContent).toBe("Enter a date that exists.");
  });

  it("clears the message when a value is set from outside", () => {
    render(<ProbeHost />);
    const input = screen.getByTestId<HTMLInputElement>("probe");
    withValidity(input, true);
    fireEvent.blur(input);
    expect(screen.getByTestId("probe-error")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Set a date" }));
    expect(screen.queryByTestId("probe-error")).toBeNull();
    expect(input.value).toBe("2031-04-14");
  });
});

function EditorCase({ kind, initial, lang = "en", describedBy, onBlur }: { kind: "date" | "time" | "instant"; initial: string; lang?: UiLanguage | undefined; describedBy?: string | undefined; onBlur?: (() => void) | undefined }) {
  const [value, setValue] = useState(initial);
  const Editor = kind === "date" ? DateEditor : kind === "time" ? TimeEditor : InstantEditor;
  const props = {
    field: { key: "when", kind, label: "When" },
    owner: { type: "sample" },
    path: "when",
    value,
    id: "when",
    describedBy,
    label: "When",
    readOnly: false,
    invalid: false,
    onChange: (next: unknown) => setValue(typeof next === "string" ? next : ""),
    onBlur: onBlur ?? (() => undefined),
  } as unknown as FieldEditorProps;
  return (
    <I18nProvider lang={lang}>
      <main>
        <h1>Field</h1>
        <label htmlFor="when">When</label>
        <Editor {...props} />
      </main>
    </I18nProvider>
  );
}

const MESSAGES: readonly (readonly ["date" | "time" | "instant", string, string])[] = [
  ["date", "Enter a date that exists, with day, month and year.", "Skriv en dato som finnes, med dag, måned og år."],
  ["time", "Enter a time with hours and minutes.", "Skriv et klokkeslett med timer og minutter."],
  ["instant", "Enter a date that exists, with day, month and year, and a time.", "Skriv en dato som finnes, med dag, måned og år, og et klokkeslett."],
];

describe("the date, time and instant editors", () => {
  it.each(MESSAGES)("say a %s can't be read, mark it invalid, keep their descriptions and still call onBlur", async (kind, english) => {
    const onBlur = vi.fn();
    const { container } = render(<EditorCase kind={kind} initial="" describedBy="hint" onBlur={onBlur} />);
    const input = container.querySelector("input")!;
    expect(input.getAttribute("aria-invalid")).toBeNull();
    withValidity(input, true);
    fireEvent.input(input);
    fireEvent.keyUp(input);
    expect(screen.queryByRole("alert")).toBeNull();
    expect(container.querySelector(".field-local-error-held")?.textContent).toBe(english);
    fireEvent.blur(input);
    const alert = screen.getByRole("alert");
    expect(alert.textContent).toBe(english);
    expect(alert.className).toBe("field-local-error");
    expect(input.getAttribute("aria-invalid")).toBe("true");
    const describedBy = input.getAttribute("aria-describedby")!.split(" ");
    expect(describedBy).toContain("hint");
    expect(describedBy).toContain(alert.id);
    expect(describedBy).toHaveLength(kind === "instant" ? 3 : 2);
    expect(onBlur).toHaveBeenCalledTimes(1);
    expect(await axeViolations()).toEqual([]);
  });

  it.each(MESSAGES)("say a %s can't be read in Norwegian too", async (kind, _english, norwegian) => {
    const { container } = render(<EditorCase kind={kind} initial="" lang="nb" />);
    const input = container.querySelector("input")!;
    withValidity(input, true);
    fireEvent.input(input);
    fireEvent.keyUp(input);
    fireEvent.blur(input);
    expect(screen.getByRole("alert").textContent).toBe(norwegian);
    expect(await axeViolations()).toEqual([]);
  });

  it("clears the message once a readable value comes in", () => {
    const { container } = render(<EditorCase kind="date" initial="" />);
    const input = container.querySelector("input")!;
    withValidity(input, true);
    fireEvent.blur(input);
    expect(screen.getByRole("alert").textContent).toContain("Enter a date");
    fireEvent.change(input, { target: { value: "2031-04-14" } });
    withValidity(input, false);
    fireEvent.input(input);
    fireEvent.keyUp(input);
    expect(screen.queryByRole("alert")).toBeNull();
  });
});

describe("InputError", () => {
  it("holds a message's room without role or announcement", () => {
    render(<InputError held>Enter a date that exists, with day, month and year.</InputError>);
    const held = document.querySelector(".field-local-error-held")!;
    expect(held.textContent).toContain("Enter a date");
    expect(held.getAttribute("role")).toBeNull();
  });
});
