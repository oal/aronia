// Type tests for the public API: EditorProps names null, not undefined, for an empty field, and SelectField keeps
// the editor's own value type.
import { describe, expectTypeOf, it } from "vitest";
// @ts-expect-error AdminIconName is not part of this branch's public API.
import type { AdminIconName } from "../src/index.js";
import { SelectField, type EditorProps } from "../src/index.js";

function SizeEditor({ id, label, describedBy, value, onChange, readOnly, invalid }: EditorProps<"s" | "m">) {
  return (
    <SelectField<"s" | "m">
      id={id}
      label={label}
      hideLabel
      describedBy={describedBy}
      isReadOnly={readOnly}
      isInvalid={invalid}
      value={value ?? "s"}
      onChange={(next) => onChange(next)}
      options={[
        { id: "s", label: "Small" },
        { id: "m", label: "Medium" },
      ]}
    />
  );
}

describe("the public types", () => {
  it("types an editor's value and SelectField with the field's own value type", () => {
    expectTypeOf(SizeEditor).toBeFunction();
    expectTypeOf<EditorProps<"s" | "m">["value"]>().toEqualTypeOf<"s" | "m" | null>();
    expectTypeOf<EditorProps<"s" | "m">["onChange"]>().toEqualTypeOf<(value: "s" | "m" | null) => void>();
  });
});
