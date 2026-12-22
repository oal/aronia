import type { Meta, StoryObj } from "@storybook/react-vite";
import { Toast } from "./Toast.js";

/** What was just done, with a way back. It stays until it is closed or another takes its place. */
const meta = {
  title: "Components/Toast",
  component: Toast,
  args: { message: { id: 1, text: "Dismissed for everyone. It comes back if it doubles, or after 90 days.", action: { label: "Undo", run: () => {} } }, onClose: () => {} },
} satisfies Meta<typeof Toast>;

export default meta;
type Story = StoryObj<typeof meta>;

export const WithUndo: Story = {};
export const Plain: Story = { args: { message: { id: 2, text: "It is back on the list." } } };
