import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useContentModel } from "./ContentLayout.js";
import { NewPage } from "./NewPage.js";

function Button({ variant }: { variant: "primary" | "secondary" }) {
  return (
    <StoryRouter>
      <Loaded variant={variant} />
    </StoryRouter>
  );
}

function Loaded({ variant }: { variant: "primary" | "secondary" }) {
  const { model } = useContentModel();
  return model ? <NewPage model={model} site="main" variant={variant} onPick={() => undefined} /> : null;
}

/** New page, in the Site tab, in Today on a first day, and on the welcome page as its main action. */
const meta = { title: "Content/New page", component: Button, tags: ["autodocs"], args: { variant: "secondary" }, parameters: { fakeHost: libraryHost() } } satisfies Meta<typeof Button>;

export default meta;
type Story = StoryObj<typeof meta>;

export const InThePanel: Story = {};
export const OnTheWelcomePage: Story = { args: { variant: "primary" } };
