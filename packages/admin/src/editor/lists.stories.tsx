// Covers: lists.tsx, ItemCard.tsx, FieldProblems.tsx (the list editors builtins.ts registers, through the scratch form)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import { useState } from "react";
import type { Json } from "../../testing/fakeHost.js";
import { FieldStates, formHost, ScratchForm, statesHost, type FieldStatesProps, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";

function Field(props: FieldStatesProps) {
  return (
    <StoryRouter path="/entries/sample">
      <FieldStates {...props} />
    </StoryRouter>
  );
}

const components: Json[] = [
  { key: "hero", kind: "component", name: "Hero", label: "Hero", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline", required: true }, { key: "lead", kind: "text", label: "Lead", multiLine: true, nullable: true }] },
  { key: "quote", kind: "component", name: "Quote", label: "Quote", fields: [{ key: "text", kind: "text", label: "Quotation", multiLine: true }, { key: "by", kind: "text", label: "Said by", nullable: true }] },
];
const objects: Json[] = [
  { name: "Session", fields: [{ key: "title", kind: "text", label: "Title", required: true }, { key: "starts", kind: "time", label: "Starts", nullable: true }] },
  { name: "SeoMeta", fields: [{ key: "title", kind: "text", label: "Title", nullable: true, constraints: { maxLength: 60 } }, { key: "description", kind: "text", label: "Description", multiLine: true, nullable: true }] },
];

/**
 * Lists of components and objects, one object and one component (registered in builtins.ts), each in its four states.
 * Items are written by key: adding, moving and removing are list operations, never the whole list again. An item folds
 * to its summary line.
 */
const meta = {
  title: "Editor/Fields/Lists",
  component: Field,
  parameters: { layout: "padded" },
} satisfies Meta<typeof Field>;

export default meta;
type Story = StoryObj<typeof meta>;

function story(props: FieldStatesProps): Story {
  return { args: props, parameters: { fakeHost: statesHost(props) } };
}

export const Components = story({
  label: "Sections",
  field: { kind: "components", components: ["hero", "quote"], default: [] },
  value: [
    { key: "k1", type: "hero", fields: { headline: "Talk and coffee in the garden", lead: "Our gardener answers your questions about spring planting." } },
    { key: "k2", type: "quote", fields: { text: "The best time to plant a tree was twenty years ago.", by: "A proverb" } },
  ],
  problem: "Sections holds at most 8 items.",
  types: components,
});

const refused: Scratch = {
  fields: [{ key: "sections", kind: "components", label: "Sections", components: ["quote"], default: [] }],
  values: {
    sections: [
      { key: "k1", type: "hero", fields: { headline: "Talk and coffee in the garden", lead: null } },
      { key: "k2", type: "quote", fields: { text: "The best time to plant a tree was twenty years ago.", by: "A proverb" } },
    ],
  },
  checked: [{ field: "sections[k:k1]", message: "'sections' doesn't allow the component type 'hero'" }],
  types: components,
};

/** A problem with an item itself (a component of a type the list no longer takes): on its card, collapsed or open. */
export const ItemProblem: Story = {
  args: { field: { kind: "components" }, label: "Sections", value: null, problem: "" },
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={refused} />
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(refused) },
};

export const Component = story({
  label: "Hero",
  field: { kind: "component", components: ["hero"], nullable: true },
  value: { key: "k3", type: "hero", fields: { headline: "Garden talk in April", lead: null } },
  problem: "Headline is required.",
  types: components,
});

export const Objects = story({
  label: "Programme",
  field: { kind: "objects", object: "Session", default: [] },
  value: [
    { key: "s1", fields: { title: "Welcome and coffee", starts: "17:30" } },
    { key: "s2", fields: { title: "Spring planting", starts: "18:00" } },
  ],
  problem: "Programme needs at least one session.",
  objects,
});

export const OneObject = story({
  label: "Search engines",
  field: { kind: "object", object: "SeoMeta" },
  value: { title: "Garden talk in April", description: "A talk about spring planting at the library." },
  problem: "Title is longer than 60 characters.",
  objects,
});

const input = (key: string, text: string, shortName: string) => ({ key, type: "checklistItem", sys: { ref: null }, fields: { text, shortName } });

function matchedScratch(options: { missing?: boolean; limited?: boolean }): Scratch {
  return {
    localized: true,
    fields: [{ key: "items", kind: "components", label: "Items", localized: true, matched: true, components: ["checklistItem"], default: [] }],
    types: [
      {
        key: "checklistItem",
        kind: "component",
        name: "Item",
        label: "Item",
        fields: [
          { key: "text", kind: "text", label: "Text", required: true },
          { key: "shortName", kind: "text", label: "Short name", matchedInvariant: true, nullable: true },
        ],
      },
    ],
    values: {
      items: [input("a1", options.missing ? "" : "Passport", "first"), input("a2", "Tickets", "second")],
    },
    otherLanguages: ["nb"],
    otherValues: { nb: { items: [input("a1", "Pass", "first"), input("a2", "Billetter", "second")] } },
    ...(options.limited ? { sys: { rights: { variant: ["content.write", "content.publish"], invariant: [] } } } : {}),
  };
}

function MatchedList({ options }: { options: { missing?: boolean; limited?: boolean } }) {
  const [scratch] = useState(() => matchedScratch(options));
  return (
    <StoryRouter path="/entries/sample">
      <div className="story-form">
        <ScratchForm scratch={scratch} />
      </div>
    </StoryRouter>
  );
}

/** A matched list in another language: the empty field shows the other language's text beside it as a hint. */
export const MatchedWithHint: Story = {
  args: { field: { kind: "text" }, label: "Label", value: null, problem: "" },
  render: () => <MatchedList options={{ missing: true }} />,
  parameters: { fakeHost: formHost(matchedScratch({ missing: true })) },
};

/** A grant limited to this language: the texts stay editable, the add, move and remove controls are off and say why. */
export const MatchedLimited: Story = {
  args: { field: { kind: "text" }, label: "Label", value: null, problem: "" },
  render: () => <MatchedList options={{ limited: true }} />,
  parameters: { fakeHost: formHost(matchedScratch({ limited: true })) },
};

/** Removing an item another language has text in asks first, naming that language and History. */
export const MatchedRemoveQuestion: Story = {
  args: { field: { kind: "text" }, label: "Label", value: null, problem: "" },
  render: () => <MatchedList options={{}} />,
  parameters: { fakeHost: formHost(matchedScratch({})) },
  play: async () => {
    const body = within(document.body);
    await userEvent.click(await body.findByRole("button", { name: /Remove Item: Tickets/ }));
    await expect(await body.findByRole("alertdialog")).toBeTruthy();
  },
};
