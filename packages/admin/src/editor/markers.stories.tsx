// Covers: markers.tsx (the conflict markers over the scratch form)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { ago } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";

const scratch: Scratch = {
  fields: [
    { key: "title", kind: "text", label: "Title", required: true },
    { key: "summary", kind: "text", label: "Summary", multiLine: true, nullable: true },
  ],
  values: { title: "Garden talk in April", summary: "Bring your questions about spring planting: our gardener answers them over coffee." },
  sys: {
    conflicts: [
      {
        field: "summary",
        base: null,
        published: null,
        theirs: "Questions about spring planting? Our gardener answers them over coffee, free for everyone.",
        mine: "Bring your questions about spring planting: our gardener answers them over coffee.",
        at: ago(25),
        locale: null,
      },
    ],
  },
};

const kariOne = { id: "0195f3b0-0000-7000-8000-0000000000b1", type: "author", sys: { title: "Kari", url: "/authors/kari-nordmann" } };
const kariTwo = { id: "0195f3b0-0000-7000-8000-0000000000b2", type: "author", sys: { title: "Kari", url: "/authors/kari-hansen" } };

const referenceConflict: Scratch = {
  fields: [
    { key: "title", kind: "text", label: "Title", required: true },
    { key: "speaker", kind: "ref", targets: ["author"], label: "Speaker", nullable: true },
    { key: "hosts", kind: "refs", targets: ["author"], label: "Hosts", default: [] },
  ],
  types: [{ key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] }],
  values: { title: "Garden talk in April", speaker: kariOne, hosts: [kariOne] },
  sys: {
    conflicts: [
      { field: "speaker", base: null, published: null, theirs: kariTwo, mine: kariOne, at: ago(25), locale: null },
      { field: "hosts", base: null, published: null, theirs: [kariTwo], mine: [kariOne], at: ago(20), locale: null },
    ],
  },
};

function Markers({ width, scratch: chosen = scratch }: { width: "wide" | "inspector"; scratch?: Scratch }) {
  return (
    <StoryRouter path="/entries/sample">
      <div className={width === "wide" ? "story-wide" : "story-inspector story-pad"}>
        <ScratchForm scratch={chosen} />
      </div>
    </StoryRouter>
  );
}

/**
 * A conflict marker: a publish changed a field the draft changed too. An amber box on the field with both values side by
 * side, Keep mine and Use theirs (drafts.resolveConflicts); stacked when the column is narrow (the Canvas inspector).
 * A conflict while saving (someone wrote meanwhile) shows the same way, with Keep yours and Take theirs.
 */
const meta = {
  title: "Editor/Conflict markers",
  component: Markers,
  args: { width: "wide" },
  parameters: { fakeHost: formHost(scratch) },
} satisfies Meta<typeof Markers>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Side by side, in the narrow arrangement's column. */
export const SideBySide: Story = {};

/** Stacked, in the Canvas inspector's column. */
export const Stacked: Story = { args: { width: "inspector" } };

/**
 * A marker on a reference and a reference list, with the stubs the host sends: both sides show their title, and their
 * address where two titles are the same (#617's rule).
 */
export const ReferenceConflict: Story = { args: { scratch: referenceConflict }, parameters: { fakeHost: formHost(referenceConflict) } };
