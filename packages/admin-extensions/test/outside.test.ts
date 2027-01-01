// Outside the admin, the package gives types and constants; using anything the admin provides throws a clear error.
import { describe, expect, it } from "vitest";
import {
  ADMIN_EXTENSIONS_API_VERSION,
  Button,
  CheckboxField,
  EntryLink,
  FieldProblems,
  Notice,
  SectionLink,
  useLeaveQuestion,
  useSectionNavigate,
  SelectField,
  TextInputField,
  TimeField,
  defineExtension,
  useAdminLanguage,
  useAuthoring,
  useMessages,
} from "../src/index.js";

const outside = /@aronia-cms\/admin-extensions can only be used inside the Aronia admin/;

describe("the public package outside the admin", () => {
  it("names the API version", () => {
    expect(ADMIN_EXTENSIONS_API_VERSION).toBe(1);
  });

  it("throws a clear error from every function the admin provides", () => {
    expect(() => defineExtension({ editors: {} })).toThrow(outside);
    expect(() => useAdminLanguage()).toThrow(outside);
    expect(() => useAuthoring()).toThrow(outside);
    expect(() => useMessages({ en: { hello: "Hello" } })).toThrow(outside);
    expect(() => Button({ children: "Save" })).toThrow(outside);
    expect(() => TextInputField({ label: "Name", value: "", onChange: () => undefined })).toThrow(outside);
    expect(() => TimeField({ label: "Opens", value: null, onChange: () => undefined })).toThrow(outside);
    expect(() => FieldProblems({ problems: [] })).toThrow(outside);
    expect(() => SelectField({ label: "Kind", value: "a", onChange: () => undefined, options: [{ id: "a", label: "A" }] })).toThrow(outside);
    expect(() => CheckboxField({ isSelected: false, onChange: () => undefined, children: "Yes" })).toThrow(outside);
    expect(() => Notice({ tone: "info", children: "Note" })).toThrow(outside);
    expect(() => SectionLink({ path: ["a"], children: "A" })).toThrow(outside);
    expect(() => useSectionNavigate()).toThrow(outside);
    expect(() => EntryLink({ id: "e-1", children: "E" })).toThrow(outside);
    expect(() => useLeaveQuestion(true, { title: "Leave?", text: "Unsaved", stay: "Stay", leave: "Leave" })).toThrow(outside);
  });

  it("names the function that was used", () => {
    expect(() => defineExtension({ editors: {} })).toThrow(/^defineExtension:/);
    expect(() => Button({})).toThrow(/^Button:/);
    expect(() => useMessages({ en: {} })).toThrow(/^useMessages:/);
  });
});
