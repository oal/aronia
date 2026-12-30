import type { Meta, StoryObj } from "@storybook/react-vite";
import { settingsHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Frame } from "../components/Shell.js";
import { Passkeys } from "./Passkeys.js";
import { SettingsSection } from "./Settings.js";

function Page() {
  return (
    <StoryRouter path="/settings/passkeys" outlet={<Passkeys />}>
      <Frame>
        <SettingsSection />
      </Frame>
    </StoryRouter>
  );
}

/**
 * Your passkeys: each with its name, when it was added and last used, whether it is synced; Rename and Remove (the last
 * way to sign in asks first, plainly); Add a passkey.
 */
const meta = {
  title: "Settings/Passkeys",
  component: Page,
  parameters: { layout: "fullscreen", fakeHost: settingsHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

export const TwoPasskeys: Story = {};

/** The only way to sign in. */
export const OnlyOne: Story = { parameters: { fakeHost: settingsHost({ passkeys: 1 }) } };

/** None yet (someone who signs in through a provider). */
export const None: Story = { parameters: { fakeHost: settingsHost({ passkeys: 0 }) } };
