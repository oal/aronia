import type { Meta, StoryObj } from "@storybook/react-vite";
import { ids } from "../../../testing/fixtures.js";
import { statisticsHost } from "../../../testing/statisticsFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useContentModel } from "../content/ContentLayout.js";
import type { MissingAddress } from "./actions.js";
import { RedirectDialog } from "./RedirectDialog.js";

function Dialog({ address }: { address: MissingAddress }) {
  const { model } = useContentModel();
  return model ? <RedirectDialog isOpen onClose={() => {}} model={model} site="main" address={address} /> : null;
}

function Page({ address }: { address: MissingAddress }) {
  return (
    <StoryRouter path="/statistics/missing">
      <Dialog address={address} />
    </StoryRouter>
  );
}

/** From an address that leads nowhere to a page: an ordinary redirect, published from its editor. */
const meta = {
  title: "Statistics/Redirect dialog",
  component: Page,
  args: { address: { path: "/summer-reading-2025", locale: null } },
  parameters: { fakeHost: statisticsHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
/** The core found a page close to the address: it is chosen. */
export const Suggested: Story = { args: { address: { path: "/hours", locale: "en", suggestion: { id: ids.hours, type: "landingPage", locale: "en", title: "Opening hours", url: "https://library.example.com/opening-hours" } } } };
