import type { Meta, StoryObj } from "@storybook/react-vite";
import { HashDetails } from "./ui.js";

const meta = {
  title: "Building blocks/HashDetails",
  component: HashDetails,
  args: { hash: "sha256:3f2a9c4d1b7e8f6a5c3d2e1f0a9b8c7d6e5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b" },
} satisfies Meta<typeof HashDetails>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A content hash said in words; open it to see and copy the hash. */
export const Default: Story = {};
/** The content changed since the person opened the page: both fingerprints. */
export const ChangedSinceOpened: Story = { args: { opened: "sha256:9b8c7d6e5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b3f2a9c4d1b7e8f6a5c3d2e1f0a" } };
export const CustomSummary: Story = { args: { summary: "What you approved" } };
