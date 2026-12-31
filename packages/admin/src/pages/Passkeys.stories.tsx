import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { settingsHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Frame } from "../components/Shell.js";
import { keepIntent } from "../model/intents.js";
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

/** Back from the step-up page, with what this tab was doing kept. */
function Back({ doing }: { doing: { act: "add"; name: string } | { act: "remove"; passkey: string } }) {
  const [nonce] = useState(() => keepIntent("passkeys", "ola@example.com", doing).nonce);
  return (
    <StoryRouter path="/settings/passkeys" outlet={<Passkeys resume={nonce} />}>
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

/** Back from confirming it's you, to what the person was doing: nothing has been removed or added yet. */
export const RemoveResumed: Story = { render: () => <Back doing={{ act: "remove", passkey: "Zm9vYmFyMTI" }} /> };
export const RemoveLastResumed: Story = { render: () => <Back doing={{ act: "remove", passkey: "q83vEjRWeJA" }} />, parameters: { fakeHost: settingsHost({ passkeys: 1 }) } };
/** Back too late, or as somebody else: nothing was kept to go on with. */
export const Lapsed: Story = {
  render: () => (
    <StoryRouter path="/settings/passkeys" outlet={<Passkeys resume="0123456789abcdef0123456789abcdef" />}>
      <Frame>
        <SettingsSection />
      </Frame>
    </StoryRouter>
  ),
};
export const AddResumed: Story = { render: () => <Back doing={{ act: "add", name: "Office computer" }} /> };
