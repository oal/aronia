// Covers: EntryChanges.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { changesetHost, changesets, changesetView } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { AddEntryDialog, RemoveEntryDialog } from "./ChangesetEntries.js";

type View = AuthoringResult<"changesets.get">;

function RemoveDialog() {
  const view = changesetView(changesets.april) as unknown as View;
  const [entry, setEntry] = useState<View["entries"][number] | null>(view.entries.find((e) => e.type === "landingPage") ?? null);
  return (
    <StoryRouter path={`/changesets/${changesets.april}`}>
      <RemoveEntryDialog view={view} entry={entry} onClose={() => setEntry(null)} onRemoveInstead={setEntry} />
    </StoryRouter>
  );
}

/** Add an entry to a changeset, and remove one from it. */
const meta = {
  title: "Changesets/Entry dialogs",
  component: RemoveDialog,
  parameters: { fakeHost: changesetHost(changesets.april) },
} satisfies Meta<typeof RemoveDialog>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Remove: Story = {};

/**
 * Remove refused: the page has a page created under it in the changeset (`draftedChildren`), which the dialog names,
 * linked to the editor, with Remove … first.
 */
export const RemoveRefused: Story = { parameters: { fakeHost: changesetHost(changesets.april, { removeRefused: true }) } };

/** What can come into the changeset: the entries edited last, or what a search finds. */
export const Add: Story = {
  render: () => (
    <StoryRouter path={`/changesets/${changesets.april}`}>
      <AddEntryDialog view={changesetView(changesets.april) as unknown as View} isOpen onClose={() => undefined} />
    </StoryRouter>
  ),
};
