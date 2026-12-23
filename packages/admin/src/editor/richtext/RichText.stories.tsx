// Covers: Toolbar.tsx (the rich-text field's toolbar), ComponentView.tsx (the quote component inside the text)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { Json } from "../../../testing/fakeHost.js";
import { FieldStates, ScratchForm, formHost, statesHost, type FieldStatesProps, type Scratch } from "../../../testing/editorStory.js";
import { ids } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { LinkDialog, type LinkAttrs } from "./LinkDialog.js";

function Field(props: FieldStatesProps) {
  return (
    <StoryRouter path="/entries/sample">
      <FieldStates {...props} />
    </StoryRouter>
  );
}

const doc = (...content: Json[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content });
const p = (...content: Json[]): Json => ({ type: "paragraph", content });
const text = (value: string, marks?: Json[]): Json => (marks ? { type: "text", text: value, marks } : { type: "text", text: value });

const quote: Json = { key: "quote", kind: "component", name: "Quote", label: "Quote", titleField: "text", fields: [{ key: "text", kind: "text", label: "Quotation", multiLine: true }, { key: "by", kind: "text", label: "Said by", nullable: true }] };

const body = doc(
  { type: "heading", attrs: { level: 2 }, content: [text("What to bring")] },
  p(text("Bring your "), text("questions", [{ type: "bold" }]), text(" and a cutting or two. Read about our "), text("opening hours", [{ type: "link", attrs: { kind: "internal", ref: { id: ids.hours, type: "landingPage", sys: { title: "Opening hours" } } } }]), text(" before you come.")),
  { type: "bulletList", content: [{ type: "listItem", content: [p(text("Gloves"))] }, { type: "listItem", content: [p(text("A notebook"))] }] },
);

const withComponent = doc(
  p(text("Our gardener has looked after the library's courtyard for twelve years.")),
  { type: "component", attrs: { key: "q1", componentType: "quote", fields: { text: "Plant in April, and the courtyard is green by June.", by: "Ingrid Berg" } } },
  p(text("This spring she shares what she has learnt.")),
);

/**
 * Rich text (TipTap on the document format, so nothing converts): the toolbar above the text, sticky while the field
 * scrolls; links through the link dialog; components as nodes in the text, each with its own fields.
 */
const meta = {
  title: "Editor/Fields/Rich text",
  component: Field,
  parameters: { layout: "padded" },
} satisfies Meta<typeof Field>;

export default meta;
type Story = StoryObj<typeof meta>;

const states: FieldStatesProps = { label: "Text", field: { kind: "richText", components: ["quote"] }, value: body, problem: "Text is longer than 20 000 characters.", types: [quote] };

/** The field in its four states, with the toolbar. */
export const States: Story = { args: states, parameters: { fakeHost: statesHost(states) } };

const nodeScratch: Scratch = { fields: [{ key: "body", kind: "richText", label: "Text", components: ["quote"] }], values: { body: withComponent }, types: [quote] };

/** A component node in the text: its type, its fields in place, and moving or removing it. */
export const ComponentNode: Story = {
  args: states,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={nodeScratch} />
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(nodeScratch) },
};

function LinkOpen({ current }: { current: LinkAttrs | null }) {
  const [open, setOpen] = useState(true);
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={nodeScratch}>
        {() => <LinkDialog isOpen={open} onOpenChange={setOpen} current={current} needsText={current === null} targets={["landingPage"]} onApply={() => setOpen(false)} onRemove={() => setOpen(false)} />}
      </ScratchForm>
    </StoryRouter>
  );
}

/** The link dialog for a new link: its text, and an address or an entry with a page. */
export const LinkDialogNew: Story = { args: states, render: () => <LinkOpen current={null} />, parameters: { fakeHost: formHost(nodeScratch) } };

/** The link dialog over a link the cursor is in: change it or remove it. */
export const LinkDialogEdit: Story = {
  args: states,
  render: () => <LinkOpen current={{ kind: "external", href: "https://events.example.org/garden-talk", newTab: true }} />,
  parameters: { fakeHost: formHost(nodeScratch) },
};
