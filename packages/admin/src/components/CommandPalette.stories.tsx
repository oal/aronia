import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { GlobalSearch } from "./CommandPalette.js";

/** Global search: the top line's button, and the palette it opens (Ctrl/Cmd-K anywhere). */
const meta = {
  title: "Frame/Global search",
  component: GlobalSearch,
  args: { initialOpen: false, initialText: "" },
  decorators: [
    (Story) => (
      <StoryRouter>
        <div className="story-topline">
          <Story />
        </div>
      </StoryRouter>
    ),
  ],
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof GlobalSearch>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Button: Story = {};

/** Open with nothing typed: the actions and the sections. */
export const Open: Story = { args: { initialOpen: true } };

/** Open with results for what is typed. */
export const WithResults: Story = { args: { initialOpen: true, initialText: "garden" } };
