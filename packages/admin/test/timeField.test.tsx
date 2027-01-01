// The admin's time of day (components/TimeField.tsx), which extensions use too: written as the admin's language writes it,
// given back as the core stores it, and never given half filled in.
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { useState } from "react";
import { afterEach, describe, expect, it } from "vitest";
import { TimeField } from "../src/components/TimeField.js";
import { I18nProvider } from "../src/i18n/i18n.js";

afterEach(cleanup);

function show(start: string | null, language: "en" | "nb" = "nb") {
  const given: (string | null)[] = [];
  function Field() {
    const [value, setValue] = useState(start);
    return (
      <TimeField
        label="Opens"
        value={value}
        onChange={(next) => {
          given.push(next);
          setValue(next);
        }}
      />
    );
  }
  render(
    <I18nProvider lang={language}>
      <Field />
    </I18nProvider>,
  );
  return given;
}

const type = (segment: HTMLElement, text: string) => {
  for (const data of text) {
    const event = new InputEvent("beforeinput", { data, inputType: "insertText", bubbles: true, cancelable: true });
    fireEvent(segment, event);
  }
};

describe("TimeField", () => {
  it("writes the time as the language does", () => {
    show("17:00:00", "en");
    expect(screen.getByRole("group", { name: "Opens" }).textContent).toMatch(/5:00\W*PM/);
    cleanup();
    show("09:00:00");
    expect(screen.getByRole("group", { name: "Opens" }).textContent).toContain("09:00");
  });

  it("gives back a whole time as the core stores it", () => {
    const given = show("09:00:00");
    fireEvent.keyDown(screen.getAllByRole("spinbutton")[0]!, { key: "ArrowUp" });
    expect(given).toEqual(["10:00:00"]);
  });

  it("gives nothing of a half-typed time, and says so when it is left", () => {
    const given = show(null);
    const [hour] = screen.getAllByRole("spinbutton");
    hour!.focus();
    type(hour!, "9");
    expect(given).toEqual([]);
    fireEvent.blur(document.activeElement ?? hour!);
    expect(document.querySelector(".field-local-error")).not.toBeNull();
  });
});
