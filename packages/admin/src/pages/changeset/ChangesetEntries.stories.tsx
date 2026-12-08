import type { Meta, StoryObj } from "@storybook/react-vite";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { changesetHost, changesets, changesetView } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { ChangesetEntries } from "./ChangesetEntries.js";

type View = AuthoringResult<"changesets.get">;

function Entries({ id, canAdd, canRemove }: { id: string; canAdd: boolean; canRemove: boolean }) {
  return (
    <StoryRouter path={`/changesets/${id}`}>
      <ChangesetEntries view={changesetView(id) as unknown as View} canAdd={canAdd} canRemove={canRemove} />
    </StoryRouter>
  );
}

/**
 * A changeset's entries: one line each with its type, New or its structural change (moved), the fields it changes by
 * their labels in each language, and its conflicts linked to the editor there. Add an entry… and Remove where allowed.
 */
const meta = {
  title: "Changesets/Entries",
  component: Entries,
  args: { id: changesets.april, canAdd: true, canRemove: true },
  parameters: { fakeHost: changesetHost(changesets.april) },
} satisfies Meta<typeof Entries>;

export default meta;
type Story = StoryObj<typeof meta>;

/** With a conflict on Garden talk in April's summary. */
export const WithAConflict: Story = {};

/** Read-only (published, or without the rights): no Add or Remove. */
export const ReadOnly: Story = { args: { id: changesets.published, canAdd: false, canRemove: false }, parameters: { fakeHost: changesetHost(changesets.published) } };
