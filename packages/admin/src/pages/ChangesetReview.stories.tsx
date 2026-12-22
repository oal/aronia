import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesetHost, changesets, publishedCompareHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { ChangesetReview } from "./ChangesetReview.js";

function Page({ id }: { id: string }) {
  return (
    <StoryRouter path={`/changesets/${id}`}>
      <ChangesetReview id={id} resume={null} />
    </StoryRouter>
  );
}

/**
 * A changeset's page, joined with its review: the state and the content fingerprint under its title; the changeset
 * panel (Publish…, Request review, Schedule…, Work in this changeset, Edit title and description, Abandon…), the
 * decision (Approve with a step-up, Reject with a reason) and the validation beside the changes; its entries with the
 * fields each changes and their conflicts, the rendered diff, and the review's history.
 */
const meta = {
  title: "Changesets/Changeset page",
  component: Page,
  args: { id: changesets.newsletter },
  parameters: { layout: "padded", fakeHost: changesetHost(changesets.newsletter) },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** In review: Nora asked for a look; Ola may approve or reject. */
export const InReview: Story = {};

/** Open, Ola's own, with a conflict a publish left on the summary: the attention notice, the entry's conflict linked. */
export const OpenWithAConflict: Story = { args: { id: changesets.april }, parameters: { fakeHost: changesetHost(changesets.april) } };

/** Approved as it is: Publish… and Schedule… are what's left. */
export const Approved: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "approved", approved: true }) } };

/** Approved, then changed: the approval no longer counts, and Publish… says why it waits. */
export const ChangedAfterApproval: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { approved: true, stale: true, needsApproval: true }) } };

/** Rejected with a reason, back to open. */
export const Rejected: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "open", rejected: true }) } };

/** An agent's changeset (Claude, for Kari): named by its spark and who it works for. */
export const AgentsChangeset: Story = { args: { id: changesets.claude }, parameters: { fakeHost: changesetHost(changesets.claude) } };

/** Scheduled: when it publishes, in the browser's time zone, and Unschedule. */
export const Scheduled: Story = { args: { id: changesets.summer }, parameters: { fakeHost: changesetHost(changesets.summer) } };

/** Published: its entries from changesets.compare (what it did to each, changed again since) and Compare on pages (M24-B2). */
export const Published: Story = { args: { id: changesets.published }, parameters: { fakeHost: publishedCompareHost(), previewSite: true } };

/** Validation finds problems: grouped by entry, each linked to the entry, every problem with its field. */
export const WithProblems: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { invalid: true }) } };

/** The changeset's moves and the published tree put pages under each other: the pages are listed, each linked. */
export const WithALoopOfPages: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { loop: true }) } };

/** For someone who may not approve: the decision says so. */
export const ReadOnly: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { approve: false }) } };

/** While the diff is read. */
export const Loading: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { loading: true }) } };

/** A link to a changeset that doesn't exist (or that this person can't see). */
export const NotFound: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { missing: true }) } };

/** On a phone: the panels above the changes, the diff's columns stacked. */
/** Two sites: the changeset touches both (named in the header), and previews on the one with a preview address. */
export const TwoSites: Story = { args: { id: changesets.april }, parameters: { fakeHost: changesetHost(changesets.april, { twoSites: true }), previewSite: true } };

/** It touches only the events site, which has no preview address here: the header says so where Preview would be. */
export const NoPreviewForItsSite: Story = { args: { id: changesets.summer }, parameters: { fakeHost: changesetHost(changesets.summer, { twoSites: true }), previewSite: true } };

export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** On a phone, with lines of code in the changes and many entries: the page keeps the phone's width, so its dialogs open in sight. */
export const PhoneWithLongCode: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "approved", approved: true, long: 25 }) }, globals: { viewport: { value: "mobile2", isRotated: false } } };
