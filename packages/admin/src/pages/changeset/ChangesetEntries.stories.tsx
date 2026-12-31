// Covers: EntryChanges.tsx, PublishUntilChange.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import { useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { Handler, Json } from "../../../testing/fakeHost.js";
import { changesetHost, changesets, changesetView, ids } from "../../../testing/fixtures.js";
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

/** The page is published, so its move isn't kept; the shared draft changed a field too, and someone is editing it. */
export const RemoveNotAsItIs: Story = {
  parameters: {
    fakeHost: ((call) => {
      if (!/\/remove\?/.test(call.path)) return changesetHost(changesets.april)(call);
      const warnings = [
        { code: "changeLeftOut", path: "/changes/move", message: "The move was left out." },
        { code: "fieldConflict", path: "/fields/title", message: "Both changed it." },
        { code: "leasedBy", path: null, message: "Kari Nilsen is editing it." },
        { code: "widerReaders", path: null, message: "More may read it.", readers: { in: "changeset", before: [["signedIn"]], after: [], restrictedBy: [{ entry: ids.about, title: "About us" }] } },
      ];
      return { status: 200, body: { ...(changesetView(changesets.april) as { [key: string]: Json }), warnings } };
    }) satisfies Handler,
  },
};

/** What can come into the changeset: the entries edited last, or what a search finds. */
export const Add: Story = {
  render: () => (
    <StoryRouter path={`/changesets/${changesets.april}`}>
      <AddEntryDialog view={changesetView(changesets.april) as unknown as View} isOpen onClose={() => undefined} />
    </StoryRouter>
  ),
};


const otherLanguagesHost: Handler = (call) => {
  const path = new URL(call.path, "https://cms.example.com").pathname;
  if (/^\/api\/authoring\/v1\/changesets\/[^/]+\/entries$/.test(path)) {
    return {
      status: 200,
      body: {
        ...(changesetView(changesets.april) as { [key: string]: Json }),
        warnings: [
          { code: "languagesEntered", path: null, message: "The shared drafts of 'nb' entered the changeset with 'en'", locales: ["nb"] },
          { code: "textsLost", path: "/fields/items", message: "Carrying the changeset's matched list replaced the shared value", locales: ["sv"] },
        ],
      },
    };
  }
  return changesetHost(changesets.april)(call);
};

/** After a move, the core says which languages came along and where replaced texts are kept. */
export const AddWithOtherLanguages: Story = {
  render: () => (
    <StoryRouter path={`/changesets/${changesets.april}`}>
      <AddEntryDialog view={changesetView(changesets.april) as unknown as View} isOpen onClose={() => undefined} />
    </StoryRouter>
  ),
  parameters: { fakeHost: otherLanguagesHost },
  play: async () => {
    const body = within(document.body);
    await userEvent.click(await body.findByRole("button", { name: /Five books for a rainy weekend/ }));
    await userEvent.click(await body.findByTestId("add-entry-confirm"));
    await expect(await body.findByTestId("add-entry-warnings")).toBeTruthy();
  },
};
