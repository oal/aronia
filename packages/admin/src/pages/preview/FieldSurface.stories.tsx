// Covers: FieldPopover.tsx, FieldDrawer.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useRef, useState, type ReactNode } from "react";
import { formHost, SAMPLE_ID, ScratchForm, type Scratch } from "../../../testing/editorStory.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { FormContext, useForm } from "../../editor/context.js";
import { PreviewChannel, type RegionRect } from "../../editor/preview/link.js";
import { FieldSurface, Question, type SurfaceControl } from "./FieldSurface.js";
import { en } from "../../i18n/en.js";
import { FieldDrawer } from "./FieldDrawer.js";

const doc = (text: string) => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text }] }] });

const scratch: Scratch = {
  localized: true,
  fields: [
    { key: "summary", kind: "text", label: "Summary", multiLine: true, nullable: true, localized: true, description: "One or two sentences for lists and search results." },
    { key: "body", kind: "richText", label: "Text", localized: true },
    { key: "sections", kind: "components", label: "Sections", localized: true, components: ["quote"] },
  ],
  values: {
    summary: "Bring your questions about spring planting: our gardener answers them over coffee.",
    body: doc("The talk is free, and there is coffee from half past five."),
    sections: [
      { key: "q1", type: "quote", fields: { text: "Plant in April, and the courtyard is green by June.", by: "Ingrid Berg" } },
      { key: "q2", type: "quote", fields: { text: "The best time to plant a tree was twenty years ago.", by: "A proverb" } },
    ],
  },
  types: [
    {
      key: "quote",
      kind: "component",
      name: "Quote",
      label: "Quote",
      titleField: "text",
      fields: [
        { key: "text", kind: "text", label: "Quotation", multiLine: true },
        { key: "by", kind: "text", label: "Said by", nullable: true },
      ],
    },
  ],
};

interface SurfaceProps {
  /** The field or list item open. */
  path: string;
  /** Where its region is on the page. */
  rect: RegionRect;
  /** Why nothing can be changed, or null. */
  why: string | null;
}

/** The fields shown read-only, as the page's session has them when someone else holds the entry. */
function Locked({ locked, children }: { locked: boolean; children: ReactNode }) {
  const form = useForm();
  return locked ? <FormContext.Provider value={{ ...form, readOnly: true }}>{children}</FormContext.Provider> : children;
}

function Surface({ path: first, rect, why }: SurfaceProps) {
  const [path, setPath] = useState(first);
  const [channel] = useState(() => new PreviewChannel("https://www.example.com"));
  const control = useRef<SurfaceControl>(null);
  return (
    <StoryRouter path="/preview">
      <ScratchForm scratch={scratch}>
        {({ type, target }) => (
          <Locked locked={why !== null}>
            <FieldSurface
              open={{ key: SAMPLE_ID, path, region: { path: first, locale: "en", rect }, from: "page" }}
              type={type}
              target={target}
              channel={channel}
              why={why}
              said=""
              control={control}
              onWiden={setPath}
              onEditor={() => undefined}
              onClose={() => setPath(first)}
            />
          </Locked>
        )}
      </ScratchForm>
    </StoryRouter>
  );
}

const beside: RegionRect = { x: 40, y: 60, width: 320, height: 120 };

/**
 * A field opened over the full-screen preview (M23): the form's own rows, beside the region on the page, in a dialog
 * where that would cover it, and in a drawer on a phone. Change something and press Escape: it asks what to do.
 */
const meta = {
  title: "Preview/Field over the page",
  component: Surface,
  args: { path: "summary", rect: beside, why: null },
  parameters: { layout: "fullscreen", fakeHost: formHost(scratch), docs: { story: { inline: false, height: "620px" } } },
} satisfies Meta<typeof Surface>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A popover beside the region. */
export const Popover: Story = {};

/** Formatted text takes a wider one. */
export const FormattedText: Story = { args: { path: "body" } };

/** A list item's fields, with the way to its whole list. */
export const ListItem: Story = { args: { path: "sections[k:q1]" } };

/** A region that fills the page leaves no room beside it: a modal dialog. */
export const AsADialog: Story = { args: { path: "sections[k:q1]", rect: { x: 0, y: 0, width: 4000, height: 4000 } } };

/** Someone else has the entry: read-only, with why. */
export const ReadOnly: Story = { args: { why: "Kari Nordmann is editing this, so it can only be read here." } };

/** The person's editing came with a role from an identity provider that doesn't count now. */
export const RolesNotCounting: Story = { args: { why: en["fullScreen.field.signInAgain"].replaceAll("{provider}", "Example SSO") } };

/** What each part of a drawer is, without a phone around it. */
function Drawer({ asking, changed }: { asking: "changes" | "unfinished" | null; changed: boolean }) {
  const root = useRef<HTMLDivElement>(null);
  const nothing = () => undefined;
  return (
    <ScratchForm scratch={scratch}>
      {({ type }) => (
        <FieldDrawer
          root={root}
          titleId="field-surface-title"
          title="Summary"
          crumb={null}
          editor={null}
          rows={<Row field={type.fields[0]!} />}
          question={asking ? <Question about={asking} onKeep={nothing} onUndo={changed ? nothing : null} onGoOn={nothing} /> : null}
          saving={null}
          undo={changed ? nothing : null}
          done={nothing}
          wide={false}
          switched={false}
        />
      )}
    </ScratchForm>
  );
}

function Row({ field }: { field: Parameters<ReturnType<typeof useForm>["renderField"]>[0] }) {
  const form = useForm();
  return (
    <div className="field-surface-rows editor-form" data-one="">
      <div className="form-fields">{form.renderField(field, { type: "sample" }, field.key, { depth: 0 })}</div>
    </div>
  );
}

type DrawerStory = StoryObj<Parameters<typeof Drawer>[0]>;
const phone = { viewport: { defaultViewport: "mobile1" } };

/** The drawer on a phone: its handle (drag or tap) makes it taller, a swipe down closes it. */
export const DrawerOnAPhone: DrawerStory = { render: () => <Drawer asking={null} changed />, parameters: phone };

/** Escape with changes asks in the surface itself. */
export const KeepYourChanges: DrawerStory = { render: () => <Drawer asking="changes" changed />, parameters: phone };

/** Something typed that isn't a value yet (a tag not added, "12x" in a number) is in no draft: closing asks first. */
export const NotFinished: DrawerStory = { render: () => <Drawer asking="unfinished" changed={false} />, parameters: phone };
