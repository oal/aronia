import type { Meta, StoryObj } from "@storybook/react-vite";
import { settingsHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Frame } from "../components/Shell.js";
import { SettingsSection } from "./Settings.js";
import { SiteSettings } from "./SiteSettings.js";

function Sites() {
  return (
    <StoryRouter path="/settings/sites" outlet={<SiteSettings />}>
      <Frame>
        <SettingsSection />
      </Frame>
    </StoryRouter>
  );
}

/**
 * Settings → Sites: each served site's locales, how its addresses carry the locale, and where it is public in this
 * environment (origin, aliases, whether search engines may index it), read only: the host's configuration decides them.
 */
const meta = {
  title: "Settings/Sites",
  component: Sites,
  parameters: { layout: "fullscreen", fakeHost: settingsHost({ twoSites: true }) },
} satisfies Meta<typeof Sites>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Two sites: the library's, indexable with an alias, and the events site, which isn't indexable. */
export const TwoSites: Story = {};

/** A site without an origin: front ends can't build absolute addresses, and the page says what to set. */
export const WithoutAnOrigin: Story = { parameters: { fakeHost: settingsHost({ twoSites: true, noEventsOrigin: true }) } };

/** A site with each locale on its own host: each locale's origin and aliases, and a warning for the locale without one. */
export const HostPerLocale: Story = { parameters: { fakeHost: settingsHost({ twoSites: true, hostPerLocale: true }) } };

/** One site. */
export const OneSite: Story = { parameters: { fakeHost: settingsHost() } };

/** On a phone. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };
