// Covers: Toolbar.tsx (the rich-text field's toolbar), toolsSlot.tsx (where it is drawn), ComponentView.tsx (the quote component inside the text)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { Json } from "../../../testing/fakeHost.js";
import { FieldStates, ScratchForm, formHost, statesHost, type FieldStatesProps, type Scratch } from "../../../testing/editorStory.js";
import { ids } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import type { ChosenWords } from "./chosenWords.js";
import { LinkPicker, type LinkAttrs } from "./LinkPicker.js";
import { NoPictures } from "./NoPictures.js";
import { TextToolsSlot } from "./toolsSlot.js";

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
 * scrolls; links through the link picker; components as nodes in the text, each with its own fields.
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

const box: Json = {
  key: "box",
  kind: "component",
  name: "Box",
  label: "Box",
  titleField: "title",
  fields: [
    { key: "title", kind: "text", label: "Title", constraints: { maxLength: 80 } },
    { key: "text", kind: "richText", label: "Text" },
  ],
};
const withNestedText = doc(
  p(text("Press / for lists, quotes and boxes.")),
  {
    type: "component",
    attrs: {
      key: "b1",
      componentType: "box",
      fields: {
        title: "Before you glue a chair",
        text: doc(
          {
            type: "bulletList",
            content: [
              { type: "listItem", content: [p(text("Turn it upside down."))] },
              { type: "listItem", content: [p(text("Close the door."))] },
              { type: "listItem", content: [p(text("C"))] },
            ],
          },
        ),
      },
    },
  },
);
const nestedScratch: Scratch = { fields: [{ key: "body", kind: "richText", label: "Text", components: ["box"] }], values: { body: withNestedText }, types: [box] };

/** A component whose own form has a rich-text field: its editor sits inside the outer text's editor. */
export const ComponentWithRichText: Story = {
  args: states,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={nestedScratch} />
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(nestedScratch) },
};

function LinkOpen({ text, link, gone }: { text: string; link: LinkAttrs | null; gone?: boolean }) {
  const [words, setWords] = useState<ChosenWords | null>({ spans: [{ from: 1, to: 1 + text.length }], text, link, gone: gone === true });
  const close = () => setWords(null);
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={nodeScratch}>
        {() => <LinkPicker words={words} targets={["landingPage"]} anchor={() => ({ left: 80, top: 60, right: 180, bottom: 80, scroller: null, tools: 0 })} onClose={close} onClosed={() => {}} onApply={close} onRemove={close} />}
      </ScratchForm>
    </StoryRouter>
  );
}

/** The link picker for chosen words: one box finds a page or takes an address. */
export const LinkPickerWords: Story = { args: states, render: () => <LinkOpen text="opening hours" link={null} />, parameters: { fakeHost: formHost(nodeScratch) } };

/** With nothing chosen it says that the page's title is put in, and Options has a text of one's own. */
export const LinkPickerNoWords: Story = { args: states, render: () => <LinkOpen text="" link={null} />, parameters: { fakeHost: formHost(nodeScratch) } };

/** With the caret in a link it says where the link leads, and changes or removes it. */
export const LinkPickerInLink: Story = {
  args: states,
  render: () => <LinkOpen text="our spring talk" link={{ kind: "external", href: "https://events.example.org/garden-talk", newTab: true }} />,
  parameters: { fakeHost: formHost(nodeScratch) },
};

/** Someone else changed the words while it was open: it says so, and links nothing. */
export const LinkPickerWordsGone: Story = { args: states, render: () => <LinkOpen text="opening hours" link={null} gone />, parameters: { fakeHost: formHost(nodeScratch) } };

const twoTexts: Scratch = { fields: [{ key: "intro", kind: "richText", label: "Introduction" }, { key: "body", kind: "richText", label: "Text" }], values: { intro: doc(p(text("Come and see the courtyard."))), body } };

function InStrip() {
  const [strip, setStrip] = useState<HTMLElement | null>(null);
  return (
    <StoryRouter path="/entries/sample">
      <TextToolsSlot element={strip}>
        <ScratchForm scratch={twoTexts} />
      </TextToolsSlot>
      <div ref={setStrip} data-testid="tools-strip" />
    </StoryRouter>
  );
}

/** The tools in a strip of the parent's, under the form: those of the text that has the focus, and none without one. */
export const ToolsInAStrip: Story = { args: states, render: () => <InStrip />, parameters: { fakeHost: formHost(twoTexts) } };

const pictureTypes: Json[] = [
  { key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt text" }] },
  { key: "figure", kind: "component", name: "Figure", label: "Picture with a caption", titleField: "caption", fields: [{ key: "image", kind: "asset", label: "Picture", targets: ["image"] }, { key: "caption", kind: "text", label: "Caption" }] },
];
const withPicture: Scratch = { fields: [{ key: "hero", kind: "asset", label: "Lead image", targets: ["image"], nullable: true }, { key: "body", kind: "richText", label: "Text", components: ["figure"] }], values: { hero: null, body }, types: pictureTypes };

/** A picture was pasted into a text, which holds none: where it goes instead. */
export const PictureNotTaken: Story = {
  args: states,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={withPicture}>{() => <NoPictures components={["figure"]} onInsert={() => undefined} onClose={() => undefined} />}</ScratchForm>
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(withPicture) },
};
