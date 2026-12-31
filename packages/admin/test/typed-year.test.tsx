// A year typed in a date field is saved once it can be meant: the browser gives 0002 after the first digit of 2031.
import { fireEvent, render } from "@testing-library/react";
import type { ComponentProps } from "react";
import { describe, expect, it, vi } from "vitest";
import { DateEditor } from "../src/editor/fields.js";

describe("a year that is being typed", () => {
  const field = () => {
    const onChange = vi.fn();
    const props = { id: "date", value: "2027-04-14", onChange, onBlur: vi.fn() } as unknown as ComponentProps<typeof DateEditor>;
    const { container } = render(<DateEditor {...props} />);
    return { onChange, input: container.querySelector("input")! };
  };

  it("stays in the field, and is saved at its fourth digit", () => {
    const { onChange, input } = field();
    for (const text of ["0002-04-14", "0020-04-14", "0203-04-14"]) {
      fireEvent.change(input, { target: { value: text } });
      expect(input.value).toBe(text);
    }
    expect(onChange).not.toHaveBeenCalled();
    fireEvent.change(input, { target: { value: "2031-04-14" } });
    expect(onChange.mock.calls).toEqual([["2031-04-14"]]);
  });

  it("is saved as it stands when the field is left", () => {
    const { onChange, input } = field();
    fireEvent.change(input, { target: { value: "0203-04-14" } });
    fireEvent.blur(input);
    expect(onChange.mock.calls).toEqual([["0203-04-14"]]);
  });
});
