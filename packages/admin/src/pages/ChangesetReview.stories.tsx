import type { Meta, StoryObj } from "@storybook/react-vite";
import { Frame } from "../components/Shell.js";
import { changesetHost, changesets, compareHost, publishedCompareHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { ChangesetReview } from "./ChangesetReview.js";
import type { CompareSearch } from "./compare/search.js";

function Page({ id, search }: { id: string; search: CompareSearch }) {
  return (
    <StoryRouter path={`/changesets/${id}`}>
      <Frame>
        <ChangesetReview id={id} search={search} />
      </Frame>
    </StoryRouter>
  );
}

/**
 * Reviewing a changeset: the selected entry's page on the stage with what changes outlined, its entries with their changes,
 * what stops it and its history in the panel, and the steps, the view and one main action in the bar. The pages here are a
 * static sample.
 */
const meta = {
  title: "Changesets/Review",
  component: Page,
  args: { id: changesets.newsletter, search: {} },
  parameters: { layout: "fullscreen", fakeHost: compareHost(changesets.newsletter), previewSite: true },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** In review: Nora asked for a look; Ola may approve it or send it back. */
export const InReview: Story = {};

/** Open, Ola's own, with a conflict a publish left on the summary: the attention notice, the entry's conflict linked. */
export const OpenWithAConflict: Story = { args: { id: changesets.april }, parameters: { fakeHost: changesetHost(changesets.april) } };

/** Approved as it is: Publish… and Schedule… are what's left. */
export const Approved: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "approved", approved: true }) } };

/** Approved, then changed: the approval no longer counts, and Publish… says why it waits. */
export const ChangedAfterApproval: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { approved: true, stale: true, needsApproval: true }) } };

/** Sent back with a reason, back to open. */
export const Rejected: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "open", rejected: true }) } };

/** An agent's changeset (Claude, for Kari): named by its spark and who it works for. */
export const AgentsChangeset: Story = { args: { id: changesets.claude }, parameters: { fakeHost: changesetHost(changesets.claude) } };

/** Scheduled: when it publishes, in the browser's time zone, and Unschedule. */
export const Scheduled: Story = { args: { id: changesets.summer }, parameters: { fakeHost: changesetHost(changesets.summer) } };

/** Published: each entry before it and as it published it, with Checked ticks, at one published again since. */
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

/** Two sites: the changeset touches both (named in the panel), and previews on the one with a preview address. */
export const TwoSites: Story = { args: { id: changesets.april }, parameters: { fakeHost: changesetHost(changesets.april, { twoSites: true }), previewSite: true } };

/** It touches only the events site, which has no preview address here: its changes show as text, with why. */
export const NoPreviewForItsSite: Story = { args: { id: changesets.summer }, parameters: { fakeHost: changesetHost(changesets.summer, { twoSites: true }), previewSite: true } };

export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** On a phone, with lines of code in the changes and many entries: the page keeps the phone's width, so its dialogs open in sight. */
export const PhoneWithLongCode: Story = { parameters: { fakeHost: changesetHost(changesets.newsletter, { state: "approved", approved: true, long: 25 }) }, globals: { viewport: { value: "mobile2", isRotated: false } } };
