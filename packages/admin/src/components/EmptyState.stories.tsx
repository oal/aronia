import type { Meta, StoryObj } from "@storybook/react-vite";
import { EmptyState } from "./ui.js";

const meta = {
  title: "Building blocks/EmptyState",
  component: EmptyState,
  args: { icon: "changesets", title: "You have no open changesets.", children: "Start one from the working-in switch, or from Changesets." },
} satisfies Meta<typeof EmptyState>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
export const TitleOnly: Story = { args: { icon: "search", title: "Nothing matches “bulbs”.", children: undefined } };
export const WithoutIcon: Story = { render: (args) => <EmptyState title={args.title}>{args.children}</EmptyState> };
