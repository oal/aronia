import type { Meta, StoryObj } from "@storybook/react-vite";
import type { NewRedirectValues } from "@aronia-cms/admin-extensions";
import { ids } from "../../../testing/fixtures.js";
import { statisticsHost } from "../../../testing/statisticsFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useI18n } from "../../i18n/i18n.js";
import { useContentModel } from "./ContentLayout.js";
import { RedirectDialog } from "./RedirectDialog.js";

function Dialog({ address }: { address: NewRedirectValues }) {
  const { model } = useContentModel();
  const { t } = useI18n();
  const suggestion = address.suggestion ? { ...address.suggestion, note: t("stats.redirect.suggested") } : address.suggestion;
  return model ? <RedirectDialog isOpen onClose={() => {}} model={model} site="main" address={{ ...address, suggestion }} /> : null;
}

function Page({ address }: { address: NewRedirectValues }) {
  return (
    <StoryRouter path="/content/types/redirect">
      <Dialog address={address} />
    </StoryRouter>
  );
}

/** From an address that leads nowhere to a page: an ordinary redirect, published from its editor. */
const meta = {
  title: "Content/Redirect dialog",
  component: Page,
  args: { address: { path: "/summer-reading-2025", locale: null } },
  parameters: { fakeHost: statisticsHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
/** The core found a page close to the address: it is chosen. */
export const Suggested: Story = { args: { address: { path: "/hours", locale: "en", suggestion: { id: ids.hours, type: "landingPage", title: "Opening hours" } } } };
