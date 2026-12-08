import type { Meta, StoryObj } from "@storybook/react-vite";
import { RelativeTime } from "./ui.js";

const ago = (ms: number) => new Date(Date.now() - ms).toISOString();

const meta = {
  title: "Building blocks/RelativeTime",
  component: RelativeTime,
  args: { value: ago(3 * 60_000) },
} satisfies Meta<typeof RelativeTime>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Relative to now, with the full date and time on hover and for assistive technology. */
export const MinutesAgo: Story = {};
export const DaysAgo: Story = { args: { value: ago(3 * 86_400_000) } };
/** No time known: a dash. */
export const Unknown: Story = { args: { value: null } };
