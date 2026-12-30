import type { Meta, StoryObj } from "@storybook/react-vite";
import { settingsHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Frame } from "../components/Shell.js";
import { Connections } from "./Connections.js";
import { SettingsSection } from "./Settings.js";

function Page() {
  return (
    <StoryRouter path="/settings/connections" outlet={<Connections />}>
      <Frame>
        <SettingsSection />
      </Frame>
    </StoryRouter>
  );
}

/**
 * The apps that act for you: each connection with its app and host, its kind, its scopes, when it was made and last
 * used; Revoke (asked first). Everyone's are a page of People.
 */
const meta = {
  title: "Settings/Connections",
  component: Page,
  parameters: { layout: "fullscreen", fakeHost: settingsHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Claude, the CLI and an importer. */
export const Default: Story = {};

export const Empty: Story = { parameters: { fakeHost: settingsHost({ noConnections: true }) } };

/** Roles from an identity provider, and until when they count for the connections. */
export const ProviderRoles: Story = { parameters: { fakeHost: settingsHost({ providerRoles: "count" }) } };

/** The last sign-in through the provider is too long ago: the connections can't use those roles until the next one. */
export const ProviderRolesLapsed: Story = { parameters: { fakeHost: settingsHost({ providerRoles: "lapsed" }) } };

/** The provider doesn't give those roles here any more: signing in can't bring them back. */
export const ProviderRemoved: Story = { parameters: { fakeHost: settingsHost({ providerRoles: "removed" }) } };

/** On a phone: each connection as a card. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };
