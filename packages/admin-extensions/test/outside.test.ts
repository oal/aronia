// Outside the admin, the package gives types and constants; using anything the admin provides throws a clear error.
import { describe, expect, it } from "vitest";
import {
  ADMIN_EXTENSIONS_API_VERSION,
  Badge,
  Button,
  CheckboxField,
  Dialog,
  DocumentPage,
  DocumentPart,
  Drawer,
  EmptyDocument,
  EntryLink,
  FieldProblems,
  FilterChoice,
  Icon,
  ListPage,
  Loading,
  NotFound,
  NothingMatches,
  Notice,
  ProblemNotice,
  SectionLink,
  SectionTabs,
  SelectField,
  SiteName,
  TextAreaField,
  TextInputField,
  TimeField,
  Toast,
  confirmed,
  defineExtension,
  dryRun,
  dryRunOutdated,
  isAroniaError,
  isSignInRequired,
  useActorName,
  useAdminLanguage,
  useAuthoring,
  useChangeCount,
  useChosenSite,
  useFormats,
  useLeaveQuestion,
  useMe,
  useMessages,
  useNewEntry,
  useNewRedirect,
  useRefreshAdmin,
  useSectionNavigate,
  useWorkingIn,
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
    expect(() => TextAreaField({ label: "Text", value: "", onChange: () => undefined })).toThrow(outside);
    expect(() => Badge({ children: "Live" })).toThrow(outside);
    expect(() => Loading({ label: "Loading" })).toThrow(outside);
    expect(() => ProblemNotice({ error: new Error("x") })).toThrow(outside);
    expect(() => DocumentPage({ title: "Forms" })).toThrow(outside);
    expect(() => ListPage({ title: "Branches", filters: { active: 0, onClear: () => undefined } })).toThrow(outside);
    expect(() => FilterChoice({ label: "Show", value: "all", options: [{ id: "all", label: "All" }], onChange: () => undefined })).toThrow(outside);
    expect(() => DocumentPart({ id: "a", title: "A", children: null })).toThrow(outside);
    expect(() => EmptyDocument({ icon: "inbox", title: "Nothing" })).toThrow(outside);
    expect(() => NothingMatches({ icon: "search", title: "Nothing matches" })).toThrow(outside);
    expect(() => SectionTabs({ label: "Tabs", tabs: [] })).toThrow(outside);
    expect(() => Dialog({ title: "Title", onClose: () => undefined })).toThrow(outside);
    expect(() => Drawer({ labelledBy: "title", onClose: () => undefined })).toThrow(outside);
    expect(() => Toast({ message: null, onClose: () => undefined })).toThrow(outside);
    expect(() => Icon({ name: "inbox" })).toThrow(outside);
    expect(() => SiteName({ site: "main" })).toThrow(outside);
    expect(() => NotFound()).toThrow(outside);
    expect(() => SectionLink({ path: ["a"], children: "A" })).toThrow(outside);
    expect(() => useSectionNavigate()).toThrow(outside);
    expect(() => useChosenSite()).toThrow(outside);
    expect(() => useWorkingIn()).toThrow(outside);
    expect(() => useChangeCount()).toThrow(outside);
    expect(() => useRefreshAdmin()).toThrow(outside);
    expect(() => EntryLink({ id: "e-1", children: "E" })).toThrow(outside);
    expect(() => useNewEntry("pages")).toThrow(outside);
    expect(() => useNewEntry(["article"])).toThrow(outside);
    expect(() => useNewRedirect()).toThrow(outside);
    expect(() => useLeaveQuestion(true, { title: "Leave?", text: "Unsaved", stay: "Stay", leave: "Leave" })).toThrow(outside);
    expect(() => useMe()).toThrow(outside);
    expect(() => useActorName()).toThrow(outside);
    expect(() => useFormats()).toThrow(outside);
    expect(() => dryRun({} as never, "access.mine", {})).toThrow(outside);
    expect(() => confirmed("token")).toThrow(outside);
    expect(() => dryRunOutdated(new Error("x"))).toThrow(outside);
    expect(() => isSignInRequired(new Error("x"))).toThrow(outside);
  });

  it("exports the client's isAroniaError as it is", () => {
    expect(isAroniaError(new Error("plain"))).toBe(false);
  });

  it("names the function that was used", () => {
    expect(() => defineExtension({ editors: {} })).toThrow(/^defineExtension:/);
    expect(() => Button({})).toThrow(/^Button:/);
    expect(() => useMessages({ en: {} })).toThrow(/^useMessages:/);
    expect(() => Dialog({ title: "Title", onClose: () => undefined })).toThrow(/^Dialog:/);
    expect(() => ListPage({ title: "Branches", filters: { active: 0, onClear: () => undefined } })).toThrow(/^ListPage:/);
    expect(() => FilterChoice({ label: "Show", value: "all", options: [{ id: "all", label: "All" }], onChange: () => undefined })).toThrow(/^FilterChoice:/);
    expect(() => NothingMatches({ icon: "search", title: "Nothing matches" })).toThrow(/^NothingMatches:/);
    expect(() => useFormats()).toThrow(/^useFormats:/);
    expect(() => useNewEntry("pages")).toThrow(/^useNewEntry:/);
    expect(() => useNewRedirect()).toThrow(/^useNewRedirect:/);
  });
});
