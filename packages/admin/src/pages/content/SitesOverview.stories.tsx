import type { Meta, StoryObj } from "@storybook/react-vite";
import { accessOf, type Handler } from "../../../testing/fakeHost.js";
import { libraryFavicon, libraryHost, libraryOrigin } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { SitesOverview } from "./SitesOverview.js";

function Overview() {
  return (
    <StoryRouter path="/content">
      <SitesOverview />
    </StoryRouter>
  );
}

/**
 * Content under All sites: no page tree, a card per site the person reads (its name and host, its languages, its root
 * page, the changesets touching it that wait for review) and Open, which chooses the site for the whole admin.
 */
const meta = {
  title: "Content/Sites overview",
  component: Overview,
  parameters: { fakeHost: libraryHost({ twoSites: true, nothingInReview: true }) },
} satisfies Meta<typeof Overview>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Two sites, each with its root page, nothing waiting for review; neither has a favicon, so each shows its letters. */
export const TwoSites: Story = {};

/** Three sites: the library with its favicon, the events site and City Museum with their letters (one and two). */
export const WithFavicon: Story = {
  parameters: { fakeHost: libraryHost({ twoSites: true, museum: true, nothingInReview: true }), favicons: { [libraryOrigin]: libraryFavicon } },
};

/** The library has a changeset waiting for review. */
export const WaitingForReview: Story = { parameters: { fakeHost: libraryHost({ twoSites: true }) } };

/** The events site has no pages yet: no root page. */
export const WithoutRootPage: Story = { parameters: { fakeHost: libraryHost({ twoSites: true, eventsWithoutRoot: true }) } };

/** access.mine lists no site the person reads: no cards, and why. */
export const NoSiteToRead: Story = {
  parameters: {
    fakeHost: ((call) => (new URL(call.path, "https://cms.example.com").pathname === "/api/authoring/v1/access" ? { status: 200, body: accessOf({ sites: [] }) } : libraryHost({ twoSites: true })(call))) satisfies Handler,
  },
};
