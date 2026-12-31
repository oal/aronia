import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, libraryHost } from "../../../testing/fixtures.js";
import { statisticsHost } from "../../../testing/statisticsFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useWaiting } from "./reads.js";
import { Today } from "./Today.js";

function Tab() {
  return (
    <StoryRouter>
      <div className="story-site-tab">
        <TodayWithNumber />
      </div>
    </StoryRouter>
  );
}

function TodayWithNumber() {
  return <Today shown waiting={useWaiting(true)} onPick={() => undefined} />;
}

/**
 * The panel's Today tab: the reviews that wait for the person, what they asked others to look at, what they were writing,
 * and what goes on around them. A section without anything isn't drawn.
 */
const meta = {
  title: "Frame/Today",
  component: Tab,
  tags: ["autodocs"],
  parameters: { fakeHost: libraryHost({ withEditor: true }) },
} satisfies Meta<typeof Tab>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};

/** For someone who can't approve: nothing waits for them. */
export const WithoutReviews: Story = { parameters: { fakeHost: libraryHost({ approve: false }) } };

/** A first day: nothing anywhere yet, and how to begin. */
export const FirstDay: Story = { parameters: { fakeHost: libraryHost({ empty: true }) } };

/** While the tab works in a changeset: the person's own edits are still those of the shared draft. */
export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

/** Two sites under All sites: each changeset with the sites it touches. */
export const AllSites: Story = { parameters: { fakeHost: libraryHost({ twoSites: true, withEditor: true }) } };

/** Two sites, the events site chosen: what touches it. */
export const OneSiteChosen: Story = { parameters: { fakeHost: libraryHost({ twoSites: true }), site: "events" } };

/** With a preview site and preview tokens: what was published lately can be compared on its pages. */
export const WithCompare: Story = { parameters: { fakeHost: libraryHost({ previews: true }), previewSite: true } };

/** On a host that counts: what the statistics found. */
export const WithFindings: Story = { parameters: { fakeHost: statisticsHost() } };

/** A page that should have been taken off the site, and why it is still there. */
export const StillOnTheSite: Story = { parameters: { fakeHost: libraryHost({ stillLive: true }) } };
