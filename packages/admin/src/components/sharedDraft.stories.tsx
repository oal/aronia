import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, ids, libraryHost } from "../../testing/fixtures.js";
import { AddToChangesetButton, SharedOnlyChip } from "./sharedDraft.js";

function SharedOnly() {
  return (
    <div className="story-row">
      <span>Opening hours</span>
      <SharedOnlyChip />
      <AddToChangesetButton entry={ids.hours} changeset={changesets.april} title="Opening hours" />
    </div>
  );
}

/**
 * In a changeset's view, an entry that exists only as a shared draft (not yet in the changeset): its chip says so, and
 * Add to changeset brings its shared draft in (changesets.addEntry from the shared draft).
 */
const meta = {
  title: "Content/Shared draft only",
  component: SharedOnly,
  parameters: { fakeHost: libraryHost(), workingIn: changesets.april },
} satisfies Meta<typeof SharedOnly>;

export default meta;
type Story = StoryObj<typeof meta>;

export const InAChangeset: Story = {};
