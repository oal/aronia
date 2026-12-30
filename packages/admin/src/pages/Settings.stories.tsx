import type { Meta, StoryObj } from "@storybook/react-vite";
import { settingsHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Frame } from "../components/Shell.js";
import { GeneralSettings, SettingsSection } from "./Settings.js";

function General() {
  return (
    <StoryRouter path="/settings" outlet={<GeneralSettings />}>
      <Frame>
        <SettingsSection />
      </Frame>
    </StoryRouter>
  );
}

/**
 * Settings: the person's own language (saved on their user, the page switching at once), who is signed in and how,
 * sign-out; Passkeys and Connections are its other tabs.
 */
const meta = {
  title: "Settings/General",
  component: General,
  parameters: { layout: "fullscreen", fakeHost: settingsHost() },
} satisfies Meta<typeof General>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Following the browser. */
export const BrowserDefault: Story = {};

/** An actor without a stored user (the local developer): the choice is disabled, and why is said. */
export const WithoutAUser: Story = { parameters: { fakeHost: settingsHost({ noUser: true }) } };

/** On a phone. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };
