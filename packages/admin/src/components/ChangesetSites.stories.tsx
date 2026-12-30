import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryFavicon, libraryHost, libraryOrigin } from "../../testing/fixtures.js";
import { ChangesetSites } from "./ChangesetSites.js";

/** The sites a changeset touches, by name with each site's mark, in the Changesets list, in the Today tab and in the review (with more than one site). */
const meta = {
  title: "Building blocks/Changeset sites",
  component: ChangesetSites,
  args: { sites: ["events", "main"] },
  parameters: { fakeHost: libraryHost({ twoSites: true }) },
} satisfies Meta<typeof ChangesetSites>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Two sites, named by their labels in the UI language. */
export const TwoSites: Story = {};

/** One site. */
export const OneSite: Story = { args: { sites: ["main"] } };

/** The library has a favicon: it shows in the library's chip; City Museum shows its two letters. */
export const WithMarks: Story = {
  args: { sites: ["events", "main", "museum"] },
  parameters: { fakeHost: libraryHost({ twoSites: true, museum: true }), favicons: { [libraryOrigin]: libraryFavicon } },
};
