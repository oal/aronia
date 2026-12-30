import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useSite } from "../app.js";
import { useContentModel } from "./content/ContentLayout.js";
import { Welcome } from "./Start.js";

function WelcomePage({ empty }: { empty: boolean }) {
  return (
    <StoryRouter>
      <Loaded empty={empty} />
    </StoryRouter>
  );
}

function Loaded({ empty }: { empty: boolean }) {
  const { model } = useContentModel();
  const { site } = useSite();
  return <Welcome model={model} site={site} problem={null} empty={empty} />;
}

/** `/admin` where there is no page to open: how to begin. With one, the site's first page opens instead. */
const meta = {
  title: "Pages/Welcome",
  component: WelcomePage,
  tags: ["autodocs"],
  args: { empty: true },
  parameters: { fakeHost: libraryHost({ empty: true }) },
} satisfies Meta<typeof WelcomePage>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The site has no pages yet. */
export const NoPages: Story = {};

/** The site has pages, none of which this person may open. */
export const NoneToOpen: Story = { args: { empty: false } };
