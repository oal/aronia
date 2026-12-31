import type { Meta, StoryObj } from "@storybook/react-vite";
import { userEvent, within } from "storybook/test";
import { ids, libraryHost } from "../../../testing/fixtures.js";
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

/** An author of one section: the pages to place a new one under are theirs, their section first. */
export const InTheirSection: Story = {
  parameters: { fakeHost: libraryHost({ limitedTo: ids.news }) },
  play: async () => {
    const page = within(document.body);
    await userEvent.click(await page.findByTestId("new-page"));
    await userEvent.click(await page.findByRole("radio", { name: /News story|Nyhetssak/ }));
    await userEvent.click(page.getByRole("button", { name: /Next|Neste/ }));
    await page.findByTestId("create-parent");
  },
};
