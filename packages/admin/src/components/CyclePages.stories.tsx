import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, ids } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { CyclePages } from "./CyclePages.js";

/**
 * The pages that would be under each other, listed in a refusal (treeCycle): each is under the next, the last under the
 * first. A page without a title the person may read is Untitled.
 */
const meta = {
  title: "Components/Cycle pages",
  component: CyclePages,
  args: {
    changeset: changesets.newsletter,
    pages: [
      { entry: ids.about, title: "About us" },
      { entry: ids.board, title: "Board members" },
      { entry: ids.contact, title: null },
    ],
  },
  decorators: [
    (Story) => (
      <StoryRouter path="/">
        <Story />
      </StoryRouter>
    ),
  ],
} satisfies Meta<typeof CyclePages>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Loop: Story = {};
