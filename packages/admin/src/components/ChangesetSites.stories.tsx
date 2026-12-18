import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryHost } from "../../testing/fixtures.js";
import { ChangesetSites } from "./ChangesetSites.js";

/** The sites a changeset touches, by name, in the Changesets list, on Home and in the review (with more than one site). */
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
