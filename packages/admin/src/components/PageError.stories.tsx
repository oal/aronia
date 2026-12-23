import type { Meta, StoryObj } from "@storybook/react-vite";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { PageNotLoaded } from "./PageError.js";

const meta = { title: "Building blocks/PageError", component: PageNotLoaded, tags: ["autodocs"], decorators: [(Story) => <StoryRouter><Story /></StoryRouter>] } satisfies Meta<typeof PageNotLoaded>;

export default meta;
type Story = StoryObj<typeof meta>;

/** In the page's place, when its script couldn't be loaded and the admin didn't reload by itself. */
export const NotLoaded: Story = {};
