// Covers: EntryChanges.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { changesetHost, changesets, changesetView } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { entryFingerprint, useReviewed } from "../compare/reviewed.js";
import { ChangesetEntries, RemoveEntryDialog } from "./ChangesetEntries.js";
import { useChangesetDiff } from "./decision.js";
import { PictureBudgetProvider } from "./PagePictures.js";
import { useFormModel } from "./PublishProblems.js";

type View = AuthoringResult<"changesets.get">;

function Entries({ id, canAdd, canRemove, tickFirst = false }: { id: string; canAdd: boolean; canRemove: boolean; tickFirst?: boolean }) {
  return (
    <StoryRouter path={`/changesets/${id}`}>
      <Loaded id={id} canAdd={canAdd} canRemove={canRemove} tickFirst={tickFirst} />
    </StoryRouter>
  );
}

function Loaded({ id, canAdd, canRemove, tickFirst = false }: { id: string; canAdd: boolean; canRemove: boolean; tickFirst?: boolean }) {
  const { loaded } = useChangesetDiff(id);
  const model = useFormModel();
  const { ticks, set } = useReviewed(null, id);
  const view = changesetView(id) as unknown as View;
  useEffect(() => {
    if (!tickFirst) return;
    const first = view.entries[0];
    if (first) set(first.id, entryFingerprint(first), true);
  }, [tickFirst]);
  return (
    <PictureBudgetProvider>
      <ChangesetEntries view={view} diff={loaded ?? null} model={model} titles={new Map()} compare={false} ticks={ticks} onTick={set} canAdd={canAdd} canRemove={canRemove} />
    </PictureBudgetProvider>
  );
}

/**
 * A changeset's entries: a card each with its type, New or its structural change (moved), the fields it changes by their
 * labels in each language, its conflicts linked to the editor there, the Reviewed tick, and its field changes in full. Add
 * an entry… and Remove where allowed.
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

/** A ticked entry's card folds, with Show changes to unfold it without unticking. */
export const Ticked: Story = { args: { tickFirst: true } };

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
