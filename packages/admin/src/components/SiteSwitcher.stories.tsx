import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryFavicon, libraryHost, libraryOrigin } from "../../testing/fixtures.js";
import { SiteSwitcher } from "./SiteSwitcher.js";

/**
 * The site pages work in, in the sidebar under the mark (hidden when the host serves one site): All sites and each site by
 * its label in the UI language, with its mark (its favicon, else its letters; All sites a neutral one). All sites until the
 * tab chooses, for a person who reads more than one site.
 */
const meta = {
  title: "Frame/Site switcher",
  component: SiteSwitcher,
  decorators: [
    (Story) => (
      <div className="story-rail">
        <Story />
      </div>
    ),
  ],
  parameters: { fakeHost: libraryHost({ twoSites: true }) },
} satisfies Meta<typeof SiteSwitcher>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Ola reads both sites, and the tab hasn't chosen: All sites. */
export const TwoSites: Story = {};

/** A site chosen in the tab: Home, the Changesets list and the palette follow it. */
export const SiteChosen: Story = { parameters: { site: "events" } };

/** Ola reads the library's site only (a grant limited to it): the tab starts there. */
export const OneSiteInAccess: Story = { parameters: { fakeHost: libraryHost({ twoSites: true, oneSiteAccess: true }) } };

/** Three sites, one of them with a favicon (the library), the others with their letters: the events site chosen. */
export const WithMarks: Story = {
  parameters: { fakeHost: libraryHost({ twoSites: true, museum: true }), favicons: { [libraryOrigin]: libraryFavicon }, site: "events" },
};

/** The site with a favicon chosen: the favicon in the button. */
export const FaviconChosen: Story = {
  parameters: { fakeHost: libraryHost({ twoSites: true, museum: true }), favicons: { [libraryOrigin]: libraryFavicon }, site: "main" },
};

/** A site whose name is two words chosen: its two letters in the button. */
export const TwoLettersChosen: Story = { parameters: { fakeHost: libraryHost({ twoSites: true, museum: true }), site: "museum" } };
