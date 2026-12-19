import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Home } from "./Home.js";

function HomePage() {
  return (
    <StoryRouter>
      <Home />
    </StoryRouter>
  );
}

/**
 * Home: what needs the person now. Changesets waiting for their review, their own, scheduled publishes, those published
 * last (with Compare, for someone who can compare on pages), what they edited last, and agents' open changesets, each a
 * calm list in a panel.
 */
const meta = {
  title: "Pages/Home",
  component: HomePage,
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof HomePage>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};

/** Recently edited as the changeset the tab works in has it. */
export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

/** For someone who can't approve: no review panel. */
export const WithoutReview: Story = { parameters: { fakeHost: libraryHost({ approve: false }) } };

/** Nothing anywhere yet: each panel says what it would hold. */
export const Empty: Story = { parameters: { fakeHost: libraryHost({ empty: true }) } };

/** Two sites, and Ola reads both: All sites, each changeset with the sites it touches, and shared entries marked. */
export const AllSites: Story = { parameters: { fakeHost: libraryHost({ twoSites: true }) } };

/** Two sites, the events site chosen: the panels list what touches it. */
export const OneSiteChosen: Story = { parameters: { fakeHost: libraryHost({ twoSites: true }), site: "events" } };

/** With a preview site and preview tokens: Recently published, each with Compare (M24-C). */
export const RecentlyPublished: Story = { parameters: { fakeHost: libraryHost({ previews: true }), previewSite: true } };
