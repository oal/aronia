// Type tests for the public API: EditorProps names null, not undefined, for an empty field, SelectField keeps
// the editor's own value type, plurals are chosen from English's keys, and the section components take their own props.
import { describe, expectTypeOf, it } from "vitest";
import {
  Badge,
  Button,
  Dialog,
  DocumentPage,
  Drawer,
  EntryLink,
  Notice,
  SectionLink,
  SectionTabs,
  SelectField,
  TextAreaField,
  useChangeCount,
  useChosenSite,
  useMessages,
  useNewEntry,
  useNewRedirect,
  useRefreshAdmin,
  useSectionNavigate,
  useWorkingIn,
  type AdminIconName,
  type EditorProps,
  type MadeEntry,
  type MessageCatalogs,
  type NewEntryValues,
  type NewRedirectValues,
  type OpenNewEntry,
  type OpenNewRedirect,
  type Translate,
} from "../src/index.js";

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

const catalogs = {
  en: {
    items: { one: "{count} item", other: "{count} items" },
    hello: "Hello {name}",
  },
  nb: {
    items: { one: "{count} element", other: "{count} elementer" },
    hello: "Hei {name}",
    onlyNorwegian: "Bare norsk",
  },
} as const satisfies MessageCatalogs;

function checksTranslations(t: Translate<typeof catalogs>): void {
  t("items", { count: 1 });
  t("hello", { name: "Ada" });
  // @ts-expect-error a key missing in English is not a key, even when another language has it
  t("onlyNorwegian");
  // @ts-expect-error a plural's count is a number
  t("items", { count: "one" });
  // @ts-expect-error a placeholder is required
  t("hello");
}

function checksInlineCatalog() {
  const t = useMessages({ en: { hello: "Hello {name}" } });
  t("hello", { name: "Ada" });
  // @ts-expect-error a catalog written in the call keeps its placeholder
  t("hello");
}

function checksSectionChoices() {
  const chosen = useChosenSite();
  const working = useWorkingIn();
  const refresh = useRefreshAdmin();
  const go = useSectionNavigate();
  const count: number = useChangeCount();
  void chosen.sites.map((site) => site.label);
  // @ts-expect-error layerFor needs the entry: null for a new one, or its id
  void working.layerFor();
  // @ts-expect-error the refresh function needs the layer: a changeset's id or null
  void refresh();
  void working.layerFor(null);
  void working.layerFor("e-1");
  void working.layerShown(null);
  refresh(null);
  refresh("c-1");
  go([], {}, { replace: true });
  go(["week"], { open: "true" }, { replace: false });
  void count;
}

function checksCreateDialogs() {
  const newPage: OpenNewEntry | null = useNewEntry("pages");
  const newEntry: OpenNewEntry | null = useNewEntry(["article", "eventPage"]);
  const newRedirect: OpenNewRedirect | null = useNewRedirect();
  const pageValues: NewEntryValues = { heading: "New page", title: "Hours", locale: "en" };
  const redirectValues: NewRedirectValues = {
    path: "/hours",
    locale: null,
    suggestion: { id: "e-1", type: "landingPage", title: "Opening hours", note: "Closest page preselected." },
  };
  const made: Promise<MadeEntry | null> = newPage!({ heading: "New page" });
  const fromRedirect: Promise<MadeEntry | null> = newRedirect!({ path: "/hours" });
  void newEntry;
  void made;
  void fromRedirect;
  void pageValues;
  void redirectValues;
  // @ts-expect-error a heading is required
  void newPage!({});
  // @ts-expect-error a redirect needs its path
  void newRedirect!({});
  const entry = null as unknown as MadeEntry;
  // @ts-expect-error a MadeEntry is read-only
  entry.id = "e-1";
}

function checksComponents() {
  return (
    <>
      <Button icon="inbox" tip="Open forms" testId="forms" variant="primary">
        Open
      </Button>
      <Button icon="trash" tip="Delete" />
      <Button icon="trash" aria-label="Delete" />
      {/* @ts-expect-error an icon-only button needs a tip or an aria-label */}
      <Button icon="trash" />
      <Button variant={undefined} size={undefined} tip={undefined}>
        Save
      </Button>
      <Notice tone="info" testId={undefined} role={undefined} title={undefined}>
        Saved.
      </Notice>
      <Notice tone="info" testId="note">
        Saved.
      </Notice>
      <Notice
        tone="warning"
        testId="failed"
        // @ts-expect-error reason is not part of the public Notice
        reason="sendFailed"
      >
        The email failed.
      </Notice>
      <SectionLink path={["week"]} variant="primary" size="sm" icon="plus">
        Add week
      </SectionLink>
      <SectionLink path={["week"]}>Plain week</SectionLink>
      <EntryLink id="e-1" variant="secondary" icon="external" tip="Open entry" />
      {/* @ts-expect-error an icon-only link needs a tip or an aria-label */}
      <SectionLink path={["week"]} icon="trash" />
      {/* @ts-expect-error an icon-only link needs a tip or an aria-label */}
      <EntryLink id="e-1" icon="trash" />
      <Badge tone="success" testId="badge">
        Live
      </Badge>
      <TextAreaField label="Message" value="" onChange={() => undefined} rows={4} />
      <DocumentPage title="Forms" trail={[{ label: "Start" }]} description="All forms" badge={<Badge>Draft</Badge>} mainAction={<Button>New</Button>}>
        <p>Body</p>
      </DocumentPage>
      <Dialog title="Delete?" onClose={() => undefined} role="alertdialog" testId="delete">
        <p>It goes away.</p>
      </Dialog>
      <Drawer labelledBy="drawer-title" onClose={() => undefined} testId="drawer">
        <h2 id="drawer-title">One form</h2>
      </Drawer>
      <Drawer title="One form" description="Today" actions={<Button>Save</Button>} onClose={() => undefined} />
      {/* @ts-expect-error a drawer has a title, or the id of a heading it holds */}
      <Drawer onClose={() => undefined} />
      {/* @ts-expect-error not both */}
      <Drawer title="One form" labelledBy="drawer-title" onClose={() => undefined} />
      <SectionTabs label="Form sections" tabs={[{ label: "Inbox", path: ["f1"], exact: true, count: 2, testId: "inbox" }]} />
      <Button
        // @ts-expect-error className is not part of the public Button
        className="button"
      >
        No
      </Button>
      <Button
        // @ts-expect-error the icon must be one of the admin's names
        icon="not-an-icon"
      >
        No
      </Button>
      <Dialog
        title="No"
        onClose={() => undefined}
        // @ts-expect-error className is not part of the public Dialog
        className="dialog"
      >
        No
      </Dialog>
      <SectionTabs
        label="No current tab"
        tabs={[
          {
            label: "Inbox",
            // @ts-expect-error the current tab follows the address, not the tab
            current: true,
          },
        ]}
      />
    </>
  );
}

describe("the public types", () => {
  it("types an editor's value and SelectField with the field's own value type", () => {
    expectTypeOf(SizeEditor).toBeFunction();
    expectTypeOf<EditorProps<"s" | "m">["value"]>().toEqualTypeOf<"s" | "m" | null>();
    expectTypeOf<EditorProps<"s" | "m">["onChange"]>().toEqualTypeOf<(value: "s" | "m" | null) => void>();
  });

  it("takes plural catalogs and keeps the English catalog's keys", () => {
    expectTypeOf(useMessages<typeof catalogs>).toBeFunction();
    expectTypeOf<Translate<typeof catalogs>>().toBeFunction();
    expectTypeOf<"inbox">().toMatchTypeOf<AdminIconName>();
    expectTypeOf(checksTranslations).toBeFunction();
    expectTypeOf(checksInlineCatalog).toBeFunction();
    expectTypeOf(checksSectionChoices).toBeFunction();
    expectTypeOf(checksCreateDialogs).toBeFunction();
    expectTypeOf(checksComponents).toBeFunction();
  });
});
