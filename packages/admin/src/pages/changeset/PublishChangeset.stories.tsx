import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { changesetHost, changesets } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { PublishChangesetDialog } from "./PublishChangeset.js";

function Publish({ id }: { id: string }) {
  const [open, setOpen] = useState(true);
  return (
    <StoryRouter path={`/changesets/${id}`}>
      <PublishChangesetDialog changeset={id} isOpen={open} onOpenChange={setOpen} onPublished={() => setOpen(false)} />
    </StoryRouter>
  );
}

/**
 * Publish…: the changeset's dry run (with the content hash it read) lists each entry it publishes with its type,
 * languages and addresses; Publish sends the dry run's confirm token and the same hash. A changeset that needs
 * approval says so plainly, with Request review; other refusals list their problems.
 */
const meta = {
  title: "Changesets/Publish",
  component: Publish,
  args: { id: changesets.newsletter },
  parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "approved", approved: true }) },
} satisfies Meta<typeof Publish>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Approved as it is: the entries it publishes. */
export const Ready: Story = {};

/** Waiting for a person's approval. */
export const NeedsApproval: Story = { args: { id: changesets.april }, parameters: { fakeHost: changesetHost(changesets.april, { needsApproval: true }) } };

/** Many entries: the list scrolls and the buttons stay in sight under it. */
export const ManyEntries: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "approved", approved: true, long: 25 }) } };

/** Something it refers to won't be on the site: named before the button. */
export const RefersToWhatIsntLive: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "approved", approved: true, notLive: true }) } };

/** A picture in it has no description: a reminder that stops nobody. */
export const PictureWithoutADescription: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "approved", approved: true, withoutText: true }) } };

/** Refused: the problems publishing hit, by entry and field. */
export const Refused: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { invalid: true }) } };
