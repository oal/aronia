// Type tests for the public API: EditorProps names null, not undefined, for an empty field, SelectField keeps
// the editor's own value type, plurals are chosen from English's keys, and the section components take their own props.
import { describe, expectTypeOf, it } from "vitest";
import {
  Badge,
  Button,
  Dialog,
  DocumentPage,
  Drawer,
  Notice,
  SectionTabs,
  SelectField,
  TextAreaField,
  useMessages,
  type AdminIconName,
  type EditorProps,
  type MessageCatalogs,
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

function checksComponents() {
  const link = SectionTabs;
  void link;
  return (
    <>
      <Button icon="inbox" tip="Open forms" testId="forms" variant="primary">
        Open
      </Button>
      <Notice tone="info" testId="note">
        Saved.
      </Notice>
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
      <SectionTabs
        label="Form sections"
        tabs={[{ label: "Inbox", path: ["f1"], count: 2, current: true }]}
        link={(props) => <a href="#inbox">{props.children}</a>}
      />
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
        label="No adapter"
        tabs={[]}
        // @ts-expect-error SectionTabs needs its link adapter
        link={undefined}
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
    expectTypeOf(checksComponents).toBeFunction();
  });
});
