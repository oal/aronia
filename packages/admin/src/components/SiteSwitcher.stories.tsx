import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryHost } from "../../testing/fixtures.js";
import { SiteSwitcher } from "./SiteSwitcher.js";

/** The site pages work in, in the sidebar under the mark (hidden when the host serves one site). */
const meta = {
  title: "Frame/Site switcher",
  component: SiteSwitcher,
  decorators: [
    (Story) => (
      <div className="story-rail">
        <Story />
      </div>
    ),
  ],
  parameters: { fakeHost: libraryHost({ twoSites: true }) },
} satisfies Meta<typeof SiteSwitcher>;

export default meta;
type Story = StoryObj<typeof meta>;

export const TwoSites: Story = {};
