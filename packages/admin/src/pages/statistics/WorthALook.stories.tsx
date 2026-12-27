import type { Meta, StoryObj } from "@storybook/react-vite";
import { ids } from "../../../testing/fixtures.js";
import { statisticsHost } from "../../../testing/statisticsFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { RecentUse, useFindings, WorthALook } from "./WorthALook.js";

function Page() {
  return (
    <StoryRouter path="/">
      <div className="story-site-tab">
        <Loaded />
      </div>
    </StoryRouter>
  );
}

function Loaded() {
  return <WorthALook findings={useFindings(true)} />;
}

/** The first findings, in the panel's Today tab. Nothing at all where there are none or the host doesn't count. */
const meta = {
  title: "Statistics/Worth a look",
  component: Page,
  parameters: { fakeHost: statisticsHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
/** Under All sites: each site's first, in turn, with whose it is. */
export const AllSites: Story = { parameters: { fakeHost: statisticsHost({ twoSites: true }) } };

/** In the unpublish and delete dialogs: how much the entry was used. */
export const BeforeUnpublishing: Story = {
  render: () => (
    <StoryRouter path="/content">
      <p>Unpublish Opening hours?</p>
      <RecentUse entry={ids.hours} />
    </StoryRouter>
  ),
};
