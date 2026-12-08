import type { Meta, StoryObj } from "@storybook/react-vite";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { PersonMenu } from "./PersonMenu.js";

/** Who is signed in, at the sidebar's foot, with Settings and Sign out. */
const meta = {
  title: "Frame/Person's menu",
  component: PersonMenu,
  args: { defaultOpen: false },
  decorators: [
    (Story) => (
      <StoryRouter>
        <div className="story-rail story-rail-tall">
          <Story />
        </div>
      </StoryRouter>
    ),
  ],
} satisfies Meta<typeof PersonMenu>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Closed: Story = {};

export const Open: Story = { args: { defaultOpen: true } };
