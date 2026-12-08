import type { Meta, StoryObj } from "@storybook/react-vite";
import { settingsHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Connections } from "./Connections.js";
import { SettingsLayout } from "./Settings.js";

function Page() {
  return (
    <StoryRouter path="/settings/connections" outlet={<Connections />}>
      <SettingsLayout />
    </StoryRouter>
  );
}

/**
 * The apps that act for you: each connection with its app and host, its kind, its scopes, when it was made and last
 * used; Revoke (asked first). With tokens.manage, Everyone's connections too.
 */
const meta = {
  title: "Settings/Connections",
  component: Page,
  parameters: { fakeHost: settingsHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Claude, the CLI and an importer. */
export const Default: Story = {};

export const Empty: Story = { parameters: { fakeHost: settingsHost({ noConnections: true }) } };

/** On a phone: each connection as a card. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };
