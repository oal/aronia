import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { changesetHost, changesets, changesetView } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { ChangesetEntries, RemoveEntryDialog } from "./ChangesetEntries.js";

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

/**
 * Remove refused: the page has a page created under it in the changeset (`draftedChildren`), which the dialog names,
 * linked to the editor, with Remove … first.
 */
export const RemoveRefused: StoryObj<typeof RemoveDialog> = {
  render: () => <RemoveDialog />,
  parameters: { fakeHost: changesetHost(changesets.april, { removeRefused: true }) },
};

function RemoveDialog() {
  const view = changesetView(changesets.april) as unknown as View;
  const [entry, setEntry] = useState<View["entries"][number] | null>(view.entries.find((e) => e.type === "landingPage") ?? null);
  return (
    <StoryRouter path={`/changesets/${changesets.april}`}>
      <RemoveEntryDialog view={view} entry={entry} onClose={() => setEntry(null)} onRemoveInstead={setEntry} />
    </StoryRouter>
  );
}
